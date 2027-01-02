using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The game draws the land within reach of the sun's light into its shadow pictures, also what lies behind the player. This leaves out the chunks whose shadow can't fall on anything in view:
/// the box of a chunk, moved along the light without end, would have to touch both the view and the distance up to which the shaders read that picture.
/// For the same reason, only the part of a picture that something in view can be on is drawn at all.
/// </summary>
internal static class ShadowCastersPatch
{
    /// <summary>How far wind may move something out of the box of its chunk, in blocks, with plenty to spare.</summary>
    const double Margin = 4;

    /// <summary>What the player holds is close to the camera but may be drawn with another angle of view, so everything this close counts as in view.</summary>
    const double AlwaysInView = 4;

    /// <summary>In pixels of the shadow picture. The shaders read up to two beside the one they ask for.</summary>
    const double Border = 4;

    static readonly AccessTools.FieldRef<Dictionary<string, string>> includes = AccessTools.StaticFieldRefAccess<Dictionary<string, string>>(AccessTools.Field(typeof(ShaderRegistry), "includes"));
    static readonly ShadowView near = new(), far = new();
    static string? checkedText;
    static bool knownRange;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SystemRenderShadowMap), "PrepareForShadowRendering"), prefix: Mine(nameof(Prepare)), postfix: Mine(nameof(Crop)));
        harmony.Patch(AccessTools.Method(typeof(SystemRenderShadowMap), "OnRenderShadowFarDone"), prefix: Mine(nameof(EndCrop)));
        harmony.Patch(AccessTools.Method(typeof(SystemRenderShadowMap), "OnRenderShadowNearDone"), prefix: Mine(nameof(EndCrop)));
        harmony.Patch(AccessTools.Method("Vintagestory.API.Client.PoolCullData:FilterCandidates"), prefix: Mine(nameof(LeaveOut)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(ShadowCastersPatch), name);

    static void Prepare(ClientMain ___game, EnumFrameBuffer fb)
    {
        var view = fb == EnumFrameBuffer.ShadowmapNear ? near : far;
        view.Ready = false;
        EndCrop(___game); // in case drawing was cut short by an error last time
        int quality = ClientSettings.ShadowMapQuality;
        var uniforms = ___game.shUniforms;
        if (!MF.Config.SkipUnseenShadows && !MF.Config.CropShadowPictures || quality < 1 || !KnowsRange()
            // Kept for several frames, while the player may turn around.
            || fb == EnumFrameBuffer.ShadowmapFar && FarShadowsPatch.Every(MF.Config.RedrawFarShadowsEvery, quality) > 1
            // These move the land by any distance while it is drawn.
            || uniforms.GlitchWaviness > 0.1f || uniforms.PerceptionEffectId > 1 && uniforms.PerceptionEffectIntensity > 0) return;
        var calendar = ___game.Calendar;
        // What the game decides by, right after this.
        var light = calendar.MoonLightStrength > calendar.SunLightStrength ? calendar.MoonPosition : calendar.SunPosition;
        double reach = fb == EnumFrameBuffer.ShadowmapNear ? 1.15 * uniforms.ShadowRangeNear : 0.9 * uniforms.ShadowRangeFar;
        view.Set(___game.PMatrix.Top, ___game.MainCamera.CameraMatrixOrigin, light.X, light.Y, light.Z, reach + Margin);
        view.Camera.Set(___game.EntityPlayer.CameraPos);
    }

    static bool cropped;

    /// <summary>The picture has just been cleared as a whole, so what isn't drawn has no shadow.</summary>
    static void Crop(ClientMain ___game, EnumFrameBuffer fb, double[] ___projectionViewMatrix)
    {
        var view = fb == EnumFrameBuffer.ShadowmapNear ? near : far;
        if (!MF.Config.CropShadowPictures || !view.Ready || view.Edges == null) return;
        var picture = ___game.Platform.FrameBuffers[(int)fb];
        var (left, right) = Pixels(view, ___projectionViewMatrix, 0, picture.Width);
        var (bottom, top) = Pixels(view, ___projectionViewMatrix, 1, picture.Height);
        ___game.Platform.GlScissor(left, bottom, right - left, top - bottom);
        ___game.Platform.GlScissorFlag(true);
        cropped = true;
    }

    static void EndCrop(ClientMain ___game)
    {
        if (!cropped) return;
        cropped = false;
        ___game.Platform.GlScissorFlag(false);
    }

    /// <summary>From where to where anything in view can be on the picture, across (0) or up (1).</summary>
    internal static (int From, int To) Pixels(ShadowView view, double[] toPicture, int row, int size)
    {
        double x = toPicture[row], y = toPicture[4 + row], z = toPicture[8 + row], middle = toPicture[12 + row];
        double to = ((middle + view.Furthest(x, y, z)) * 0.5 + 0.5) * size + Border, from = ((middle - view.Furthest(-x, -y, -z)) * 0.5 + 0.5) * size - Border;
        if (!(from <= to)) return (0, size); // not a number
        int first = (int)Math.Clamp(Math.Floor(from), 0, size);
        return (first, (int)Math.Clamp(Math.Ceiling(to), first, size));
    }

    /// <summary>Another mod may have shaders that read the shadow pictures up to another distance.</summary>
    static bool KnowsRange()
    {
        if (!includes().TryGetValue("shadowcoords.vsh", out var text)) return false;
        if (!ReferenceEquals(text, checkedText)) { knownRange = KnowsRange(text); checkedText = text; }
        return knownRange;
    }

    internal static bool KnowsRange(string shadowCoords) => shadowCoords.Contains("max(0.0, len / shadowRangeNear - 0.15)") && shadowCoords.Contains("max(0.0, len / shadowRangeFar - 0.15)")
        && shadowCoords.Contains("distanceFar = distanceFar * 2 - 0.5;");

    static void LeaveOut(EnumFrustumCullMode mode, int[] ___candidateIndices, ref int ___candidateCount, float[] ___centerX, float[] ___centerY, float[] ___centerZ,
        float[] ___radiusX, float[] ___radiusY, float[] ___radiusZ, double ___originX, double ___originY, double ___originZ)
    {
        if (mode is not (EnumFrustumCullMode.CullInstantShadowPassNear or EnumFrustumCullMode.CullInstantShadowPassFar) || !MF.Config.SkipUnseenShadows) return;
        var view = mode == EnumFrustumCullMode.CullInstantShadowPassNear ? near : far;
        if (!view.Ready) return;
        double x = ___originX - view.Camera.X, y = ___originY - view.Camera.Y, z = ___originZ - view.Camera.Z;
        int kept = 0;
        for (int i = 0; i < ___candidateCount; i++)
        {
            int slot = ___candidateIndices[i];
            if (view.MayBeSeen(___centerX[slot] + x, ___centerY[slot] + y, ___centerZ[slot] + z, ___radiusX[slot] + Margin, ___radiusY[slot] + Margin, ___radiusZ[slot] + Margin)) ___candidateIndices[kept++] = slot;
        }
        ___candidateCount = kept;
    }

    /// <summary>What the camera sees of one shadow picture. All positions are relative to the camera.</summary>
    internal sealed class ShadowView
    {
        /// <summary>The sides of the view: a point p is outside of one if the product with (p, 1) is negative.</summary>
        readonly double[] planes = new double[16];
        double lightX, lightY, lightZ, reach;
        public bool Ready;
        /// <summary>The directions of the four edges of the view, one after the other around it. None if it isn't an ordinary one.</summary>
        public double[][]? Edges;
        double eyeX, eyeY, eyeZ;
        public readonly Vec3d Camera = new();

        /// <param name="towardsX">The direction to the sun or moon.</param>
        public void Set(double[] projection, double[] camera, double towardsX, double towardsY, double towardsZ, double reach)
        {
            Ready = false;
            double length = Math.Sqrt(towardsX * towardsX + towardsY * towardsY + towardsZ * towardsZ);
            if (!(length > 1e-6)) return;
            (lightX, lightY, lightZ, this.reach) = (-towardsX / length, -towardsY / length, -towardsZ / length, reach);
            var both = Mat4d.Create();
            Mat4d.Multiply(both, projection, camera);
            for (int side = 0; side < 4; side++)
            {
                int row = side / 2, sign = side % 2 == 0 ? 1 : -1, at = side * 4;
                for (int i = 0; i < 4; i++) planes[at + i] = both[i * 4 + 3] + sign * both[i * 4 + row];
                double size = Math.Sqrt(planes[at] * planes[at] + planes[at + 1] * planes[at + 1] + planes[at + 2] * planes[at + 2]);
                if (!(size > 1e-12)) return;
                for (int i = 0; i < 4; i++) planes[at + i] /= size;
            }
            FindEdges(projection, camera);
            Ready = true;
        }

        void FindEdges(double[] projection, double[] camera)
        {
            Edges = null;
            var back = Mat4d.Create();
            if (projection[11] != -1 || projection[15] != 0 || projection[0] == 0 || projection[5] == 0 || Mat4d.Invert(back, camera) == null) return;
            (eyeX, eyeY, eyeZ) = (back[12], back[13], back[14]);
            var edges = new double[4][];
            for (int i = 0; i < 4; i++)
            {
                double x = ((i is 1 or 2 ? 1 : -1) + projection[8]) / projection[0], y = ((i >= 2 ? 1 : -1) + projection[9]) / projection[5];
                edges[i] = Unit(back[0] * x + back[4] * y - back[8], back[1] * x + back[5] * y - back[9], back[2] * x + back[6] * y - back[10]);
            }
            Edges = edges;
        }

        static double[] Unit(double x, double y, double z)
        {
            double length = Math.Sqrt(x * x + y * y + z * z);
            return [x / length, y / length, z / length];
        }

        static double Dot(double[] a, double x, double y, double z) => a[0] * x + a[1] * y + a[2] * z;

        /// <summary>The largest product of this direction with any point that is in view and within reach, or close to the camera.</summary>
        public double Furthest(double x, double y, double z)
        {
            double r = reach + Math.Sqrt(eyeX * eyeX + eyeY * eyeY + eyeZ * eyeZ), best = 0;
            // The point is on the round end of the view: in the direction itself, or the nearest to it on a side or an edge.
            if (InView(x, y, z)) best = Math.Sqrt(x * x + y * y + z * z);
            else
            {
                for (int i = 0; i < 4; i++)
                {
                    best = Math.Max(best, Dot(Edges![i], x, y, z));
                    var n = Side(i);
                    double away = Dot(n, x, y, z), px = x - n[0] * away, py = y - n[1] * away, pz = z - n[2] * away;
                    if (InView(px, py, pz)) best = Math.Max(best, Math.Sqrt(px * px + py * py + pz * pz));
                }
            }
            return Math.Max(best * r + eyeX * x + eyeY * y + eyeZ * z, AlwaysInView * Math.Sqrt(x * x + y * y + z * z));
        }

        /// <summary>The direction straight into the view from the side between this edge and the next.</summary>
        double[] Side(int i)
        {
            double[] a = Edges![i], b = Edges[(i + 1) % 4], inside = Edges[(i + 2) % 4];
            var n = Unit(a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]);
            return Dot(n, inside[0], inside[1], inside[2]) < 0 ? [-n[0], -n[1], -n[2]] : n;
        }

        bool InView(double x, double y, double z)
        {
            double almost = -1e-6 * Math.Sqrt(x * x + y * y + z * z);
            for (int i = 0; i < 4; i++) if (Dot(Side(i), x, y, z) < almost) return false;
            return true;
        }

        /// <summary>False only if the shadow of this box can't fall on anything in view.</summary>
        public bool MayBeSeen(double x, double y, double z, double radiusX, double radiusY, double radiusZ)
        {
            for (int at = 0; at < 16; at += 4)
            {
                double nx = planes[at], ny = planes[at + 1], nz = planes[at + 2];
                // Outside, and the light doesn't lead back in.
                if (nx * lightX + ny * lightY + nz * lightZ <= 0 && nx * x + ny * y + nz * z + planes[at + 3] + Math.Abs(nx) * radiusX + Math.Abs(ny) * radiusY + Math.Abs(nz) * radiusZ < 0) return false;
            }
            double along = x * lightX + y * lightY + z * lightZ, r = reach + Math.Sqrt(radiusX * radiusX + radiusY * radiusY + radiusZ * radiusZ);
            return along <= r && x * x + y * y + z * z - along * along <= r * r;
        }
    }
}
