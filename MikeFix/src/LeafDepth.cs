using System;
using System.Text.RegularExpressions;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// Among trees, the game paints each pixel about twelve times, because it draws leaves in any order. This draws only the depth of the leaves and plants nearby first, a hair further back than they are.
/// The game's own drawing afterwards is unchanged, but the graphics card can skip most of what ends up behind other leaves. The depth pass may mark a pixel only if the game will surely
/// paint it, or there would be holes: it uses the same code for the position, and is a little stricter about which pixels are see-through.
/// In open land it would cost more than it saves, so <see cref="FasterWay"/> measures which way is faster.
/// </summary>
internal static class LeafDepthPatch
{
    /// <summary>In blocks. Further away, leaves are so small that drawing them twice costs more than it saves.</summary>
    const double Near = 24;
    /// <summary>Leaves and plants: both sides are drawn, without blending.</summary>
    const int LeafPass = (int)EnumChunkRenderPass.OpaqueNoCull;
    const float AlphaTest = 0.42f;

    /// <summary>Makes the driver work out the position in the same way in every shader that says so. Without, an edge could be a pixel off. Put in by <see cref="ChunkShadersPatch"/>.</summary>
    internal const string ExactPosition = "invariant gl_Position;";

    static readonly AccessTools.FieldRef<ChunkRenderer, int[]> texturesOf = AccessTools.FieldRefAccess<ChunkRenderer, int[]>("textureIds");
    static readonly AccessTools.FieldRef<ChunkRenderer, ClientMain> gameOf = AccessTools.FieldRefAccess<ChunkRenderer, ClientMain>("game");
    static readonly AccessTools.FieldRef<ChunkRenderer, float> paddingX = AccessTools.FieldRefAccess<ChunkRenderer, float>("subPixelPaddingX"), paddingY = AccessTools.FieldRefAccess<ChunkRenderer, float>("subPixelPaddingY");

    static ShaderProgramChunkopaque? depth;
    static bool compiling, drawing, measuring;
    static readonly FasterWay way = new();
    static ChunkRenderer? renderer;
    static readonly Vec3d camera = new(), measuredAt = new();

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ShaderProgram), nameof(ShaderProgram.Compile)), postfix: Mine(nameof(Compiled)));
        harmony.Patch(AccessTools.Method(typeof(ChunkRenderer), nameof(ChunkRenderer.RenderOpaque)), prefix: Mine(nameof(Begin)), finalizer: Mine(nameof(End)));
        harmony.Patch(AccessTools.Method(typeof(MeshDataPoolManager), nameof(MeshDataPoolManager.Render)), prefix: Mine(nameof(DepthFirst)));
        harmony.Patch(AccessTools.Method(typeof(MeshDataPoolManager), "RenderMiniDimensionPool"), prefix: Mine(nameof(SkipMoving)));
        harmony.Patch(AccessTools.Method("Vintagestory.API.Client.PoolCullData:FilterCandidates"), prefix: Mine(nameof(OnlyNear)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(LeafDepthPatch), name);

    /// <summary>The shader for the depth is made from the very text that the game's has just been compiled from, with the changes of MikeFix and of other mods.</summary>
    static void Compiled(ShaderProgram __instance, bool __result)
    {
        if (compiling || __instance is not ShaderProgramChunkopaque || __instance.PassName != "chunkopaque") return;
        if (depth != null)
        {
            depth.customSamplers = []; // they belong to the game's shader, which has deleted them itself
            depth.Dispose();
            depth = null;
        }
        if (!__result || !MF.Config.DrawLeafDepthFirst || __instance.GeometryShader != null || !__instance.VertexShader.Code.Contains(ExactPosition) || DepthOnly(__instance.FragmentShader.Code) is not { } fragment) return;
        var made = new ShaderProgramChunkopaque { PassId = __instance.PassId, PassName = __instance.PassName, AssetDomain = __instance.AssetDomain, Oit = __instance.Oit };
        made.VertexShader = __instance.VertexShader.Clone();
        made.FragmentShader = __instance.FragmentShader.Clone();
        made.FragmentShader.Code = fragment;
        made.includes.UnionWith(__instance.includes);
        made.attributes = __instance.attributes;
        compiling = true;
        try { if (made.Compile()) depth = made; else made.Dispose(); }
        finally { compiling = false; }
    }

    /// <summary>The game's fragment shader up to the point where it leaves out see-through pixels, or null if it isn't the one we know.</summary>
    internal static string? DepthOnly(string fragment)
    {
        const string begin = "void main()", color = "vec4 texColor = getColorMapped(terrainTexLinear, texture(terrainTex, uv)) * rgba;", leaveOut = "if (aTest < alphaTest || rgba.a < 0.005) discard;";
        string code = Regex.Replace(fragment.Replace("\r\n", "\n"), "//[^\n]*", "");
        int main = code.IndexOf(begin, StringComparison.Ordinal), from = code.IndexOf(color, StringComparison.Ordinal), to = code.IndexOf(leaveOut, StringComparison.Ordinal);
        if (main < 0 || code.LastIndexOf(begin, StringComparison.Ordinal) != main || from < main || to < from) return null;
        // Nothing else may decide about a pixel or its depth.
        if (code.IndexOf("discard", StringComparison.Ordinal) != to + leaveOut.Length - "discard;".Length || code.LastIndexOf("discard", StringComparison.Ordinal) != code.IndexOf("discard", StringComparison.Ordinal)) return null;
        if (code.Contains("gl_FragDepth")) return null;
        // What stands before the colour isn't needed, unless another mod works out one of these there.
        if (Regex.IsMatch(code[main..from], @"\b(uv|rgba|aTest|alphaTest)\s*[-+*/]?=[^=]")) return null;
        string between = code[(from + color.Length)..to].Replace("#if NORMALVIEW == 0", "");
        return between.Contains('#') ? null : code[..main] + "void main()\n{\n\t" + color + between + "if (aTest < alphaTest + 0.01 || rgba.a < 0.01) discard;\n\toutColor = vec4(1.0);\n}\n";
    }

    static void Begin(ChunkRenderer __instance) => renderer = MF.Config.DrawLeafDepthFirst && depth != null ? __instance : null;
    static void End()
    {
        renderer = null;
        if (measuring) way.End();
        measuring = false;
    }

    /// <summary>Right before the first leaves, when the game has set up everything for them.</summary>
    static void DepthFirst(MeshDataPoolManager __instance, Vec3d playerpos)
    {
        if (renderer is not { } from || from.poolsByRenderPass[LeafPass] is not { Length: > 0 } pools || !ReferenceEquals(pools[0], __instance)) return;
        renderer = null; // once per frame
        var (own, shown) = (depth!, ShaderPrograms.Chunkopaque);
        if (ShaderProgramBase.CurrentShaderProgram != shown || own.Disposed) return;
        measuring = true;
        if (measuredAt.SquareDistanceTo(playerpos) > Near * Near)
        {
            measuredAt.Set(playerpos);
            way.AskSoon();
        }
        if (!way.Begin()) return;
        var game = gameOf(from);
        int[] textures = texturesOf(from);
        camera.Set(playerpos);
        try
        {
            ShaderProgramBase.CurrentShaderProgram = null;
            own.customSamplers = shown.customSamplers; // only lent, see Compiled
            own.Use();
            own.ProjectionMatrix = game.CurrentProjectionMatrix;
            own.ModelViewMatrix = game.CurrentModelViewMatrix;
            own.Uniform("subpixelPaddingX", paddingX(from));
            own.Uniform("subpixelPaddingY", paddingY(from));
            own.AlphaTest = AlphaTest;
            GL.ColorMask(false, false, false, false);
            GL.Enable(EnableCap.PolygonOffsetFill);
            GL.PolygonOffset(1, 4);
            drawing = true;
            for (int i = 0; i < textures.Length; i++)
            {
                own.TerrainTex2D = textures[i];
                own.TerrainTexLinear2D = textures[i];
                pools[i].Render(playerpos, "origin");
            }
        }
        finally
        {
            drawing = false;
            GL.PolygonOffset(0, 0);
            GL.Disable(EnableCap.PolygonOffsetFill);
            GL.ColorMask(true, true, true, true);
            GL.UseProgram(shown.ProgramId);
            ShaderProgramBase.CurrentShaderProgram = shown;
            shown.TerrainTex2D = textures[0];
            shown.TerrainTexLinear2D = textures[0];
        }
    }

    /// <summary>Ships and elevators move on with each time they are drawn, so they are only drawn once.</summary>
    static bool SkipMoving() => !drawing;

    static void OnlyNear(int[] ___candidateIndices, ref int ___candidateCount, float[] ___centerX, float[] ___centerY, float[] ___centerZ,
        float[] ___radiusX, float[] ___radiusY, float[] ___radiusZ, double ___originX, double ___originY, double ___originZ)
    {
        if (!drawing) return;
        double x = ___originX - camera.X, y = ___originY - camera.Y, z = ___originZ - camera.Z;
        int kept = 0;
        for (int i = 0; i < ___candidateCount; i++)
        {
            int slot = ___candidateIndices[i];
            double dx = Away(___centerX[slot] + x, ___radiusX[slot]), dy = Away(___centerY[slot] + y, ___radiusY[slot]), dz = Away(___centerZ[slot] + z, ___radiusZ[slot]);
            if (dx * dx + dy * dy + dz * dz < Near * Near) ___candidateIndices[kept++] = slot;
        }
        ___candidateCount = kept;
    }

    static double Away(double center, double radius) => Math.Max(0, Math.Abs(center) - radius);
}
