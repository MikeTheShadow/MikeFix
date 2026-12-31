using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;

namespace MikeFix;

/// <summary>
/// The maps of noise that the game makes for each new region: where the ores are, how deep they lie, and how thick the layers of rock are. The game works them out one place and
/// one map after the other. Here, the rows of a large map are worked out side by side, and of the many small ones for ores and rock several at once. Each number is made with the same steps as in the game.
/// </summary>
internal static class MapRegionNoisePatch
{
    const string Setting = nameof(MikeFixConfig.SpeedUpMapRegionNoise);

    /// <summary>With fewer places than this, handing them to other threads isn't worth it.</summary>
    internal const int LeastPerlin = 4096, LeastCustomPerlin = 1024, LeastWobble = 2048;

    static readonly AccessTools.FieldRef<GenPartial, ICoreServerAPI?> depositsApiOf = AccessTools.FieldRefAccess<GenPartial, ICoreServerAPI?>("api");
    static readonly AccessTools.FieldRef<GenRockStrataNew, ICoreServerAPI?> strataApiOf = AccessTools.FieldRefAccess<GenRockStrataNew, ICoreServerAPI?>("api");

    static readonly MethodBase perlin = TerrainGenPatch.Overload(typeof(MapLayerPerlin), nameof(MapLayerPerlin.GenLayer), typeof(int), typeof(int), typeof(int), typeof(int));
    static readonly MethodBase perlinWithThresholds = TerrainGenPatch.Overload(typeof(MapLayerPerlin), nameof(MapLayerPerlin.GenLayer), typeof(int), typeof(int), typeof(int), typeof(int), typeof(double[]));
    static readonly MethodBase customPerlin = TerrainGenPatch.Named(typeof(MapLayerCustomPerlin), nameof(MapLayerCustomPerlin.GenLayer)).Single();
    static readonly MethodBase wobble = TerrainGenPatch.Named(typeof(MapLayerPerlinWobble), nameof(MapLayerPerlinWobble.GenLayer)).Single();
    static readonly MethodBase deposits = TerrainGenPatch.Named(typeof(GenDeposits), nameof(GenDeposits.OnMapRegionGen)).Single();
    static readonly MethodBase strata = TerrainGenPatch.Named(typeof(GenRockStrataNew), "OnMapRegionGen").Single();

    // These still run, but on several threads at once, which only the code we know is made for.
    static readonly MethodBase octave = TerrainGenPatch.Overload(typeof(SimplexNoiseOctave), nameof(SimplexNoiseOctave.Evaluate), typeof(double), typeof(double));
    static readonly MethodBase normalNoise = TerrainGenPatch.Overload(typeof(NormalizedSimplexNoise), nameof(NormalizedSimplexNoise.Noise), typeof(double), typeof(double));
    static readonly MethodBase normalNoiseWithThresholds = TerrainGenPatch.Overload(typeof(NormalizedSimplexNoise), nameof(NormalizedSimplexNoise.Noise), typeof(double), typeof(double), typeof(double[]));
    static readonly MethodBase noiseWithThresholds = TerrainGenPatch.Overload(typeof(SimplexNoise), nameof(SimplexNoise.Noise), typeof(double), typeof(double), typeof(double[]));

    static readonly GameMethod perlinCode = new(Setting, perlin, perlinWithThresholds, normalNoise, normalNoiseWithThresholds, octave);
    static readonly GameMethod customPerlinCode = new(Setting, customPerlin, noiseWithThresholds, octave);
    static readonly GameMethod wobbleCode = new(Setting, wobble, normalNoise, octave);
    static readonly GameCode depositsCode = new("The ore maps of a region are made", () =>
    [
        deposits,
        .. TerrainGenPatch.Named(typeof(DepositVariant), nameof(DepositVariant.OnMapRegionGen)),
        wobble,
        .. TerrainGenPatch.Named(MapRegionNoise.OreLayer, "GenLayer", "getOreCache"),
        .. TerrainGenPatch.Named(typeof(NoiseOre), nameof(NoiseOre.GetOreAt), nameof(NoiseOre.GetLerpedOreValueAt), "GetRandomOre"),
        .. TerrainGenPatch.Named(typeof(NoiseBase), nameof(NoiseBase.InitPositionSeed), nameof(NoiseBase.NextInt)),
        normalNoise,
        octave,
    ]);
    static readonly GameCode strataCode = new("The rock maps of a region are made", () => [strata, customPerlin, noiseWithThresholds, octave]);

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(perlin, prefix: new HarmonyMethod(typeof(MapRegionNoisePatch), nameof(BeforePerlin)));
        harmony.Patch(perlinWithThresholds, prefix: new HarmonyMethod(typeof(MapRegionNoisePatch), nameof(BeforePerlinWithThresholds)));
        harmony.Patch(customPerlin, prefix: new HarmonyMethod(typeof(MapRegionNoisePatch), nameof(BeforeCustomPerlin)));
        harmony.Patch(wobble, prefix: new HarmonyMethod(typeof(MapRegionNoisePatch), nameof(BeforeWobble)));
        harmony.Patch(deposits, prefix: new HarmonyMethod(typeof(MapRegionNoisePatch), nameof(BeforeDeposits)));
        harmony.Patch(strata, prefix: new HarmonyMethod(typeof(MapRegionNoisePatch), nameof(BeforeStrata)));
    }

    static bool Worthwhile(int sizeX, int sizeZ, int least) => MF.Config.SpeedUpMapRegionNoise && sizeX > 0 && sizeZ > 0 && (long)sizeX * sizeZ >= least;

    // True means that the game does it, as if we weren't there.

    static bool LeftToGame(int[]? made, ref int[] result)
    {
        if (made == null) return true;
        result = made;
        return false;
    }

    // All of them last: see CheckedMods.OnlyWaits.
    [HarmonyPriority(Priority.Last)]
    internal static bool BeforePerlin(MapLayerPerlin __instance, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] __result) =>
        !Worthwhile(sizeX, sizeZ, LeastPerlin) || !perlinCode.IsUnchanged || LeftToGame(MapRegionNoise.Perlin(__instance, xCoord, zCoord, sizeX, sizeZ), ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforePerlinWithThresholds(MapLayerPerlin __instance, int xCoord, int zCoord, int sizeX, int sizeZ, double[] thresholds, ref int[] __result) =>
        !Worthwhile(sizeX, sizeZ, LeastPerlin) || !perlinCode.IsUnchanged || LeftToGame(MapRegionNoise.PerlinWith(__instance, xCoord, zCoord, sizeX, sizeZ, thresholds), ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeCustomPerlin(MapLayerCustomPerlin __instance, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] __result) =>
        !Worthwhile(sizeX, sizeZ, LeastCustomPerlin) || MapRegionNoise.InBatch || !customPerlinCode.IsUnchanged || LeftToGame(MapRegionNoise.CustomPerlin(__instance, xCoord, zCoord, sizeX, sizeZ), ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeWobble(MapLayerPerlinWobble __instance, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] __result) =>
        !Worthwhile(sizeX, sizeZ, LeastWobble) || MapRegionNoise.InBatch || !wobbleCode.IsUnchanged || LeftToGame(MapRegionNoise.Wobble(__instance, xCoord, zCoord, sizeX, sizeZ), ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeDeposits(GenDeposits __instance, IMapRegion mapRegion, int regionX, int regionZ) =>
        !MF.Config.SpeedUpMapRegionNoise || __instance.GetType() != typeof(GenDeposits) || depositsApiOf(__instance) is not { } api || !depositsCode.IsUnchanged(api)
            || !MapRegionNoise.OreMaps(__instance, api, mapRegion, regionX, regionZ);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeStrata(GenRockStrataNew __instance, IMapRegion mapRegion, int regionX, int regionZ) =>
        !MF.Config.SpeedUpMapRegionNoise || __instance.GetType() != typeof(GenRockStrataNew) || strataApiOf(__instance) is not { } api || !strataCode.IsUnchanged(api)
            || !MapRegionNoise.RockMaps(__instance, api, mapRegion, regionX, regionZ);
}

/// <summary>The maps themselves. What isn't as in the game, such as a noise of another mod's class, is left to the game: null or false then, and nothing has been changed.</summary>
internal static class MapRegionNoise
{
    static readonly AccessTools.FieldRef<MapLayerPerlin, NormalizedSimplexNoise?> perlinNoiseOf = AccessTools.FieldRefAccess<MapLayerPerlin, NormalizedSimplexNoise?>("noisegen");
    static readonly AccessTools.FieldRef<MapLayerPerlin, float> multiplierOf = AccessTools.FieldRefAccess<MapLayerPerlin, float>("multiplier");
    static readonly AccessTools.FieldRef<MapLayerPerlin, double[]?> perlinThresholdsOf = AccessTools.FieldRefAccess<MapLayerPerlin, double[]?>("thresholds");
    static readonly AccessTools.FieldRef<MapLayerCustomPerlin, SimplexNoise?> customNoiseOf = AccessTools.FieldRefAccess<MapLayerCustomPerlin, SimplexNoise?>("noisegen");
    static readonly AccessTools.FieldRef<MapLayerCustomPerlin, double[]?> customThresholdsOf = AccessTools.FieldRefAccess<MapLayerCustomPerlin, double[]?>("thresholds");
    static readonly AccessTools.FieldRef<MapLayerPerlinWobble, NormalizedSimplexNoise?> wobbleXOf = AccessTools.FieldRefAccess<MapLayerPerlinWobble, NormalizedSimplexNoise?>("noisegenX");
    static readonly AccessTools.FieldRef<MapLayerPerlinWobble, NormalizedSimplexNoise?> wobbleZOf = AccessTools.FieldRefAccess<MapLayerPerlinWobble, NormalizedSimplexNoise?>("noisegenY");
    static readonly AccessTools.FieldRef<MapLayerPerlinWobble, float> intensityOf = AccessTools.FieldRefAccess<MapLayerPerlinWobble, float>("intensity");
    static readonly AccessTools.FieldRef<MapLayerTransformBase, MapLayerBase?> parentOf = AccessTools.FieldRefAccess<MapLayerTransformBase, MapLayerBase?>("parent");

    static readonly AccessTools.FieldRef<GenDeposits, MapLayerBase?> topOf = AccessTools.FieldRefAccess<GenDeposits, MapLayerBase?>("verticalDistortTop");
    static readonly AccessTools.FieldRef<GenDeposits, MapLayerBase?> bottomOf = AccessTools.FieldRefAccess<GenDeposits, MapLayerBase?>("verticalDistortBottom");
    static readonly AccessTools.FieldRef<DepositVariant, int> oreMapSizeOf = AccessTools.FieldRefAccess<DepositVariant, int>("noiseSizeOre");

    static readonly AccessTools.FieldRef<GenRockStrataNew, RockStrataConfig?> strataOf = AccessTools.FieldRefAccess<GenRockStrataNew, RockStrataConfig?>("strata");
    static readonly AccessTools.FieldRef<GenRockStrataNew, MapLayerCustomPerlin[]?> strataNoisesOf = AccessTools.FieldRefAccess<GenRockStrataNew, MapLayerCustomPerlin[]?>("strataNoises");

    /// <summary>MapLayerOre, which the game keeps to itself.</summary>
    internal static readonly Type OreLayer = AccessTools.TypeByName("Vintagestory.ServerMods.MapLayerOre") ?? throw new TypeLoadException("Vintagestory.ServerMods.MapLayerOre is missing");
    static readonly AccessTools.FieldRef<object, NoiseOre?> oreNoiseOf = AccessTools.FieldRefAccess<NoiseOre?>(OreLayer, "map");

    [ThreadStatic] static bool inBatch;

    /// <summary>Whether this thread is making one of several maps at once. All cores are busy then, so the rows of that map aren't handed out as well.</summary>
    internal static bool InBatch => inBatch;

    static int[] GenLayerInBatch(MapLayerBase layer, int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        inBatch = true;
        try { return layer.GenLayer(xCoord, zCoord, sizeX, sizeZ); }
        finally { inBatch = false; }
    }

    /// <summary>MapLayerPerlin.GenLayer with the thresholds of the layer, if it has any.</summary>
    public static int[]? Perlin(MapLayerPerlin layer, int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        if (perlinThresholdsOf(layer) is { } thresholds) return PerlinWith(layer, xCoord, zCoord, sizeX, sizeZ, thresholds);
        if (perlinNoiseOf(layer) is not { } noise || noise.GetType() != typeof(NormalizedSimplexNoise)) return null;
        float multiplier = multiplierOf(layer);
        var made = new int[sizeX * sizeZ];
        Threads.For(sizeZ, k =>
        {
            for (int l = 0; l < sizeX; l++) made[k * sizeX + l] = (int)GameMath.Clamp((double)multiplier * noise.Noise(xCoord + l, zCoord + k), 0.0, 255.0);
        });
        return made;
    }

    /// <summary>MapLayerPerlin.GenLayer with other thresholds.</summary>
    public static int[]? PerlinWith(MapLayerPerlin layer, int xCoord, int zCoord, int sizeX, int sizeZ, double[]? thresholds)
    {
        if (perlinNoiseOf(layer) is not { } noise || noise.GetType() != typeof(NormalizedSimplexNoise) || thresholds == null || !(thresholds.Length >= noise.scaledAmplitudes2D?.Length)) return null;
        float multiplier = multiplierOf(layer);
        var made = new int[sizeX * sizeZ];
        Threads.For(sizeZ, i =>
        {
            for (int j = 0; j < sizeX; j++) made[i * sizeX + j] = (int)GameMath.Clamp((double)multiplier * noise.Noise(xCoord + j, zCoord + i, thresholds), 0.0, 255.0);
        });
        return made;
    }

    /// <summary>MapLayerCustomPerlin.GenLayer.</summary>
    public static int[]? CustomPerlin(MapLayerCustomPerlin layer, int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        if (customNoiseOf(layer) is not { } noise || noise.GetType() != typeof(SimplexNoise) || customThresholdsOf(layer) is not { } thresholds || !(thresholds.Length >= noise.amplitudes?.Length)) return null;
        int least = layer.clampMin, most = layer.clampMax;
        var made = new int[sizeX * sizeZ];
        Threads.For(sizeZ, i =>
        {
            for (int j = 0; j < sizeX; j++) made[i * sizeX + j] = (int)GameMath.Clamp(noise.Noise(xCoord + j, zCoord + i, thresholds), least, most);
        });
        return made;
    }

    /// <summary>MapLayerPerlinWobble.GenLayer: another layer with its places moved about. That layer may be anybody's, so it is asked on this thread, once, as in the game.</summary>
    public static int[]? Wobble(MapLayerPerlinWobble layer, int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        if (parentOf(layer) is not { } parent || wobbleXOf(layer) is not { } noiseX || wobbleZOf(layer) is not { } noiseZ
            || noiseX.GetType() != typeof(NormalizedSimplexNoise) || noiseZ.GetType() != typeof(NormalizedSimplexNoise)) return null;
        float intensity = intensityOf(layer);
        int pad = (int)Math.Ceiling(intensity), wide = sizeX + 2 * pad, deep = sizeZ + 2 * pad;
        if (wide <= 0 || deep <= 0) return null;
        int[] from = parent.GenLayer(xCoord - pad, zCoord - pad, wide, deep);
        var made = new int[sizeX * sizeZ];
        Threads.For(sizeZ, i =>
        {
            for (int j = 0; j < sizeX; j++)
            {
                int moveX = (int)((double)intensity * noiseX.Noise(xCoord + j + pad, zCoord + i + pad));
                int moveZ = (int)((double)intensity * noiseZ.Noise(xCoord + j + pad, zCoord + i + pad));
                int x = GameMath.Mod(j + moveX + pad / 2, wide), z = GameMath.Mod(i + moveZ + pad / 2, deep);
                made[i * sizeX + j] = from[z * wide + x];
            }
        });
        return made;
    }

    /// <summary>The map of one kind of ore, still to be made.</summary>
    /// <param name="Together">Whether it can be made at the same time as others.</param>
    readonly record struct OreMap(string Code, MapLayerBase Layer, int Size, bool Together);

    /// <summary>GenDeposits.OnMapRegionGen, with DepositVariant.OnMapRegionGen.</summary>
    public static bool OreMaps(GenDeposits game, ICoreServerAPI api, IMapRegion? region, int regionX, int regionZ)
    {
        if (region?.OreMaps is not { } maps || region.OreMapVerticalDistortBottom is not { } bottomMap || region.OreMapVerticalDistortTop is not { } topMap
            || bottomOf(game) is not { } bottom || topOf(game) is not { } top || game.Deposits is not { } deposits || Missing(deposits, maps) is not { } missing) return false;

        const int pad = 2;
        TerraGenConfig.depositVerticalDistortScale = 2;
        int inner = api.WorldManager.RegionSize / TerraGenConfig.depositVerticalDistortScale;
        // These two are large enough for all cores each.
        Distort(bottomMap, bottom);
        Distort(topMap, top);

        OreMap[] together = [.. missing.Where(m => m.Together)];
        var made = new int[together.Length][];
        Threads.For(together.Length, i =>
        {
            var (_, layer, size, _) = together[i];
            made[i] = GenLayerInBatch(layer, regionX * size, regionZ * size, size + 1, size + 1);
        });
        int next = 0;
        foreach (var (code, layer, size, isMade) in missing)
        {
            int[] data = isMade ? made[next++] : layer.GenLayer(regionX * size, regionZ * size, size + 1, size + 1);
            maps[code] = new IntDataMap2D { Size = size + 1, BottomRightPadding = 1, Data = data };
        }
        return true;

        void Distort(IntDataMap2D map, MapLayerBase layer)
        {
            map.Size = inner + 2 * pad;
            map.BottomRightPadding = map.TopLeftPadding = pad;
            map.Data = layer.GenLayer(regionX * inner - pad, regionZ * inner - pad, inner + 2 * pad, inner + 2 * pad);
        }
    }

    /// <summary>The ore maps that the region doesn't have yet, in the order in which the game makes them. Null if there is something in the list that the game would fail at.</summary>
    static List<OreMap>? Missing(DepositVariant[] deposits, Dictionary<string, IntDataMap2D> maps)
    {
        var missing = new List<OreMap>();
        var codes = new HashSet<string>();
        var noises = new HashSet<NoiseOre>();
        foreach (var deposit in deposits)
        {
            if (deposit == null || !Add(deposit, oreMapSizeOf(deposit))) return null;
            if (deposit.ChildDeposits == null) continue;
            // The game makes these with the size of the parent.
            foreach (var child in deposit.ChildDeposits) if (child == null || !Add(child, oreMapSizeOf(deposit))) return null;
        }
        return missing;

        bool Add(DepositVariant deposit, int size)
        {
            if (deposit.OreMapLayer is not { } layer) return true;
            if (deposit.Code is not { } code) return false;
            // Of several with the same code, only the first one gets a map.
            if (!maps.ContainsKey(code) && codes.Add(code)) missing.Add(new(code, layer, size, CanRunWithOthers(layer, noises)));
            return true;
        }
    }

    /// <summary>
    /// Only the game's own layers for ore. Their noise keeps its random number in itself, so each may only be in use once at a time. A layer whose noise is in use already comes after the others, on this thread.
    /// </summary>
    static bool CanRunWithOthers(MapLayerBase layer, HashSet<NoiseOre> inUse) =>
        layer is MapLayerPerlinWobble wobble && layer.GetType() == typeof(MapLayerPerlinWobble) && wobbleXOf(wobble)?.GetType() == typeof(NormalizedSimplexNoise) && wobbleZOf(wobble)?.GetType() == typeof(NormalizedSimplexNoise)
        && parentOf(wobble) is { } parent && parent.GetType() == OreLayer && oreNoiseOf(parent) is { } noise && noise.GetType() == typeof(NoiseOre) && inUse.Add(noise);

    /// <summary>GenRockStrataNew.OnMapRegionGen.</summary>
    public static bool RockMaps(GenRockStrataNew game, ICoreServerAPI api, IMapRegion? region, int regionX, int regionZ)
    {
        if (region == null || strataOf(game)?.Variants is not { } strata || strataNoisesOf(game) is not { } layers || layers.Length < strata.Length) return false;
        for (int i = 0; i < strata.Length; i++)
        {
            if (layers[i] is not { } layer || layer.GetType() != typeof(MapLayerCustomPerlin) || customNoiseOf(layer)?.GetType() != typeof(SimplexNoise)) return false;
        }
        const int pad = 2;
        int inner = api.WorldManager.RegionSize / TerraGenConfig.rockStrataScale, size = inner + 2 * pad;
        var maps = new IntDataMap2D[strata.Length];
        Threads.For(maps.Length, i =>
        {
            maps[i] = new IntDataMap2D { Data = GenLayerInBatch(layers[i], regionX * inner - pad, regionZ * inner - pad, size, size), Size = size, TopLeftPadding = pad, BottomRightPadding = pad };
        });
        region.RockStrata = maps;
        return true;
    }
}
