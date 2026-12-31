using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>
/// The maps that Terra Prety makes of each new region: oceans, landforms with their heights, and coasts. The mod works them out one place after the other, and asks
/// for the same values up to a dozen times. Here, the rows are worked out side by side and each value once, with every sum in the mod's order, so that the maps
/// are the same to the last bit. Each map is only made here if the mod's code for it is the one this was compared with. Without the mod, nothing happens.
/// </summary>
internal static class TerraPretyMapsPatch
{
    /// <summary>How many coast maps stay in memory. The mod keeps one for every region it has looked at, until the server stops.</summary>
    internal const int MostCoasts = 256;

    // Null as long as the mod isn't there or that part of it is another version.
    static UpheavalLayer? upheaval;
    static OceanLayer? oceans;
    static LandformLayer? landforms;
    static CoastLayer? coasts;
    static CoastCache? coastCache;

    public static void Apply(Harmony harmony, ILogger log)
    {
        (upheaval, oceans, landforms, coasts, coastCache) = (null, null, null, null, null);
        Type? upheavalType = AccessTools.TypeByName("TerraPrety.ContinentalUpheaval.MapLayerContinentalUpheaval"), oceanType = AccessTools.TypeByName("MapLayer.MapLayerOceansSmooth"),
            landformType = AccessTools.TypeByName("TerraPrety.LandformHeights.MapLayerLandformsSmooth"), coastType = AccessTools.TypeByName("TerraPrety.Rivers.CoastMap");
        if (upheavalType == null && oceanType == null && landformType == null && coastType == null) return;

        TryPart(log, "upheaval map", () =>
        {
            var make = Known(upheavalType, "GenLayer", "C17AE0D8B48AB884");
            upheaval = new(make);
            harmony.Patch(make, prefix: new HarmonyMethod(typeof(TerraPretyMapsPatch), nameof(BeforeUpheaval)));
        });
        TryPart(log, "ocean map", () =>
        {
            var make = Known(oceanType, "GenLayer", "8442DC6D06A108A8");
            // The mod's remapping of a noise is only reached through an interface here, so it doesn't show in the code of this map, but it does in that of the landforms.
            Known(landformType, "GenLayer", "AAF3EFB8BA68EACF");
            oceans = new(make);
            harmony.Patch(make, prefix: new HarmonyMethod(typeof(TerraPretyMapsPatch), nameof(BeforeOceans)));
        });
        TryPart(log, "landform map", () =>
        {
            var make = Known(landformType, "GenLayer", "AAF3EFB8BA68EACF");
            Known(landformType, "AddHeightmapToRegion", "82E91D2E66E3DD12");
            var position = Known(oceanType, "ContinentalPosition", "188DA4D3CEA9D478");
            var opacity = Known(oceanType, "CoastOpacity", "3A009F858035758A");
            landforms = new(make, position, opacity);
            harmony.Patch(make, prefix: new HarmonyMethod(typeof(TerraPretyMapsPatch), nameof(BeforeLandforms)));
        });
        TryPart(log, "coast map", () =>
        {
            var make = Known(coastType, "GenLayer", "18EB7F16A0EFCC8C");
            coasts = new(make);
            harmony.Patch(make, prefix: new HarmonyMethod(typeof(TerraPretyMapsPatch), nameof(BeforeCoasts)));
        });
        TryPart(log, "coast map cache", () =>
        {
            var keep = Known(coastType, "GenLayerAndAddToCache", "392B24ACD05569E7");
            coastCache = new(keep);
            harmony.Patch(keep, postfix: new HarmonyMethod(typeof(TerraPretyMapsPatch), nameof(AfterCoastKept)));
        });
    }

    static void TryPart(ILogger log, string name, Action apply)
    {
        try { apply(); }
        catch (Exception e) { log.Notification("[mikefix] Left Terra Prety {0} to the mod: {1}", name, e.Message); }
    }

    static MethodInfo Known(Type? type, string name, string fingerprint) =>
        type != null && AccessTools.DeclaredMethod(type, name) is { } method && KnownCode.IsSame(method, fingerprint) ? method
            : throw new NotSupportedException("this version has other code than the speed-up was written for");

    // True means that the mod does it, as if we weren't there. Last, so that ours is inside of what others put around it (CheckedMods.OnlyWaits).

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeUpheaval(object __instance, int sizeX, int sizeZ, ref int[] __result) =>
        upheaval is not { MayRun: true } part || part.Make(__instance, sizeX, sizeZ, ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeOceans(object __instance, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] __result) =>
        oceans is not { MayRun: true } part || part.Make(__instance, xCoord, zCoord, sizeX, sizeZ, ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeLandforms(object __instance, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] __result) =>
        landforms is not { MayRun: true } part || part.Make(__instance, xCoord, zCoord, sizeX, sizeZ, ref __result);

    [HarmonyPriority(Priority.Last)]
    internal static bool BeforeCoasts(object __instance, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] __result) =>
        coasts is not { MayRun: true } part || part.Make(__instance, xCoord, zCoord, sizeX, sizeZ, ref __result);

    internal static void AfterCoastKept(object __instance, int xCoord, int zCoord)
    {
        if (coastCache is { MayRun: true } part) part.Limit(__instance, new XZ(xCoord, zCoord));
    }
}

/// <summary>One of the mod's methods that ours takes the place of. Steps aside if another mod has patched it or anything it calls in Terra Prety, as some of that isn't called any more.</summary>
internal class TerraPretyPart(params MethodBase[] replaced)
{
    internal const string Setting = nameof(MikeFixConfig.SpeedUpTerraPretyMaps);

    readonly GameMethod methods = new(Setting, [.. replaced.SelectMany(m => KnownCode.CalledBy(m)).Distinct()]);

    public virtual bool MayRun => MF.Config.SpeedUpTerraPretyMaps && methods.IsUnchanged;

    protected static Type TypeOf(string name) => AccessTools.TypeByName(name) ?? throw new TypeLoadException($"{name} is missing");
}

/// <summary>Fields of one class of the mod, looked up when the patch is applied. Only for what is read once per map: each number is put in a box for it.</summary>
internal sealed class ModFields(Type type, params string[] names)
{
    readonly Dictionary<string, FieldInfo> fields = names.ToDictionary(n => n, n => AccessTools.DeclaredField(type, n) ?? throw new MissingFieldException(type.FullName, n));

    public T? Get<T>(object? of, string name) => (T?)fields[name].GetValue(of);

    public void Set(object? of, string name, object value) => fields[name].SetValue(of, value);
}

/// <summary>The mod's small pieces of arithmetic, without anything that is shared between threads.</summary>
internal static class TerraPretyMath
{
    const long Multiplier = 6364136223846793005L, Increment = 1442695040888963407L;

    /// <summary>NoiseRemapper.GetValueAt: a curve through some points, with straight lines between them. It starts at 0, 0 and ends at 1, 1.</summary>
    public static double Remap(double value, double[]? keys, double[]? values)
    {
        if (keys == null || values == null || keys.Length != values.Length) return value;
        double lastKey = 0.0, last = 0.0;
        for (int i = 0; i <= keys.Length; i++)
        {
            double key = i < keys.Length ? keys[i] : 1.0, next = i < keys.Length ? values[i] : 1.0;
            if (key > value) return GameMath.Lerp(last, next, (value - lastKey) / (key - lastKey));
            (lastKey, last) = (key, next);
        }
        return last;
    }

    /// <summary>Whether <see cref="Remap"/> makes a finite number of everything, so that 0 times it is 0.</summary>
    public static bool IsFinite(double[]? keys, double[]? values) =>
        keys != null && values != null && keys.Length == values.Length && Array.TrueForAll(keys, double.IsFinite) && Array.TrueForAll(values, double.IsFinite);

    /// <summary>NoiseBase.InitPositionSeed. The game keeps the number in the noise, where threads would overwrite each other's.</summary>
    public static long SeedAt(long mapSeed, int x, int z)
    {
        long seed = mapSeed * (mapSeed * Multiplier + Increment) + x;
        seed = seed * (seed * Multiplier + Increment) + z;
        seed = seed * (seed * Multiplier + Increment) + x;
        return seed * (seed * Multiplier + Increment) + z;
    }

    /// <summary>NoiseBase.NextInt.</summary>
    public static int NextInt(ref long seed, long mapSeed, int max)
    {
        int number = (int)((seed >> 24) % max);
        if (number < 0) number += max;
        seed *= seed * Multiplier + Increment;
        seed += mapSeed;
        return number;
    }

    /// <summary>MidpointDistFromPointNoise.getValueAt: how far it is to the middle of the cell, or -1 if the cell has none.</summary>
    public static double MidpointAt(long mapSeed, double scale, float chance, int x, int z)
    {
        double atX = (double)x / scale, atZ = (double)z / scale;
        int cellX = (int)atX, cellZ = (int)atZ;
        long seed = SeedAt(mapSeed, cellX, cellZ);
        if ((double)chance < (double)NextInt(ref seed, mapSeed, 10000) / 10000.0) return -1.0;
        double inX = atX - (double)cellX, inZ = atZ - (double)cellZ;
        return (double)GameMath.Sqrt((inX - 0.5) * (inX - 0.5) + (inZ - 0.5) * (inZ - 0.5)) / 1.4142135623730951;
    }

    /// <summary>LandformHeightNoise.ApertureMask.</summary>
    public static double Aperture(double noise, double threshold, double sharpness)
    {
        if (sharpness <= 0.0) return noise >= threshold ? 1.0 : 0.0;
        double part = GameMath.Clamp((noise - (threshold - sharpness)) / (2.0 * sharpness), 0.0, 1.0);
        return part * part * (3.0 - 2.0 * part);
    }
}

/// <summary>The mod's NoiseRemapper objects.</summary>
internal sealed class Remappers(Type type)
{
    readonly Type type = type;
    readonly ModFields fields = new(type, "baseNoise", "keys", "thresholds");

    /// <summary>The curve of one, if it is put over that noise. Only then can the noise be asked by itself.</summary>
    public bool Over(object? remapper, object noise, out double[]? keys, out double[]? values)
    {
        (keys, values) = (null, null);
        if (remapper?.GetType() != type || !ReferenceEquals(fields.Get<object>(remapper, "baseNoise"), noise)) return false;
        (keys, values) = (fields.Get<double[]>(remapper, "keys"), fields.Get<double[]>(remapper, "thresholds"));
        return true;
    }
}

/// <summary>MapLayerContinentalUpheaval.GenLayer. The mod multiplies everything by the strength of the upheaval, which is 0 in this version.</summary>
internal sealed class UpheavalLayer(MethodInfo make) : TerraPretyPart(make)
{
    readonly ModFields layer = new(make.DeclaringType!, "upliftAmount");

    public bool Make(object map, int sizeX, int sizeZ, ref int[] result)
    {
        if (sizeX < 0 || sizeZ < 0 || layer.Get<float>(map, "upliftAmount") != 0f) return true;
        result = new int[sizeX * sizeZ];
        return false;
    }
}

/// <summary>MapLayerOceansSmooth.GenLayer. The noises only read what they were made with, so all rows can ask them at once.</summary>
internal sealed class OceanLayer(MethodInfo make) : TerraPretyPart(make)
{
    readonly ModFields layer = new(make.DeclaringType!, "voronoiNoise", "oceanNoise", "noisegenX", "noisegenY", "wobbleIntensity");
    readonly Remappers remappers = new(TypeOf("TerraPrety.NoiseRemapper"));
    readonly Type voronoiType = TypeOf("TerraPrety.Noise.VoronoiNoise");
    readonly MethodInfo voronoiAt = AccessTools.DeclaredMethod(TypeOf("TerraPrety.Noise.VoronoiNoise"), "getValueAt") ?? throw new MissingMethodException("VoronoiNoise", "getValueAt");

    public bool Make(object map, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] result)
    {
        if (sizeX <= 0 || sizeZ <= 0 || layer.Get<object>(map, "voronoiNoise") is not { } voronoi || voronoi.GetType() != voronoiType
            || !remappers.Over(layer.Get<object>(map, "oceanNoise"), voronoi, out var keys, out var values)
            || layer.Get<NormalizedSimplexNoise>(map, "noisegenX") is not { } wobbleX || layer.Get<NormalizedSimplexNoise>(map, "noisegenY") is not { } wobbleZ) return true;
        float intensity = layer.Get<float>(map, "wobbleIntensity");
        var centers = voronoiAt.CreateDelegate<System.Func<int, int, double>>(voronoi);
        var made = new int[sizeX * sizeZ];
        Threads.For(sizeZ, j =>
        {
            for (int i = 0; i < sizeX; i++)
            {
                int x = xCoord + i, z = zCoord + j;
                double much = centers(x, z);
                int movedX = x + (int)((double)intensity * wobbleX.Noise((double)x, (double)z) * much);
                int movedZ = z + (int)((double)intensity * wobbleZ.Noise((double)x, (double)z) * much);
                made[j * sizeX + i] = (int)(TerraPretyMath.Remap(centers(movedX, movedZ), keys, values) * 255.0);
            }
        });
        result = made;
        return false;
    }
}

/// <summary>MapLayerLandformsSmooth.GenLayer: which landform is where, and with it how high the land is, where mountain ranges are and how far they lift it.</summary>
internal sealed class LandformLayer : TerraPretyPart
{
    static readonly MethodBase[] seedMethods = [.. TerrainGenPatch.Named(typeof(NoiseBase), nameof(NoiseBase.InitPositionSeed), nameof(NoiseBase.NextInt))];
    static readonly AccessTools.FieldRef<NoiseBase, long> mapSeedOf = AccessTools.FieldRefAccess<NoiseBase, long>("mapGenSeed");

    readonly ModFields layer, noise, limits, limit, heights, point, midpoint, config, oceans;
    readonly Remappers remappers;
    readonly MethodInfo position, setForcedPoints, findForcedLandform, prepare, inlandRange;

    public LandformLayer(MethodInfo make, MethodInfo position, MethodInfo opacity) : base(make, position, opacity)
    {
        if (!SeedsAreTheSame()) throw new NotSupportedException("this version of the game has other random numbers than the speed-up was written for");
        this.position = position;
        Type noiseType = TypeOf("TerraPrety.LandformHeights.LandformHeightNoise"), heightType = TypeOf("TerraPrety.LandformHeights.WeightedNormalizedSimplexNoise");
        layer = new(make.DeclaringType!, "noiseLandforms", "climateNoise", "noisegenX", "noisegenY", "wobbleIntensity", "forcedPointsInit");
        noise = new(noiseType, "landforms", "landformsHeights", "heightNoise", "config", "fallbackParentLandformID", "scale", "mapGenSeed", "mountainRangeWobbleX", "mountainRangeWobbleZ",
            "mountainRangeWobbleIntensity", "inlandApertureMaskNoise", "coastalApertureMaskNoise", "heightMapValues", "mountainRangeMapValues", "upliftMapValues", "xPos", "zPos");
        limits = new(TypeOf("TerraPrety.LandformHeights.LandformsHeightsWorldProperty"), "LandformHeightsByIndex");
        limit = new(TypeOf("TerraPrety.LandformHeights.LandformGenHeight"), "minHeight", "maxHeight");
        heights = new(heightType, "SimplexNoise", "MidZonePointGen", "RemappedMidZone", "MountainTargetHeight", "RequiredPoints", "PointsOutwardsNeedingAverage", "MidTargetHeight",
            "LowThreshForNoMids", "LowThreshSmoothFactor");
        point = new(TypeOf("TerraPrety.LandformHeights.RequiredHeightPoints"), "x", "z", "radius", "centerHeight");
        midpoint = new(TypeOf("TerraPrety.LandformHeights.MidpointDistFromPointNoise"), "scale", "chanceForMidZone");
        config = new(TypeOf("TerraPrety.WorldGenConfig"), "coastTargetLandformHeight", "coastMinOpacity", "coastFullOpacity", "mountainRangeFadeStartPositionInContinent", "mountainRangeFadeEndPositionInContinent",
            "inlandMountainRangeApertureMaskThreshold", "inlandMountainRangeApertureMaskSharpness", "coastalMountainRangeApertureMaskThreshold", "coastalMountainRangeApertureMaskSharpness",
            "coastalMountainRangeBandPositionInContinent", "coastalMountainRangeBandBaseWidth", "coastalMountainRangeKeys", "coastalMountainRangeValues");
        oceans = new(position.DeclaringType!, "Instance", "voronoiNoise", "oceanAndCoastNoise");
        remappers = new(TypeOf("TerraPrety.NoiseRemapper"));
        setForcedPoints = Method(noiseType, "SetForcedHeightPoints");
        findForcedLandform = Method(noiseType, "FindForcedLandformID");
        prepare = Method(noiseType, "PrepareForNewHeightmap");
        inlandRange = Method(heightType, "InlandMountainRangeMaskValue");
    }

    static MethodInfo Method(Type type, string name) => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.Name, name);

    sealed class Seeds(long seed) : NoiseBase(seed);

    /// <summary>The mod uses the game's own random numbers for the middle of the land. Tried out, instead of trusting that they never change.</summary>
    internal static bool SeedsAreTheSame()
    {
        foreach (long world in new[] { 1L, -5L, 123456789012L })
        {
            var game = new Seeds(world);
            long mapSeed = mapSeedOf(game);
            foreach (var (x, z) in new[] { (0, 0), (31, -7), (-1000, 512000) })
            {
                game.InitPositionSeed(x, z);
                long seed = TerraPretyMath.SeedAt(mapSeed, x, z);
                if (game.NextInt(10000) != TerraPretyMath.NextInt(ref seed, mapSeed, 10000) || game.NextInt(101) != TerraPretyMath.NextInt(ref seed, mapSeed, 101)) return false;
            }
        }
        return true;
    }

    public bool Make(object map, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] result)
    {
        if (sizeX <= 0 || sizeZ <= 0 || layer.Get<object>(null, "noiseLandforms") is not { } noises) return true;
        if (GameCode.OtherOwners(seedMethods) is { Length: > 0 } others)
        {
            StepAside.Note(Setting, seedMethods[0], others);
            return true;
        }
        if (!layer.Get<bool>(map, "forcedPointsInit"))
        {
            layer.Set(map, "forcedPointsInit", true);
            setForcedPoints.CreateDelegate<Action>(noises)();
            findForcedLandform.CreateDelegate<Action>(noises)();
        }
        if (Look(map, noises) is not { } region || !region.LookAround(xCoord, zCoord, sizeX, sizeZ)) return true;

        // The mod reads these three again on this thread, to put them into the region.
        prepare.CreateDelegate<Action<int, int, int, int>>(noises)(xCoord, zCoord, sizeX, sizeZ);
        if (noise.Get<int[]>(null, "heightMapValues") is not { } heightMap || noise.Get<int[]>(null, "mountainRangeMapValues") is not { } rangeMap || noise.Get<int[]>(null, "upliftMapValues") is not { } upliftMap) return true;
        result = region.Make(heightMap, rangeMap, upliftMap);
        // Where the mod is after the last place.
        noise.Set(null, "xPos", sizeX);
        noise.Set(null, "zPos", 0);
        return false;
    }

    /// <summary>Everything the map is made with. Null if something isn't as expected.</summary>
    LandformRegion? Look(object map, object noises)
    {
        if (oceans.Get<object>(null, "Instance") is not { } ocean || noise.Get<object>(noises, "heightNoise") is not { } height || noise.Get<object>(noises, "config") is not { } settings
            || oceans.Get<object>(ocean, "voronoiNoise") is not { } voronoi || !remappers.Over(oceans.Get<object>(ocean, "oceanAndCoastNoise"), voronoi, out var coastKeys, out var coastValues)
            || heights.Get<NoiseBase>(height, "MidZonePointGen") is not { } mid || !remappers.Over(heights.Get<object>(height, "RemappedMidZone"), mid, out var midKeys, out var midValues)
            || heights.Get<NormalizedSimplexNoise>(height, "SimplexNoise") is not { } heightNoise || layer.Get<NoiseClimate>(map, "climateNoise") is not { } climate
            || layer.Get<NormalizedSimplexNoise>(map, "noisegenX") is not { } wobbleX || layer.Get<NormalizedSimplexNoise>(map, "noisegenY") is not { } wobbleZ
            || noise.Get<NormalizedSimplexNoise>(noises, "mountainRangeWobbleX") is not { } rangeWobbleX || noise.Get<NormalizedSimplexNoise>(noises, "mountainRangeWobbleZ") is not { } rangeWobbleZ
            || noise.Get<NormalizedSimplexNoise>(noises, "inlandApertureMaskNoise") is not { } inlandAperture || noise.Get<NormalizedSimplexNoise>(noises, "coastalApertureMaskNoise") is not { } coastalAperture
            || noise.Get<LandformsWorldProperty>(null, "landforms")?.Variants is not { Length: > 0 } variants || noise.Get<object>(null, "landformsHeights") is not { } allLimits
            || limits.Get<object[]>(allLimits, "LandformHeightsByIndex") is not { } byIndex || byIndex.Length < variants.Length) return null;
        int fallback = noise.Get<int>(noises, "fallbackParentLandformID");
        if (fallback < 0 || fallback >= variants.Length) return null;

        var choices = new LandformRegion.Choice[variants.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            if (variants[i] is not { } variant || byIndex[i] is not { } its) return null;
            choices[i] = new() { Landform = variant, Weight = variant.Weight, MinHeight = limit.Get<double>(its, "minHeight"), MaxHeight = limit.Get<double>(its, "maxHeight") };
        }
        var forced = new List<LandformRegion.ForcedPoint>();
        foreach (var one in heights.Get<IEnumerable>(height, "RequiredPoints") ?? Array.Empty<object>())
            forced.Add(new(point.Get<int>(one, "x"), point.Get<int>(one, "z"), point.Get<int>(one, "radius"), point.Get<double>(one, "centerHeight")));

        double[]? rangeKeys = config.Get<double[]>(settings, "coastalMountainRangeKeys"), rangeValues = config.Get<double[]>(settings, "coastalMountainRangeValues");
        return new()
        {
            Climate = climate, WobbleX = wobbleX, WobbleZ = wobbleZ, Wobble = layer.Get<float>(map, "wobbleIntensity"),
            RangeWobbleX = rangeWobbleX, RangeWobbleZ = rangeWobbleZ, RangeWobble = noise.Get<float>(noises, "mountainRangeWobbleIntensity"),
            InlandRange = inlandRange.CreateDelegate<System.Func<int, int, double>>(height), PositionInContinent = position.CreateDelegate<System.Func<int, int, double>>(ocean),
            InlandAperture = inlandAperture, InlandThreshold = config.Get<float>(settings, "inlandMountainRangeApertureMaskThreshold"), InlandSharpness = config.Get<float>(settings, "inlandMountainRangeApertureMaskSharpness"),
            CoastalAperture = coastalAperture, CoastalThreshold = config.Get<float>(settings, "coastalMountainRangeApertureMaskThreshold"), CoastalSharpness = config.Get<float>(settings, "coastalMountainRangeApertureMaskSharpness"),
            BandPosition = config.Get<double>(settings, "coastalMountainRangeBandPositionInContinent"), BandWidth = config.Get<double>(settings, "coastalMountainRangeBandBaseWidth"),
            RangeKeys = rangeKeys, RangeValues = rangeValues, RangeIsFinite = TerraPretyMath.IsFinite(rangeKeys, rangeValues),
            FadeStart = config.Get<double>(settings, "mountainRangeFadeStartPositionInContinent"), FadeEnd = config.Get<double>(settings, "mountainRangeFadeEndPositionInContinent"),
            CoastKeys = coastKeys, CoastValues = coastValues, CoastHeight = config.Get<double>(settings, "coastTargetLandformHeight"),
            CoastMin = config.Get<double>(settings, "coastMinOpacity"), CoastFull = config.Get<double>(settings, "coastFullOpacity"),
            HeightNoise = heightNoise, MidSeed = mapSeedOf(mid), MidScale = midpoint.Get<double>(mid, "scale"), MidChance = midpoint.Get<float>(mid, "chanceForMidZone"), MidKeys = midKeys, MidValues = midValues,
            MidHeight = heights.Get<float>(height, "MidTargetHeight"), LowThreshold = heights.Get<float>(height, "LowThreshForNoMids"), LowSmoothing = heights.Get<float>(height, "LowThreshSmoothFactor"),
            MountainHeight = heights.Get<float>(height, "MountainTargetHeight"), ForcedReach = heights.Get<float>(height, "PointsOutwardsNeedingAverage"), Forced = [.. forced],
            Choices = choices, Fallback = fallback, Scale = noise.Get<float>(noises, "scale"), Seed = noise.Get<long>(noises, "mapGenSeed"),
        };
    }
}

/// <summary>One landform map while it is made.</summary>
internal sealed class LandformRegion
{
    /// <summary>A landform with the heights it may be at.</summary>
    public struct Choice
    {
        public LandformVariant Landform;
        public double Weight, MinHeight, MaxHeight;
    }

    /// <summary>A place that has to have a certain height, for a story location.</summary>
    public readonly record struct ForcedPoint(int X, int Z, int Radius, double Height);

    public required NoiseClimate Climate;
    public required NormalizedSimplexNoise WobbleX, WobbleZ, RangeWobbleX, RangeWobbleZ, InlandAperture, CoastalAperture, HeightNoise;
    public required System.Func<int, int, double> InlandRange, PositionInContinent;
    public required float Wobble, RangeWobble, InlandThreshold, InlandSharpness, CoastalThreshold, CoastalSharpness, MidChance, MidHeight, LowThreshold, LowSmoothing, MountainHeight, ForcedReach, Scale;
    public required double BandPosition, BandWidth, FadeStart, FadeEnd, CoastHeight, CoastMin, CoastFull, MidScale;
    public required double[]? RangeKeys, RangeValues, CoastKeys, CoastValues, MidKeys, MidValues;
    public required bool RangeIsFinite;
    public required long Seed, MidSeed;
    public required int Fallback;
    public required Choice[] Choices;
    public required ForcedPoint[] Forced;

    /// <summary>More than this many places in the continent are left to the mod. Usual are some thousand.</summary>
    const long MostPositions = 1 << 22;

    int startX, startZ, sizeX, sizeZ;
    int[] movedX = [], movedZ = [], rangeX = [], rangeZ = [], climates = [];
    double[] coastalMask = [];
    int firstX, firstZ, wide;
    double[] positions = [];

    static int ToOcean(int at) => at * TerraGenConfig.landformMapScale / TerraGenConfig.oceanMapScale;

    /// <summary>Where each place gets its values from, and those of them that many places share. Changes nothing in the mod. False if that would be too many.</summary>
    public bool LookAround(int xCoord, int zCoord, int sizeX, int sizeZ)
    {
        (startX, startZ, this.sizeX, this.sizeZ) = (xCoord, zCoord, sizeX, sizeZ);
        int count = sizeX * sizeZ;
        (movedX, movedZ, rangeX, rangeZ, climates, coastalMask) = (new int[count], new int[count], new int[count], new int[count], new int[count], new double[count]);
        Threads.For(sizeZ, LookAtRow);

        // The noise of the climate may come from another mod, so it is only asked by the thread that the game would ask it with.
        var known = new Dictionary<(int X, int Z), int>();
        var needed = new HashSet<(int X, int Z)>();
        for (int i = 0; i < sizeX; i++)
        {
            for (int j = 0; j < sizeZ; j++)
            {
                int at = j * sizeX + i;
                (int X, int Z) cell = (movedX[at] / TerraGenConfig.climateMapScale, movedZ[at] / TerraGenConfig.climateMapScale);
                if (!known.TryGetValue(cell, out int climate)) known[cell] = climate = Climate.GetLerpedClimateAt((double)cell.X, (double)cell.Z);
                climates[at] = climate;
                needed.Add((ToOcean(startX + i), ToOcean(startZ + j)));
                needed.Add((ToOcean(movedX[at]), ToOcean(movedZ[at])));
                if (HasCoastalRange(at)) needed.Add((ToOcean(rangeX[at]), ToOcean(rangeZ[at])));
            }
        }
        return LookAtContinent([.. needed]);
    }

    /// <summary>The coastal ranges are multiplied with the mask. Where that is 0, they needn't be known.</summary>
    bool HasCoastalRange(int at) => !RangeIsFinite || coastalMask[at] != 0.0;

    void LookAtRow(int j)
    {
        for (int i = 0; i < sizeX; i++)
        {
            int x = startX + i, z = startZ + j, at = j * sizeX + i;
            movedX[at] = x + (int)((double)Wobble * WobbleX.Noise((double)x, (double)z) * 1.2000000476837158);
            movedZ[at] = z + (int)((double)Wobble * WobbleZ.Noise((double)x, (double)z) * 1.2000000476837158);
            // MountainRangeWobble
            rangeX[at] = x + (int)((double)RangeWobble * RangeWobbleX.Noise((double)x, (double)z));
            rangeZ[at] = z + (int)((double)RangeWobble * RangeWobbleZ.Noise((double)x, (double)z));
            coastalMask[at] = TerraPretyMath.Aperture(CoastalAperture.Noise((double)x, (double)z), CoastalThreshold, CoastalSharpness);
        }
    }

    /// <summary>Asks for each place in the continent once, before the map is made, so that no thread has to wait for another then.</summary>
    bool LookAtContinent((int X, int Z)[] needed)
    {
        (firstX, firstZ) = (needed.Min(n => n.X), needed.Min(n => n.Z));
        long width = (long)needed.Max(n => n.X) - firstX + 1, depth = (long)needed.Max(n => n.Z) - firstZ + 1;
        if (width > MostPositions || depth > MostPositions || width * depth > MostPositions) return false;
        wide = (int)width;
        positions = new double[wide * (int)depth];
        const int AtOnce = 16;
        Threads.For((needed.Length + AtOnce - 1) / AtOnce, part =>
        {
            foreach (var (x, z) in needed.AsSpan(part * AtOnce, Math.Min(AtOnce, needed.Length - part * AtOnce))) positions[(z - firstZ) * wide + x - firstX] = PositionInContinent(x, z);
        });
        return true;
    }

    double PositionAt(int x, int z) => positions[(ToOcean(z) - firstZ) * wide + ToOcean(x) - firstX];

    public int[] Make(int[] heightMap, int[] rangeMap, int[] upliftMap)
    {
        var landforms = new int[sizeX * sizeZ];
        Threads.For(sizeZ, j =>
        {
            Span<double> weights = Choices.Length <= 256 ? stackalloc double[256] : new double[Choices.Length];
            for (int i = 0; i < sizeX; i++)
            {
                int at = j * sizeX + i, climate = climates[at];
                int rain = (climate >> 8) & 0xFF, temperature = Vintagestory.API.Common.Climate.GetScaledAdjustedTemperature((climate >> 16) & 0xFF, 0);
                double range = RangeAt(startX + i, startZ + j, at);

                // GetParentLandformIndexAt
                var (low, forced) = LoweredHeight(movedX[at], movedZ[at]);
                double lift = range - forced, height = Lift(low, lift);
                heightMap[at] = (int)(height * 10000.0);
                rangeMap[at] = (int)(GameMath.Clamp(range, 0.0, 1.0) * 255.0);
                upliftMap[at] = lift > 0.5 ? (int)((lift - 0.5) * -128.0) : 0;
                landforms[at] = LandformAt(movedX[at], movedZ[at], height, temperature, rain, weights);
            }
        });
        return landforms;
    }

    /// <summary>FinalMountainRangeMask: how much of a mountain range there is.</summary>
    double RangeAt(int x, int z, int at)
    {
        double inland = InlandRange(rangeX[at], rangeZ[at]) * TerraPretyMath.Aperture(InlandAperture.Noise((double)x, (double)z), InlandThreshold, InlandSharpness);
        double coastal = HasCoastalRange(at) ? CoastalRange(rangeX[at], rangeZ[at]) * coastalMask[at] : 0.0;
        // OceanFadeMountainRange
        double fade = GameMath.Clamp((PositionAt(x, z) - FadeStart) / (FadeEnd - FadeStart), 0.0, 1.0);
        return Math.Max(inland, coastal) * (1.0 - GameMath.Clamp(fade, 0.0, 1.0));
    }

    /// <summary>CoastalMountainRangeRaw.</summary>
    double CoastalRange(int x, int z)
    {
        double near = 1.0 - Math.Abs(PositionAt(x, z) - BandPosition) / BandWidth;
        return near <= 0.0 ? 0.0 : TerraPretyMath.Remap(near, RangeKeys, RangeValues);
    }

    /// <summary>CoastalMapLoweredHeight, and how much a story location decides the height here.</summary>
    (double Height, double Forced) LoweredHeight(int x, int z)
    {
        var (height, forced) = HeightAt(x, z);
        if (height <= CoastHeight) return (height, forced);
        // CoastOpacity is the same place in the continent, on another curve.
        double coast = Math.Clamp((TerraPretyMath.Remap(PositionAt(x, z), CoastKeys, CoastValues) - CoastMin) / (CoastFull - CoastMin), 0.0, 1.0) - forced;
        return coast <= 0.0 ? (height, forced) : (GameMath.Lerp(height, CoastHeight, coast), forced);
    }

    /// <summary>LiftTowardMountainRangeTargetHeight.</summary>
    double Lift(double height, double range)
    {
        if (range <= 0.0) return height;
        double lifted = GameMath.Lerp(height, (double)MountainHeight, range);
        return lifted > height ? lifted : height;
    }

    /// <summary>WeightedNormalizedSimplexNoise.Height.</summary>
    (double Height, double Forced) HeightAt(int x, int z)
    {
        int nearest = -1, least = int.MaxValue;
        for (int i = 0; i < Forced.Length; i++)
        {
            ref readonly var one = ref Forced[i];
            if (one.X == x && one.Z == z) return (one.Height, 1.0);
            int reach = (int)(ForcedReach * (float)one.Radius);
            reach += reach / 2;
            if (!(x > one.X - reach && x < one.X + reach && z > one.Z - reach && z < one.Z + reach)) continue;
            int offX = one.X - x, offZ = one.Z - z, distance = (int)Math.Sqrt(offX * offX + offZ * offZ);
            if (distance < least) (least, nearest) = (distance, i);
        }

        double noise = HeightNoise.Noise((double)x, (double)z), height = noise;
        float from = LowThreshold - LowSmoothing;
        if (noise >= (double)from)
        {
            double middle = TerraPretyMath.MidpointAt(MidSeed, MidScale, MidChance, x, z);
            if (middle >= 0.0)
            {
                middle = TerraPretyMath.Remap(middle, MidKeys, MidValues);
                float to = LowThreshold + LowSmoothing;
                if (noise <= (double)to) middle = GameMath.Lerp(0.0, middle, (noise - (double)from) / (double)(to - from));
                height = GameMath.Lerp(noise, (double)MidHeight, middle);
            }
        }
        if (nearest < 0) return (height, 0.0);

        // GetAdjustmentFromGaussian
        var point = Forced[nearest];
        float square = MathF.Pow((int)(ForcedReach * (float)point.Radius) / 2, 2f);
        double much = Math.Exp(0.0 - (Math.Pow(point.X - x, 2.0) / (double)(2f * square) + Math.Pow(point.Z - z, 2.0) / (double)(2f * square)));
        return (GameMath.Lerp(height, point.Height, much), much);
    }

    /// <summary>GetLandformIndexAt, with the height already known.</summary>
    int LandformAt(int x, int z, double height, int temperature, int rain, Span<double> weights)
    {
        int parent = ParentAt((int)((float)x / Scale), (int)((float)z / Scale), height, temperature, rain, weights);
        if (Choices[parent].Landform.Mutations is not { Length: > 0 } mutations) return parent;
        long seed = TerraPretyMath.SeedAt(Seed, x / 2, z / 2);
        float roll = (float)TerraPretyMath.NextInt(ref seed, Seed, 101) / 100f;
        foreach (var mutation in mutations)
        {
            if (mutation.UseClimateMap && !Suits(mutation, temperature, rain)) continue;
            roll -= mutation.Chance;
            if (roll <= 0f) return mutation.index;
        }
        return parent;
    }

    int ParentAt(int x, int z, double height, int temperature, int rain, Span<double> weights)
    {
        var choices = Choices;
        double sum = 0.0;
        for (int i = 0; i < choices.Length; i++)
        {
            ref readonly var choice = ref choices[i];
            double weight = choice.Weight;
            if (height < choice.MinHeight || height > choice.MaxHeight) weight = 0.0;
            if (weight != 0.0 && choice.Landform.UseClimateMap && !Suits(choice.Landform, temperature, rain)) weight = 0.0;
            weights[i] = weight;
            sum += weight;
        }
        if (sum <= 0.0) return choices[Fallback].Landform.index;
        long seed = TerraPretyMath.SeedAt(Seed, x, z);
        double roll = sum * (double)TerraPretyMath.NextInt(ref seed, Seed, 10000) / 10000.0;
        for (int i = 0; i < choices.Length; i++)
        {
            // Also those with a weight of 0: a roll of 0 takes the first.
            roll -= weights[i];
            if (roll <= 0.0) return choices[i].Landform.index;
        }
        return choices[^1].Landform.index;
    }

    static bool Suits(LandformVariant landform, int temperature, int rain) =>
        rain - GameMath.Clamp(rain, landform.MinRain, landform.MaxRain) == 0 && (float)temperature - GameMath.Clamp((float)temperature, landform.MinTemp, landform.MaxTemp) == 0f;
}

/// <summary>CoastMap.GenLayer: where the sea reaches at sea level, 1, and where it meets the land, 2.</summary>
internal sealed class CoastLayer(MethodInfo make) : TerraPretyPart(make)
{
    /// <summary>The game's methods that aren't called any more, but worked out here.</summary>
    static readonly GameMethod replaced = new(Setting, TerrainGenPatch.NoiseAndWeights);

    readonly ModFields layer = new(make.DeclaringType!, "coastCache", "sapi", "OceanMap", "OceanGenMap", "LandformLerpMap", "terrainGenOctaves", "landformLength", "coastalInnerSize", "landformInnerSize",
        "hardMinimumOceanicity", "softMinimumOceanicity", "maximumOceanicity", "terrainYThresholds", "terrainNoise", "numBlocksInOceanMapTile", "numBlocksInLandformMapTile", "regionSize", "oceanicityFac",
        "distort2dx", "distort2dz");
    readonly ModFields system = new(TypeOf("TerraPrety.TerraPretyModSystem"), "landforms");
    readonly MethodInfo oceanicityAt = AccessTools.DeclaredMethod(TypeOf("MapLayer.MapLayerOceansSmooth"), "GetOceanicityAt") ?? throw new MissingMethodException("MapLayerOceansSmooth", "GetOceanicityAt");

    public override bool MayRun => base.MayRun && replaced.IsUnchanged;

    public bool Make(object map, int xCoord, int zCoord, int sizeX, int sizeZ, ref int[] result)
    {
        if (layer.Get<Dictionary<XZ, int[]>>(map, "coastCache") is not { } cache) return true;
        if (cache.TryGetValue(new XZ(xCoord, zCoord), out var known))
        {
            result = known;
            return false;
        }
        int coastSize = layer.Get<int>(map, "coastalInnerSize");
        if (sizeX <= 0 || sizeZ <= 0 || coastSize <= 0 || layer.Get<IntDataMap2D>(map, "OceanMap") is not { } oceans) return true;
        int least = layer.Get<int>(map, "hardMinimumOceanicity"), enough = layer.Get<int>(map, "softMinimumOceanicity"), most = layer.Get<int>(map, "maximumOceanicity");

        // Far inland and far out at sea, this is all there is to do.
        int[] made = new int[sizeX * sizeZ], ocean = new int[made.Length];
        var settled = new bool[made.Length];
        bool isSettled = true;
        for (int k = 0; k < sizeZ; k++)
        {
            for (int j = 0; j < sizeX; j++)
            {
                int at = k * sizeX + j, value = ocean[at] = oceans.GetUnpaddedInt(j * oceans.InnerSize / coastSize, k * oceans.InnerSize / coastSize);
                if (value >= least && value <= most) isSettled = false;
                else
                {
                    settled[at] = true;
                    if (value >= least) made[at] = 1;
                }
            }
        }
        if (isSettled)
        {
            result = made;
            return false;
        }

        if (layer.Get<ICoreServerAPI>(map, "sapi") is not { } api || api.ModLoader.GetModSystem("TerraPrety.TerraPretyModSystem") is not { } mod || system.Get<LandformsWorldProperty>(mod, "landforms")?.LandFormsByIndex is not { } landforms
            || layer.Get<LerpedWeightedIndex2DMap>(map, "LandformLerpMap") is not { } landformsNear || layer.Get<float[][]>(map, "terrainYThresholds") is not { } curves
            || layer.Get<NewNormalizedSimplexFractalNoise>(map, "terrainNoise") is not { } noise || layer.Get<SimplexNoise>(map, "distort2dx") is not { } warpX || layer.Get<SimplexNoise>(map, "distort2dz") is not { } warpZ) return true;
        int count = layer.Get<int>(map, "landformLength"), octaves = noise.frequencies.Length, regionChunks = api.WorldManager.RegionSize / 32, sea = TerraGenConfig.seaLevel;
        float oceanFactor = layer.Get<float>(map, "oceanicityFac");
        if (regionChunks <= 0 || sea <= 0 || sea > short.MaxValue || octaves == 0 || layer.Get<int>(map, "terrainGenOctaves") < octaves || landforms.Length < count || curves.Length < count) return true;
        int shortest = int.MaxValue;
        for (int i = 0; i < count; i++) shortest = Math.Min(shortest, curves[i]?.Length ?? 0);
        for (int at = 0; at < ocean.Length; at++)
        {
            if (!settled[at] && sea + (int)((float)ocean[at] * oceanFactor) is var highest && (highest < 0 || Math.Max(highest, sea) >= shortest)) return true;
        }
        var oceanMaker = layer.Get<object>(map, "OceanGenMap");
        if (oceanMaker == null && least <= 0) return true;

        var region = new CoastRegion
        {
            StartX = xCoord, StartZ = zCoord, SizeX = sizeX, SizeZ = sizeZ, Least = least, Enough = enough, Sea = sea, Octaves = octaves, Count = count, OceanFactor = oceanFactor,
            Wide = layer.Get<int>(map, "landformInnerSize") / regionChunks, Landforms = landforms, Near = landformsNear, Curves = curves, Noise = noise, WarpX = warpX, WarpZ = warpZ,
            Ocean = ocean, Settled = settled, Wet = new bool[made.Length], Kinds = new CoastRegion.Kind[made.Length],
        };
        Threads.For((sizeX + 1) / 2, region.WorkOut);

        // In the mod's order.
        List<int> start = [], unsure = [];
        for (int j = 0; j < sizeX; j++)
        {
            for (int k = 0; k < sizeZ; k++)
            {
                int at = k * sizeX + j;
                if (region.Kinds[at] == CoastRegion.Kind.Start)
                {
                    start.Add(at);
                    made[at] = 1;
                }
                else if (region.Kinds[at] == CoastRegion.Kind.Unsure) unsure.Add(at);
            }
        }
        if (start.Count > 0 || unsure.Count > 0)
        {
            int landformTile = layer.Get<int>(map, "numBlocksInLandformMapTile"), oceanTile = layer.Get<int>(map, "numBlocksInOceanMapTile"), regionSize = layer.Get<int>(map, "regionSize");
            var oceanicity = oceanMaker == null ? null : oceanicityAt.CreateDelegate<System.Func<int, int, int>>(oceanMaker);
            CoastFlood.SeaBeyond? isSea = null;
            if (least <= 0 && oceanicity != null)
                isSea = (x, z, stepX, stepZ) => oceanicity(((xCoord + x) * landformTile + stepX * regionSize) / oceanTile, ((zCoord + z) * landformTile + stepZ * regionSize) / oceanTile) >= enough;
            CoastFlood.Fill(made, settled, region.Wet, sizeX, start, unsure, isSea);
        }
        result = made;
        return false;
    }
}

/// <summary>One coast map while it is made: at which places there is water at sea level.</summary>
internal sealed class CoastRegion
{
    public enum Kind : byte { None, Start, Unsure }

    public required int StartX, StartZ, SizeX, SizeZ, Least, Enough, Sea, Octaves, Count;
    public required float OceanFactor, Wide;
    public required LandformVariant[] Landforms;
    public required LerpedWeightedIndex2DMap Near;
    public required float[][] Curves;
    public required NewNormalizedSimplexFractalNoise Noise;
    public required SimplexNoise WarpX, WarpZ;
    public required int[] Ocean;
    /// <summary>Places that are known to be land or sea from the start.</summary>
    public required bool[] Settled;
    public required bool[] Wet;
    public required Kind[] Kinds;

    /// <summary>Two columns of the map. Four places at a time are in the same chunk, and the mod mixes the same landforms for them.</summary>
    public void WorkOut(int chunkX)
    {
        Span<double> cornerAmplitudes = stackalloc double[4 * Octaves], cornerThresholds = stackalloc double[4 * Octaves];
        Span<double> amplitudes = stackalloc double[Octaves], thresholds = stackalloc double[Octaves], bounds = stackalloc double[Octaves];
        Span<int> order = stackalloc int[Octaves];
        Span<TerrainShape.Octave> column = stackalloc TerrainShape.Octave[Octaves];
        LandformMixture? mixture = null;
        int half = TerraGenConfig.landformMapScale / 2;
        double middle = (double)((float)half * (1f / 32f)), frequencyY = 0.5 / TerraGenConfig.terrainNoiseVerticalScale;

        for (int chunkZ = 0; chunkZ < (SizeZ + 1) / 2; chunkZ++)
        {
            int endX = Math.Min(chunkX * 2 + 2, SizeX), endZ = Math.Min(chunkZ * 2 + 2, SizeZ);
            bool needed = false;
            for (int k = chunkZ * 2; k < endZ; k++) for (int j = chunkX * 2; j < endX; j++) needed |= !Settled[k * SizeX + j];
            if (!needed) continue;

            mixture ??= new(Near, Count);
            float atX = (float)chunkX * Wide, atZ = (float)chunkZ * Wide, halfWide = Wide / 2f;
            for (int corner = 0; corner < 4; corner++)
            {
                mixture.At((corner & 1) == 0 ? atX : atX + halfWide, (corner & 2) == 0 ? atZ : atZ + halfWide);
                mixture.Octaves(Landforms, cornerAmplitudes.Slice(corner * Octaves, Octaves), cornerThresholds.Slice(corner * Octaves, Octaves));
            }
            for (int l = 0; l < Octaves; l++)
            {
                amplitudes[l] = GameMath.BiLerp(cornerAmplitudes[l], cornerAmplitudes[Octaves + l], cornerAmplitudes[2 * Octaves + l], cornerAmplitudes[3 * Octaves + l], middle, middle);
                thresholds[l] = GameMath.BiLerp(cornerThresholds[l], cornerThresholds[Octaves + l], cornerThresholds[2 * Octaves + l], cornerThresholds[3 * Octaves + l], middle, middle);
            }
            mixture.At(atX + 0.5f, atZ + 0.5f);

            for (int j = chunkX * 2; j < endX; j++)
            {
                for (int k = chunkZ * 2; k < endZ; k++)
                {
                    int at = k * SizeX + j, value = Ocean[at];
                    if (Settled[at]) continue;
                    int blockX = StartX * TerraGenConfig.landformMapScale + j * TerraGenConfig.landformMapScale + half, blockZ = StartZ * TerraGenConfig.landformMapScale + k * TerraGenConfig.landformMapScale + half;
                    SimplexNoise.NoiseFairWarpVector(WarpX, WarpZ, (double)blockX / 400.0, (double)blockZ / 400.0, out double warpedX, out double warpedZ);
                    var (moveX, moveZ) = TerrainShape.Limit(warpedX * 4.0, warpedZ * 4.0, 40.0, 763.6753236814714);
                    int used = TerrainShape.Prepare(Noise, frequencyY, column, amplitudes, thresholds, bounds, order, (double)blockX + moveX, (double)blockZ + moveZ, out double boundMin, out double boundMax);

                    int below = Sea + (int)((float)value * OceanFactor);
                    double threshold = 0.0, lowered = 0.0;
                    for (int i = 0; i < mixture.Found; i++)
                    {
                        var curve = Curves[mixture.Landform[i]];
                        threshold += (double)(mixture.Weight[i] * curve[Sea]);
                        lowered += (double)(mixture.Weight[i] * curve[below]);
                    }
                    // The second question starts from what the first has found out about the noise, as in the mod.
                    bool isAir = IsAir(column[..used], threshold, boundMin, boundMax), isWet = IsAir(column[..used], lowered, boundMin, boundMax);
                    Wet[at] = isWet;
                    if (isAir && value >= Enough) Kinds[at] = Kind.Start;
                    else if (isWet && value >= Least && (Least > 0 || j == 0 || k == 0 || j == SizeX - 1 || k == SizeZ - 1)) Kinds[at] = Kind.Unsure;
                }
            }
        }
    }

    /// <summary>The noise is asked before the upper bound is looked at, since that also changes what the next question starts from.</summary>
    bool IsAir(Span<TerrainShape.Octave> column, double threshold, double boundMin, double boundMax) =>
        threshold > boundMin && (TerrainShape.NoiseSign(column, (double)Sea, 0.0 - NormalizedSimplexNoise.NoiseValueCurveInverse(threshold)) <= 0.0 || !(threshold < boundMax));
}

/// <summary>LerpedWeightedIndex2DMap.WeightsAt, but only with the landforms that are there, in the order of their numbers. One per thread.</summary>
internal sealed class LandformMixture(LerpedWeightedIndex2DMap map, int landforms)
{
    readonly LerpedWeightedIndex2DMap map = map;
    readonly WeightedIndex[][] groups = TerrainShape.groupsOf(map);
    /// <summary>All 0 between two places.</summary>
    readonly float[] sums = new float[landforms];
    readonly List<int> near = [];

    public int Found { get; private set; }
    public int[] Landform { get; } = new int[landforms];
    public float[] Weight { get; } = new float[landforms];

    public void At(float x, float z)
    {
        int left = (int)Math.Floor(x - 0.5f) + map.topleftPadding, up = (int)Math.Floor(z - 0.5f) + map.topleftPadding;
        float toRight = x - ((float)(left - map.topleftPadding) + 0.5f), toBot = z - ((float)(up - map.topleftPadding) + 0.5f);
        near.Clear();
        Add(groups[up * map.sizeX + left], 1f - toRight, 1f - toBot);
        Add(groups[up * map.sizeX + left + 1], toRight, 1f - toBot);
        Add(groups[(up + 1) * map.sizeX + left], 1f - toRight, toBot);
        Add(groups[(up + 1) * map.sizeX + left + 1], toRight, toBot);
        near.Sort();
        Found = 0;
        foreach (int landform in near)
        {
            float weight = sums[landform];
            sums[landform] = 0f;
            if (weight == 0f) continue;
            (Landform[Found], Weight[Found]) = (landform, weight);
            Found++;
        }
    }

    void Add(WeightedIndex[] group, float alongX, float alongZ)
    {
        foreach (var one in group)
        {
            if (!near.Contains(one.Index)) near.Add(one.Index);
            sums[one.Index] += alongX * one.Weight * alongZ;
        }
    }

    /// <summary>GetInterpolatedOctaves.</summary>
    public void Octaves(LandformVariant[] variants, Span<double> amplitudes, Span<double> thresholds)
    {
        for (int k = 0; k < amplitudes.Length; k++)
        {
            double amplitude = 0.0, threshold = 0.0;
            for (int i = 0; i < Found; i++)
            {
                var variant = variants[Landform[i]];
                amplitude += variant.TerrainOctaves[k] * (double)Weight[i];
                threshold += variant.TerrainOctaveThresholds[k] * (double)Weight[i];
            }
            (amplitudes[k], thresholds[k]) = (amplitude, threshold);
        }
    }
}

/// <summary>
/// How the coast map is filled from the sea. The mod looks through its lists for every place, and calls itself for each step. This goes the same way, up, right, down, left,
/// as the order decides which places become sea and which coast. Places are numbered z * sizeX + x.
/// </summary>
internal static class CoastFlood
{
    /// <summary>Whether there is sea in the next region in this direction.</summary>
    public delegate bool SeaBeyond(int x, int z, int stepX, int stepZ);

    /// <param name="result">The map. Where the filling starts, it is 1 already.</param>
    /// <param name="visited">Places that stay as they are.</param>
    /// <param name="start">Where the sea certainly is.</param>
    /// <param name="unsure">Places at which it is looked beyond the edge, if the filling hasn't come by them.</param>
    /// <param name="isSea">Null if it doesn't matter what is beyond the edge: then all of those count.</param>
    public static void Fill(int[] result, bool[] visited, bool[] wet, int sizeX, List<int> start, List<int> unsure, SeaBeyond? isSea)
    {
        bool[] waiting = new bool[result.Length], open = new bool[result.Length];
        // No place is on the way twice.
        var path = new int[result.Length + 1];
        var turn = new byte[result.Length + 1];
        foreach (int at in unsure) open[at] = true;
        From(start);

        var more = new List<int>();
        foreach (int at in unsure)
        {
            if (!open[at]) continue;
            int x = at % sizeX, z = at / sizeX;
            // The last edge is where the mod looks for it, which is the right place in a square map.
            if (isSea != null && !(x == 0 && isSea(x, z, -1, 0) || x == sizeX - 1 && isSea(x, z, 1, 0) || z == 0 && isSea(x, z, 0, -1) || z == sizeX - 1 && isSea(x, z, 0, 1))) continue;
            result[at] = 1;
            visited[at] = true;
            more.Add(at);
        }
        From(more);

        void From(List<int> places)
        {
            foreach (int at in places) waiting[at] = true;
            foreach (int at in places)
            {
                if (!waiting[at]) continue;
                waiting[at] = false;
                visited[at] = true;
                Flood(at);
            }
        }

        void Flood(int first)
        {
            int depth = 0;
            (path[0], turn[0]) = (first, 0);
            while (depth >= 0)
            {
                int at = path[depth], next;
                switch (turn[depth]++)
                {
                    case 0:
                        if (at < sizeX) continue;
                        next = at - sizeX;
                        break;
                    case 1:
                        if (at % sizeX + 1 >= sizeX) continue;
                        next = at + 1;
                        break;
                    case 2:
                        // As in the mod, which takes the map for a square.
                        if (at / sizeX + 1 >= sizeX) continue;
                        next = at + sizeX;
                        break;
                    case 3:
                        if (at % sizeX == 0) continue;
                        next = at - 1;
                        break;
                    default:
                        depth--;
                        continue;
                }
                if (visited[next]) continue;
                (waiting[next], open[next], visited[next]) = (false, false, true);
                if (wet[next]) result[next] = 2;
                if (result[next] == 0)
                {
                    result[next] = 2;
                    continue;
                }
                result[at] = 1;
                depth++;
                (path[depth], turn[depth]) = (next, 0);
            }
        }
    }
}

/// <summary>CoastMap.GenLayerAndAddToCache: the mod never drops any of the maps it keeps there. One that is needed again after that is made again, and is the same.</summary>
internal sealed class CoastCache(MethodInfo keep) : TerraPretyPart(keep)
{
    readonly ModFields layer = new(keep.DeclaringType!, "coastCache");
    /// <summary>For each CoastMap, the maps it keeps, oldest first.</summary>
    readonly ConditionalWeakTable<object, Queue<XZ>> orders = new();

    public void Limit(object map, XZ latest)
    {
        if (layer.Get<Dictionary<XZ, int[]>>(map, "coastCache") is { } cache) Limit(cache, orders.GetOrCreateValue(map), latest, TerraPretyMapsPatch.MostCoasts);
    }

    /// <param name="order">What is in the cache, oldest first, as far as it is known. The latest may be missing.</param>
    internal static void Limit(Dictionary<XZ, int[]> cache, Queue<XZ> order, XZ latest, int most)
    {
        if (order.Count == cache.Count - 1) order.Enqueue(latest);
        else if (order.Count != cache.Count)
        {
            // Some were added while the setting was off, and nobody knows in which order. Only the latest is known, and it has to stay.
            order.Clear();
            foreach (var key in cache.Keys) if (key.X != latest.X || key.Z != latest.Z) order.Enqueue(key);
            order.Enqueue(latest);
        }
        while (cache.Count > most && order.TryDequeue(out var oldest)) cache.Remove(oldest);
    }
}
