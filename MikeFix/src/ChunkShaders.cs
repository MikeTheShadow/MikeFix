using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// Nearly all work of the graphics card goes into the two shaders that draw land. They get a few exact replacements just before the game compiles them, so the picture stays the same:
/// shadows are read with 4 instead of 18 lookups, or not at all where they can't be seen, and what is the same on a whole face is worked out at its corners instead of in every pixel.
/// A shader that looks different, perhaps from another mod, stays as it is. So does one that the graphics driver refuses with the changes.
/// </summary>
internal static class ChunkShadersPatch
{
    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(ShaderProgram), nameof(ShaderProgram.Compile)),
            prefix: new HarmonyMethod(typeof(ChunkShadersPatch), nameof(Prefix)) { priority = Priority.Last }, finalizer: new HarmonyMethod(typeof(ChunkShadersPatch), nameof(Finalizer)));

    sealed class Before
    {
        public required string Vertex, Fragment;
        public required Dictionary<string, int> Uniforms, Textures;
    }

    static void Prefix(ShaderProgram __instance, ref object? __state)
    {
        var (vertex, fragment) = (__instance.VertexShader, __instance.FragmentShader);
        if (__instance.PassName is not ("chunkopaque" or "chunktopsoil") || vertex?.Code == null || fragment?.Code == null) return;
        var edited = Edit(__instance.PassName, vertex.Code, fragment.Code, MF.Config.FasterShadowReads && CanGather(), MF.Config.LeanerChunkShaders, MF.Config.DrawLeafDepthFirst);
        if (edited == null) return;
        __state = new Before { Vertex = vertex.Code, Fragment = fragment.Code, Uniforms = new(__instance.uniformLocations), Textures = new(__instance.textureLocations) };
        (vertex.Code, fragment.Code) = edited.Value;
    }

    /// <summary>The game's own text is put back in any case: it is what other mods read, and what the next compilation starts from.</summary>
    static Exception? Finalizer(ShaderProgram __instance, ref bool __result, object? __state, Exception? __exception)
    {
        if (__state is not Before before) return __exception;
        __instance.VertexShader.Code = before.Vertex;
        __instance.FragmentShader.Code = before.Fragment;
        if (__exception == null && __result) return null;
        ScreenManager.Platform.Logger.Notification("[mikefix] The graphics driver doesn't take the faster {0} shader, so it stays as it was", __instance.PassName);
        // The game numbers the textures by how many it has noted, so it has to start from the same list again.
        Restore(__instance.uniformLocations, before.Uniforms);
        Restore(__instance.textureLocations, before.Textures);
        __result = CompileOriginal(__instance);
        return null;
    }

    static void Restore(Dictionary<string, int> target, Dictionary<string, int> from)
    {
        target.Clear();
        foreach (var (name, place) in from) target[name] = place;
    }

    [ThreadStatic] static bool original;

    static bool CompileOriginal(ShaderProgram program)
    {
        original = true;
        try { return program.Compile(); }
        finally { original = false; }
    }

    /// <summary>Reading four places of a shadow map at once needs GLSL 4.00, which Macs don't have.</summary>
    static bool CanGather() => RuntimeEnv.OS != OS.Mac && ShaderRegistry.IsGLSLVersionSupported("400");

    /// <summary>Both texts with the wanted changes, or null if there are none. Each of the two sets of changes is made completely or not at all.</summary>
    internal static (string Vertex, string Fragment)? Edit(string pass, string vertex, string fragment, bool shadows, bool leaner, bool exact = false)
    {
        if (original) return null;
        bool opaque = pass == "chunkopaque";
        var now = (Vertex: vertex.Replace("\r\n", "\n"), Fragment: fragment.Replace("\r\n", "\n"));
        bool any = false;
        if (shadows && Shadows(now.Fragment, opaque) is { } f) { now.Fragment = f; any = true; }
        if (leaner && Leaner(now.Vertex, now.Fragment, opaque) is { } both) { now = both; any = true; }
        // The shader for the depth of leaves is made from a text that has it already.
        if (exact && !now.Vertex.Contains(LeafDepthPatch.ExactPosition) && new Text(now.Vertex).Replace("void main(void)\n", LeafDepthPatch.ExactPosition + "\nvoid main(void)\n").Result is { } v) { now.Vertex = v; any = true; }
        return any ? now : null;
    }

    /// <summary>Replacements that count only if each text is there exactly once.</summary>
    sealed class Text(string code)
    {
        bool fits = true;
        public string? Result => fits ? code : null;
        public Text Replace(string old, string with)
        {
            int at = code.IndexOf(old, StringComparison.Ordinal);
            if (!fits || at < 0 || code.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0) { fits = false; return this; }
            code = string.Concat(code.AsSpan(0, at), with, code.AsSpan(at + old.Length));
            return this;
        }
    }

    /// <summary>
    /// The game takes the mean of 3x3 smoothed reads, one pixel apart. Each of those mixes 2x2 pixels, so together they are a sum over 4x4 pixels with the weights 1-w, 1, 1, w in each direction,
    /// and one gather reads four of them. In the end only the darker of shadow and slope counts: where the slope is darker than any shadow could be, none has to be read.
    /// </summary>
    static string? Shadows(string fragment, bool opaque)
    {
        var text = new Text(fragment).Replace("#version 330 core", "#version 400 core");
        foreach (var (map, bias) in new[] { ("Far", "0.0009"), ("Near", "0.0005") })
        {
            text.Replace($"\t\tfor (int x = -1; x <= 1; x++) {{\n\t\t\tfor (int y = -1; y <= 1; y++) {{\n\t\t\t\ttotal{map} -= texture (shadowMap{map}, vec3(shadowCoords{map}.xy + vec2(x * shadowMapWidthInv, y * shadowMapHeightInv), shadowCoords{map}.z - {bias}));\n\t\t\t}}\n\t\t}}\n",
                $"\t\ttotal{map} -= shadowSum(shadowMap{map}, vec3(shadowCoords{map}.xy, shadowCoords{map}.z - {bias}));\n");
        }
        text.Replace("float getBrightnessFromShadowMap() {", ShadowFunctions + "float getBrightnessFromShadowMap() {");
        // Reflective blocks use the shadow for their shine, too.
        // darkestShadow goes by these, so they have to be as we know them.
        foreach (string line in new[] { "float b = 1.0 - shadowIntensity * totalFar * shadowCoordsFar.w * 0.5;", "b -=  shadowIntensity * totalNear * shadowCoordsNear.w * 0.5;", "b = clamp(b + blockBrightness, 0, 1);" }) text.Replace(line, line);
        if (opaque) text.Replace("float b = getBrightnessFromShadowMap();\n\tfloat murk", "float b = (renderFlags & ReflectiveBitMask) == 0 && darkestShadow() >= nb ? 1.0 : getBrightnessFromShadowMap();\n\tfloat murk");
        text.Replace("\tfloat b = getBrightnessFromShadowMap();\n\tfloat nb = getBrightnessFromNormal(normal, normalShadeIntensity, minNormalShade);\n",
            "\tfloat nb = getBrightnessFromNormal(normal, normalShadeIntensity, minNormalShade);\n\tfloat b = darkestShadow() >= nb ? 1.0 : getBrightnessFromShadowMap();\n");
        return text.Result;
    }

    const string ShadowFunctions = """
        #if SHADOWQUALITY > 0
        float shadowSum(sampler2DShadow map, vec3 c) {
        	vec2 inv = vec2(shadowMapWidthInv, shadowMapHeightInv);
        	vec2 t = c.xy / inv - 0.5;
        	vec2 i = floor(t);
        	vec2 w = t - i;
        	vec2 o = 1.0 - w;
        	vec2 p = i * inv;
        	vec4 a = textureGather(map, p, c.z);
        	vec4 b = textureGather(map, p + vec2(2.0 * inv.x, 0.0), c.z);
        	vec4 d = textureGather(map, p + vec2(0.0, 2.0 * inv.y), c.z);
        	vec4 e = textureGather(map, p + 2.0 * inv, c.z);
        	return dot(a, vec4(o.x, 1.0, o.y, o.x * o.y)) + dot(b, vec4(1.0, w.x, w.x * o.y, o.y)) + dot(d, vec4(o.x * w.y, w.y, 1.0, o.x)) + dot(e, vec4(w.y, w.x * w.y, w.x, 1.0));
        }
        float darkestShadow() {
        	float w = shadowCoordsFar.w;
        	#if SHADOWQUALITY > 1
        	w += shadowCoordsNear.w;
        	#endif
        	return clamp(1.0 - shadowIntensity * 0.5 * w + blockBrightness, 0.0, 1.0);
        }
        #else
        float darkestShadow() { return 1.0; }
        #endif

        """;

    /// <summary>The tint of the climate is the same on a whole face, so it is read once at its corners. Temperature and the color of the fog needn't be blended between corners either.</summary>
    static (string, string)? Leaner(string vertex, string fragment, bool opaque)
    {
        // "highp" changes nothing here but keeps the game from noting this texture twice, which would mix up the numbers of the others.
        var v = new Text(vertex).Replace("out vec2 climateColorMapUv;", "vec2 climateColorMapUv;\nuniform highp sampler2D terrainTexLinear;\nflat out vec4 climateTint;")
            .Replace("\t} else {\n\t\tclimateColorMapUv = vec2(-1,-1);", "\t\tclimateTint = textureLod(terrainTexLinear, climateColorMapUv, 0.0);\n\t} else {\n\t\tclimateTint = vec4(-1.0);");
        var f = new Text(fragment).Replace("in vec2 climateColorMapUv;", "flat in vec4 climateTint;").Replace("if (climateColorMapUv.x >= 0) {", "if (climateTint.a >= 0) {")
            .Replace("tint = texture(sourceTex, climateColorMapUv);", "tint = climateTint;");
        if (opaque)
        {
            v.Replace("out vec4 rgbaFog;", "").Replace("rgbaFog = rgbaFogIn;", "").Replace("out float heretemp;", "flat out float heretemp;");
            f.Replace("in vec4 rgbaFog;", "uniform vec4 rgbaFogIn;\n#define rgbaFog rgbaFogIn").Replace("in float heretemp;", "flat in float heretemp;");
        }
        return v.Result is { } a && f.Result is { } b ? (a, b) : null;
    }
}
