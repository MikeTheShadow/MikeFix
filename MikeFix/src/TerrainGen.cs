using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>
/// The first step of new land: where there is rock, air and water. For every block, the game goes through all landforms there are, though only a few
/// are near, and then writes the blocks one by one with a lock around each. Here, the landforms near a chunk are collected once, the rows
/// of a chunk are worked out side by side, and its blocks are written as a whole. All numbers are worked out in the same order as in the game, so that they are the same to the last bit.
/// Terra Prety rewrites this step. The version this was compared with is known, and its changes are made here as well.
/// </summary>
internal static class TerrainGenPatch
{
    internal enum Mode { Off, Game, TerraPrety }

    const string TerraPrety = "terraprety";

    static readonly AccessTools.FieldRef<GenTerra, ICoreServerAPI?> apiOf = AccessTools.FieldRefAccess<GenTerra, ICoreServerAPI?>("api");

    static readonly MethodBase generate = Named(typeof(GenTerra), "generate").Single();
    /// <summary>Its parts that run on several threads: the one that works out a column of blocks, and what comes before and after it on each thread.</summary>
    static readonly MethodBase[] generateParts = typeof(GenTerra).GetNestedTypes(BindingFlags.NonPublic).Append(typeof(GenTerra)).SelectMany(AccessTools.GetDeclaredMethods)
        .Where(m => m.Name.Contains("<generate>b__")).ToArray<MethodBase>();
    static readonly MethodBase generateColumn = generateParts.SingleOrDefault(m => m.GetParameters() is [var first, ..] && first.ParameterType == typeof(int))
        ?? throw new MissingMethodException(nameof(GenTerra), "<generate>b__1");

    /// <summary>What isn't called any more, with the smaller methods it leads to: a change in one of those doesn't show in the others.</summary>
    static readonly GameCode code = new("The shape of new land is worked out", () =>
    [
        generate,
        .. generateParts,
        .. Named(typeof(GenTerra), "GetTerrainDistortion", nameof(GenTerra.GetWaterBlockId), "GetOrLoadLerpedLandformMap", "GetInterpolatedOctaves", "StartSampleDisplacedYThreshold", "ContinueSampleDisplacedYThreshold",
            "ComputeOceanAndUpheavalDistY", "ComputeGeoUpheavalTaper", "NewDistortionNoise", "ApplyIsotropicDistortionThreshold"),
        .. NoiseAndWeights,
        .. Named(typeof(ChunkData), nameof(ChunkData.SetBlockBulk), nameof(ChunkData.SetFluid), "set_Item"),
        .. Named(typeof(ChunkDataLayer), nameof(ChunkDataLayer.Set), nameof(ChunkDataLayer.SetBulk), "NewDataBitsWithFirstValue", "MakeSpaceInPalette"),
    ], IsKnown);

    /// <summary>What the noise of a column and the mixture of landforms at a place are worked out with in the game.</summary>
    internal static MethodBase[] NoiseAndWeights =>
    [
        .. Named(typeof(LerpedWeightedIndex2DMap), nameof(LerpedWeightedIndex2DMap.WeightsAt), "HalfBiLerp"),
        AccessTools.Constructor(typeof(NewNormalizedSimplexFractalNoise.ColumnNoise), [typeof(NewNormalizedSimplexFractalNoise.ColumnNoiseSampler), typeof(double), typeof(double[]), typeof(double[]), typeof(double), typeof(double)])
            ?? throw new MissingMethodException(nameof(NewNormalizedSimplexFractalNoise.ColumnNoise), ".ctor"),
        .. Named(typeof(NewNormalizedSimplexFractalNoise.ColumnNoise), nameof(NewNormalizedSimplexFractalNoise.ColumnNoise.NoiseSign)),
        .. Named(typeof(NewNormalizedSimplexFractalNoise), "ApplyThresholding"),
        .. Named(typeof(NewNormalizedSimplexFractalNoise.ColumnNoiseSampler), nameof(NewNormalizedSimplexFractalNoise.ColumnNoiseSampler.ForColumn)),
        AccessTools.Constructor(typeof(NewNormalizedSimplexFractalNoise.ColumnNoiseSampler), [typeof(NewNormalizedSimplexFractalNoise)])
            ?? throw new MissingMethodException(nameof(NewNormalizedSimplexFractalNoise.ColumnNoiseSampler), ".ctor"),
        .. Named(typeof(NewSimplexNoiseLayer), nameof(NewSimplexNoiseLayer.Evaluate_ImprovedXZ), "Noise3_UnrotatedBase", "HashPrimes", "Grad"),
    ];

    static readonly ConditionalWeakTable<ICoreAPI, StrongBox<Mode>> modes = new();
    static readonly ConditionalWeakTable<GenTerra, TerrainShape> shapes = new();

    internal static IEnumerable<MethodBase> Named(Type type, params string[] names) => names.Select(n => (MethodBase)AccessTools.Method(type, n) ?? throw new MissingMethodException(type.Name, n));

    /// <summary>For a method of which there are several with the same name.</summary>
    internal static MethodBase Overload(Type type, string name, params Type[] parameters) => (MethodBase)AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.Name, name);

    public static void Apply(Harmony harmony) => harmony.Patch(generate, prefix: new HarmonyMethod(typeof(TerrainGenPatch), nameof(Before)));

    static bool IsKnown(MethodBase method, string owner) => owner == TerraPrety && (method == generate || method == generateColumn) && IsVerifiedTerraPrety();

    /// <summary>Both changes have to be there, or neither: they only fit each other.</summary>
    static bool IsVerifiedTerraPrety() =>
        IsRewrittenBy(generate, "5C921BBFF3DCEDA1", "initCoastmapForChunk", "193E8D8617B52A54") &&
        IsRewrittenBy(generateColumn, "6BB1097EF7F8915A", "getSalinityFor", "F032724CF0977DBC");

    /// <summary>Whether Terra Prety has done nothing to the method but rewrite it once, with code that we know.</summary>
    /// <param name="helper">What the rewritten method calls. That it does is not to be seen in the code that rewrites it.</param>
    static bool IsRewrittenBy(MethodBase method, string rewriter, string helper, string helperCode)
    {
        if (Harmony.GetPatchInfo(method) is not { } info || info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Any(p => p.owner == TerraPrety)) return false;
        return info.Transpilers.Where(p => p.owner == TerraPrety).Select(p => p.PatchMethod).ToArray() is [var by] && KnownCode.IsSame(by, rewriter)
            && AccessTools.Method(by.DeclaringType, helper) is { } called && KnownCode.IsSame(called, helperCode);
    }

    /// <summary>Settled when a world first needs it, together with the question whether other mods are in the way.</summary>
    internal static Mode ModeFor(ICoreAPI api) => modes.GetValue(api, a => new StrongBox<Mode>(!code.IsUnchanged(a) ? Mode.Off
        : Harmony.GetPatchInfo(generate)?.Owners.Contains(TerraPrety) == true ? Mode.TerraPrety : Mode.Game)).Value;

    /// <summary>Land beside that of an old version is made to fit it. That is rare, so it is left to the game.</summary>
    internal static bool Before(GenTerra __instance, IServerChunk[] chunks, int chunkX, int chunkZ, bool requiresChunkBorderSmoothing)
    {
        if (!MF.Config.SpeedUpTerrainGeneration || requiresChunkBorderSmoothing || __instance.GetType() != typeof(GenTerra) || apiOf(__instance) is not { } api) return true;
        var mode = ModeFor(api);
        return mode == Mode.Off || !Generate(__instance, api, chunks, chunkX, chunkZ, mode == Mode.TerraPrety);
    }

    /// <summary>False if there is something this can't do. No block has been changed then.</summary>
    internal static bool Generate(GenTerra game, ICoreServerAPI api, IServerChunk[] chunks, int chunkX, int chunkZ, bool terraPrety)
    {
        var shape = shapes.GetOrCreateValue(game);
        lock (shape) return shape.Generate(game, api, chunks, chunkX, chunkZ, terraPrety);
    }
}

/// <summary>GenTerra.generate, with room that is used again for each column of chunks.</summary>
internal sealed class TerrainShape
{
    const float Block = 1f / 32f;

    static readonly AccessTools.FieldRef<GenTerra, LandformsWorldProperty?> landformsOf = AccessTools.FieldRefAccess<GenTerra, LandformsWorldProperty?>("landforms");
    static readonly AccessTools.FieldRef<GenTerra, float[][]?> curvesOf = AccessTools.FieldRefAccess<GenTerra, float[][]?>("terrainYThresholds");
    static readonly AccessTools.FieldRef<GenTerra, int> octavesOf = AccessTools.FieldRefAccess<GenTerra, int>("terrainGenOctaves");
    static readonly AccessTools.FieldRef<GenTerra, NewNormalizedSimplexFractalNoise?> noiseOf = AccessTools.FieldRefAccess<GenTerra, NewNormalizedSimplexFractalNoise?>("terrainNoise");
    static readonly AccessTools.FieldRef<GenTerra, SimplexNoise?> warpXOf = AccessTools.FieldRefAccess<GenTerra, SimplexNoise?>("distort2dx");
    static readonly AccessTools.FieldRef<GenTerra, SimplexNoise?> warpZOf = AccessTools.FieldRefAccess<GenTerra, SimplexNoise?>("distort2dz");
    static readonly AccessTools.FieldRef<GenTerra, NormalizedSimplexNoise?> upheavalNoiseOf = AccessTools.FieldRefAccess<GenTerra, NormalizedSimplexNoise?>("geoUpheavalNoise");
    internal static readonly AccessTools.FieldRef<LerpedWeightedIndex2DMap, WeightedIndex[][]> groupsOf = AccessTools.FieldRefAccess<LerpedWeightedIndex2DMap, WeightedIndex[][]>("groups");
    static readonly AccessTools.FieldRef<WorldChunk, ChunkData?> dataOf = AccessTools.FieldRefAccess<WorldChunk, ChunkData?>("chunkdata");
    static readonly AccessTools.FieldRef<ChunkData, ChunkDataPool> poolOf = AccessTools.FieldRefAccess<ChunkData, ChunkDataPool>("pool");
    /// <summary>The game keeps these maps, and Terra Prety looks them up there.</summary>
    static readonly System.Func<GenTerra, IMapChunk, int, int, LerpedWeightedIndex2DMap> landformMap =
        AccessTools.MethodDelegate<System.Func<GenTerra, IMapChunk, int, int, LerpedWeightedIndex2DMap>>(AccessTools.Method(typeof(GenTerra), "GetOrLoadLerpedLandformMap"));

    /// <summary>The values of a map of the region at the four corners of a chunk.</summary>
    internal readonly record struct Corners(int UpLeft, int UpRight, int BotLeft, int BotRight)
    {
        public static Corners Of(IntDataMap2D map, int inX, int inZ, int regionChunks)
        {
            float size = (float)map.InnerSize / (float)regionChunks;
            int left = (int)((float)inX * size), right = (int)((float)inX * size + size), up = (int)((float)inZ * size), bot = (int)((float)inZ * size + size);
            return new(map.GetUnpaddedInt(left, up), map.GetUnpaddedInt(right, up), map.GetUnpaddedInt(left, bot), map.GetUnpaddedInt(right, bot));
        }

        public float At(float x, float z) => GameMath.BiLerp(UpLeft, UpRight, BotLeft, BotRight, x, z);
    }

    /// <summary>How much of a landform there is at the four corners of a cell of the landform map, and its curve: from which noise on there is air, by height.</summary>
    struct Share
    {
        public float[] Curve;
        public float UpLeft, UpRight, BotLeft, BotRight;
    }

    /// <summary>All landforms in one cell, in the order of their numbers, in which the game adds them up.</summary>
    struct Cell
    {
        public Share[]? Shares;
        public int Count;
        /// <summary>Below this height, the curves of all of them are 0.</summary>
        public int FirstNonZero;
    }

    /// <summary>One octave of the noise in one column, with what doesn't depend on the height already worked out.</summary>
    internal struct Octave
    {
        public long Seed;
        public double X, Y, Z, FrequencyY, Amplitude, Threshold, Smoothing, StopBound, PastValue, PastY;
    }

    readonly Action<int> workOutRow;

    // Of the world
    int height, top, sea, regionChunks, octaves, stride, taperFrom;
    double relativeFrequencyY;
    int waterId, saltId, iceId;
    LandformVariant[] landforms = [];
    float[][]? curves;
    int curvesHeight;
    bool curvesFit;
    int[] firstNonZero = [];
    NewNormalizedSimplexFractalNoise noise = null!;
    SimplexNoise warpX = null!, warpZ = null!;
    NormalizedSimplexNoise upheavalNoise = null!;

    // Of this column of chunks
    bool terraPrety;
    int worldX, worldZ, padding, firstCellX, firstCellZ, cellsWide, mostShares;
    float baseX, baseZ, step, oceanFactor;
    Corners climate, ocean, upheaval, coast;
    Cell[] cells = [];
    readonly List<int> found = [];
    float[] weights = [];
    double[] cornerAmplitudes = [], cornerThresholds = [];

    /// <summary>
    /// A bit for each block that is rock, 32 along x per number. All heights of a row follow each other, so that threads working on different rows
    /// don't slow each other down by writing close together.
    /// </summary>
    uint[] solid = [];
    readonly uint[] salt = new uint[32], ice = new uint[32];
    readonly int[] rowFirstAir = new int[32], rowLastSolid = new int[32];

    public TerrainShape() => workOutRow = WorkOutRow;

    public bool Generate(GenTerra game, ICoreServerAPI api, IServerChunk[] chunks, int chunkX, int chunkZ, bool terraPrety)
    {
        if (chunks == null || chunks.Length == 0 || chunkX < 0 || chunkZ < 0 || !LookAtWorld(game, api) || chunks.Length != height / 32) return false;
        int rockId = game.gcfg.defaultRockId, mantleId = game.gcfg.mantleBlockId;
        if (rockId <= 0 || mantleId <= 0 || rockId == mantleId || waterId <= 0 || saltId <= 0 || iceId <= 0) return false;
        var data = new ChunkData[chunks.Length];
        for (int cy = 0; cy < chunks.Length; cy++)
        {
            if (chunks[cy] is not WorldChunk chunk) return false;
            chunk.Unpack();
            if (dataOf(chunk) is not { blocksLayer: null, fluidsLayer: null } empty) return false;
            data[cy] = empty;
        }

        this.terraPrety = terraPrety;
        (worldX, worldZ) = (chunkX * 32, chunkZ * 32);
        var map = chunks[0].MapChunk;
        LookAtRegion(game, map, chunkX, chunkZ);
        Threads.For(32, workOutRow);

        int firstAir = height - 1, lastSolid = 0;
        for (int z = 0; z < 32; z++)
        {
            firstAir = Math.Min(firstAir, rowFirstAir[z]);
            lastSolid = Math.Max(lastSolid, rowLastSolid[z]);
        }
        // From here on, there is neither rock nor water.
        int end = Math.Max(Math.Max(firstAir - 1, lastSolid), sea) + 1;
        for (int cy = 0; cy <= (end - 1) / 32; cy++) data[cy].blocksLayer = Rock(poolOf(data[cy]), cy, firstAir, rockId, mantleId);
        if (firstAir < sea)
        {
            for (int cy = firstAir / 32; cy <= (sea - 1) / 32; cy++)
                data[cy].fluidsLayer = Water(poolOf(data[cy]), Math.Max(firstAir, cy * 32), Math.Min(sea, (cy + 1) * 32));
        }
        map.YMax = Heights(map.RainHeightMap, map.WorldGenTerrainHeightMap, firstAir, end);
        return true;
    }

    /// <summary>What stays the same until the game sets up generation again. False if it isn't as expected.</summary>
    bool LookAtWorld(GenTerra game, ICoreServerAPI api)
    {
        (height, regionChunks, sea) = (api.WorldManager.MapSizeY, api.WorldManager.RegionSize / 32, TerraGenConfig.seaLevel);
        top = height - 2;
        if (height < 64 || height % 32 != 0 || regionChunks <= 0 || sea < 1 || sea > top || game.gcfg is not { } config) return false;
        (waterId, saltId, iceId) = (config.waterBlockId, config.saltWaterBlockId, config.lakeIceBlockId);
        if (landformsOf(game)?.LandFormsByIndex is not { } landforms || curvesOf(game) is not { } curves || noiseOf(game) is not { } noise
            || warpXOf(game) is not { } warpX || warpZOf(game) is not { } warpZ || upheavalNoiseOf(game) is not { } upheavalNoise) return false;
        (this.landforms, this.noise, this.warpX, this.warpZ, this.upheavalNoise) = (landforms, noise, warpX, warpZ, upheavalNoise);
        if (this.curves != curves || curvesHeight != height)
        {
            (this.curves, curvesHeight) = (curves, height);
            curvesFit = curves.Length > 0 && Array.TrueForAll(curves, c => c?.Length >= height);
            // Also counts one that is not a number, so that it isn't skipped.
            if (curvesFit) firstNonZero = [.. curves.Select(c => Array.FindIndex(c, v => v != 0f) is >= 0 and var y ? y : c.Length)];
        }
        octaves = noise.frequencies.Length;
        if (!curvesFit || curves.Length != landforms.Length || octavesOf(game) != octaves) return false;

        taperFrom = (int)((float)height * 0.9f);
        relativeFrequencyY = 0.5 / TerraGenConfig.terrainNoiseVerticalScale;
        stride = (height + 15) & ~15; // whole cache lines
        if (solid.Length != 32 * stride) solid = new uint[32 * stride];
        if (weights.Length != landforms.Length) weights = new float[landforms.Length];
        if (cornerAmplitudes.Length != 4 * octaves) (cornerAmplitudes, cornerThresholds) = (new double[4 * octaves], new double[4 * octaves]);
        return true;
    }

    void LookAtRegion(GenTerra game, IMapChunk map, int chunkX, int chunkZ)
    {
        var region = map.MapRegion;
        int inX = chunkX % regionChunks, inZ = chunkZ % regionChunks;
        climate = Corners.Of(region.ClimateMap, inX, inZ, regionChunks);
        ocean = region.OceanMap is { } oceans && oceans.Data.Length != 0 ? Corners.Of(oceans, inX, inZ, regionChunks) : default;
        upheaval = region.UpheavelMap is { } upheavals ? Corners.Of(upheavals, inX, inZ, regionChunks) : default;
        if (terraPrety) coast = region.ModMaps is { } maps && maps.TryGetValue("TerraPretyCoastMap", out var coasts) && coasts != null ? Corners.Of(coasts, inX, inZ, regionChunks) : new(-1, -1, -1, -1);
        // Terra Prety makes the world 64 blocks lower. Whole numbers are divided here, and below for the landforms, as in the game.
        oceanFactor = (float)((terraPrety ? height - 64 : height) / 256) * 0.33333f;

        float wide = region.LandformMap.InnerSize / regionChunks;
        (baseX, baseZ, step) = ((float)inX * wide, (float)inZ * wide, wide * Block);
        var landformsNear = landformMap(game, map, chunkX / regionChunks, chunkZ / regionChunks);
        MixOctaves(0, landformsNear.WeightsAt(baseX, baseZ, weights));
        MixOctaves(1, landformsNear.WeightsAt(baseX + wide, baseZ, weights));
        MixOctaves(2, landformsNear.WeightsAt(baseX, baseZ + wide, weights));
        MixOctaves(3, landformsNear.WeightsAt(baseX + wide, baseZ + wide, weights));
        CollectCells(landformsNear);
    }

    /// <summary>GetInterpolatedOctaves.</summary>
    void MixOctaves(int corner, float[] weights)
    {
        found.Clear();
        for (int i = 0; i < weights.Length; i++) if (weights[i] != 0f) found.Add(i);
        for (int k = 0; k < octaves; k++)
        {
            double amplitude = 0.0, threshold = 0.0;
            foreach (int i in found)
            {
                amplitude += landforms[i].TerrainOctaves[k] * (double)weights[i];
                threshold += landforms[i].TerrainOctaveThresholds[k] * (double)weights[i];
            }
            (cornerAmplitudes[corner * octaves + k], cornerThresholds[corner * octaves + k]) = (amplitude, threshold);
        }
    }

    /// <summary>In which cell of the landform map a place is. It lies between the middle of this one and the next.</summary>
    static int CellAt(float at) => (int)Math.Floor(at - 0.5f);

    /// <summary>A chunk only reaches into a few cells of the landform map, usually nine.</summary>
    void CollectCells(LerpedWeightedIndex2DMap map)
    {
        var groups = groupsOf(map);
        padding = map.topleftPadding;
        (firstCellX, firstCellZ) = (CellAt(baseX) + padding, CellAt(baseZ) + padding);
        cellsWide = CellAt(baseX + (float)31 * step) + padding - firstCellX + 1;
        int cellsDeep = CellAt(baseZ + (float)31 * step) + padding - firstCellZ + 1;
        if (cells.Length < cellsWide * cellsDeep) Array.Resize(ref cells, cellsWide * cellsDeep);
        mostShares = 0;
        for (int z = 0; z < cellsDeep; z++)
        {
            for (int x = 0; x < cellsWide; x++)
            {
                int at = (firstCellZ + z) * map.sizeX + firstCellX + x;
                WeightedIndex[] upLeft = groups[at], upRight = groups[at + 1], botLeft = groups[at + map.sizeX], botRight = groups[at + map.sizeX + 1];
                found.Clear();
                Find(upLeft);
                Find(upRight);
                Find(botLeft);
                Find(botRight);
                found.Sort();

                ref var cell = ref cells[z * cellsWide + x];
                if (cell.Shares == null || cell.Shares.Length < found.Count) cell.Shares = new Share[Math.Max(found.Count, 16)];
                (cell.Count, cell.FirstNonZero) = (found.Count, int.MaxValue);
                for (int i = 0; i < found.Count; i++)
                {
                    int landform = found[i];
                    cell.Shares[i] = new Share
                    {
                        Curve = curves![landform], UpLeft = Weight(upLeft, landform), UpRight = Weight(upRight, landform), BotLeft = Weight(botLeft, landform), BotRight = Weight(botRight, landform),
                    };
                    cell.FirstNonZero = Math.Min(cell.FirstNonZero, firstNonZero[landform]);
                }
                mostShares = Math.Max(mostShares, found.Count);
            }
        }

        void Find(WeightedIndex[] group)
        {
            foreach (var one in group) if (!found.Contains(one.Index)) found.Add(one.Index);
        }

        // The game lists each landform once per group.
        static float Weight(WeightedIndex[] group, int landform)
        {
            foreach (var one in group) if (one.Index == landform) return one.Weight;
            return 0f;
        }
    }

    /// <summary>ApplyIsotropicDistortionThreshold.</summary>
    internal static (double X, double Z) Limit(double x, double z, double threshold, double maximum)
    {
        double length = x * x + z * z, least = threshold * threshold;
        if (length <= least) return (0.0, 0.0);
        double most = maximum * maximum;
        double part = (length - least) / length * (most / (most - least));
        double factor = part * part * ((maximum - threshold) / maximum);
        return (x * factor, z * factor);
    }

    /// <summary>The 32 columns of blocks with the same z. Everything written here belongs to this row alone.</summary>
    void WorkOutRow(int z)
    {
        Span<double> amplitudes = stackalloc double[octaves], thresholds = stackalloc double[octaves], bounds = stackalloc double[octaves];
        Span<int> order = stackalloc int[octaves];
        Span<Octave> column = stackalloc Octave[octaves];
        Span<int> active = mostShares <= 64 ? stackalloc int[64] : new int[mostShares];
        Span<float> share = mostShares <= 64 ? stackalloc float[64] : new float[mostShares];
        var rows = solid.AsSpan(z * stride, height);
        rows.Clear();
        uint saltHere = 0;
        int firstAir = height - 1, lastSolid = 0;

        int blockZ = worldZ + z;
        float inZ = (float)z * Block, atZ = baseZ + (float)z * step;
        int cellZ = CellAt(atZ) + padding;
        float toBot = atZ - ((float)(cellZ - padding) + 0.5f), toUp = 1f - toBot;

        for (int x = 0; x < 32; x++)
        {
            uint bit = 1u << x;
            int blockX = worldX + x;
            float inX = (float)x * Block, atX = baseX + (float)x * step;

            // WeightsAt, without the landforms that aren't near
            int cellX = CellAt(atX) + padding;
            float toRight = atX - ((float)(cellX - padding) + 0.5f), toLeft = 1f - toRight;
            ref readonly var cell = ref cells[(cellZ - firstCellZ) * cellsWide + cellX - firstCellX];
            var shares = cell.Shares.AsSpan(0, cell.Count);
            int count = 0;
            for (int i = 0; i < shares.Length; i++)
            {
                ref readonly var one = ref shares[i];
                float weight = toLeft * one.UpLeft * toUp;
                weight += toRight * one.UpRight * toUp;
                weight += toLeft * one.BotLeft * toBot;
                weight += toRight * one.BotRight * toBot;
                if (weight == 0f) continue;
                (active[count], share[count]) = (i, weight);
                count++;
            }

            for (int k = 0; k < octaves; k++)
            {
                amplitudes[k] = GameMath.BiLerp(cornerAmplitudes[k], cornerAmplitudes[octaves + k], cornerAmplitudes[2 * octaves + k], cornerAmplitudes[3 * octaves + k], inX, inZ);
                thresholds[k] = GameMath.BiLerp(cornerThresholds[k], cornerThresholds[octaves + k], cornerThresholds[2 * octaves + k], cornerThresholds[3 * octaves + k], inX, inZ);
            }

            SimplexNoise.NoiseFairWarpVector(warpX, warpZ, (double)blockX / 400.0, (double)blockZ / 400.0, out double warpedX, out double warpedZ);
            var (moveX, moveZ) = Limit(warpedX * 4.0, warpedZ * 4.0, 40.0, 763.6753236814714);
            float strength = upheaval.At(inX, inZ), oceanDepth = ocean.At(inX, inZ) * oceanFactor, lower = oceanDepth;
            bool isSalt;
            if (terraPrety)
            {
                lower += strength;
                isSalt = (float)Math.Round(coast.At(inX, inZ)) >= 1f;
            }
            else
            {
                if (strength != 0f) lower += Upheaval(strength, blockX, blockZ, warpedX, warpedZ);
                isSalt = oceanDepth > 1f;
            }
            if (isSalt) saltHere |= bit;

            int used = Prepare(noise, relativeFrequencyY, column, amplitudes, thresholds, bounds, order, (double)blockX + moveX, (double)blockZ + moveZ, out double boundMin, out double boundMax);
            int shift = (int)Math.Floor(lower);
            float slide = lower - (float)shift;

            // Deep down, all curves are 0, and the game always finds rock.
            int y = 1;
            if (0.0 <= boundMin)
            {
                int deep = (int)Math.Min(Math.Min(top, taperFrom), (long)cell.FirstNonZero - shift);
                while (deep >= 1 && HeightOnCurve(deep, lower) + 1 >= cell.FirstNonZero) deep--;
                for (; y <= deep; y++) rows[y] |= bit;
                lastSolid = Math.Max(lastSolid, deep);
            }

            for (; y <= top; y++)
            {
                int on = HeightOnCurve(y, lower);
                double threshold = 0.0;
                for (int i = 0; i < count; i++)
                {
                    var curve = shares[active[i]].Curve;
                    threshold += (double)(share[i] * GameMath.Lerp(curve[on], curve[on + 1], slide));
                }
                if (y > taperFrom && (double)lower < -2.0)
                {
                    // ComputeGeoUpheavalTaper
                    double much = GameMath.Clamp(0.0 - (double)lower, (double)y - (double)height, (double)y);
                    threshold += ((double)y - (double)taperFrom) * much / (40.0 * 255.0);
                }
                bool isSolid = threshold <= boundMin;
                if (!isSolid)
                {
                    if (!(threshold < boundMax))
                    {
                        // The game takes everything above for air, too.
                        firstAir = Math.Min(firstAir, y);
                        break;
                    }
                    isSolid = NoiseSign(column[..used], y, 0.0 - NormalizedSimplexNoise.NoiseValueCurveInverse(threshold)) > 0.0;
                }
                if (isSolid)
                {
                    rows[y] |= bit;
                    lastSolid = Math.Max(lastSolid, y);
                }
                else firstAir = Math.Min(firstAir, y);
            }
        }
        (rowFirstAir[z], rowLastSolid[z], salt[z]) = (firstAir, lastSolid, saltHere);
        ice[z] = saltId == waterId ? 0 : FreezingAt(z, ~saltHere & ~rows[sea - 1]);
    }

    /// <summary>StartSampleDisplacedYThreshold.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int HeightOnCurve(int y, float lower) => GameMath.Clamp((int)Math.Floor((float)y + lower), 0, top);

    /// <summary>ComputeOceanAndUpheavalDistY.</summary>
    float Upheaval(float strength, int blockX, int blockZ, double warpedX, double warpedZ)
    {
        var (moveX, moveZ) = Limit(warpedX * 10.0, warpedZ * 10.0, 10.0, 1909.1883092036783);
        float much = (float)upheavalNoise.Noise(((double)blockX + moveX) / 400.0, ((double)blockZ + moveZ) / 400.0) * 0.9f;
        return strength * Math.Min(0f, 0.5f - much);
    }

    /// <summary>In which of these columns the water is frozen on top.</summary>
    uint FreezingAt(int z, uint columns)
    {
        uint freezing = 0;
        for (; columns != 0; columns &= columns - 1)
        {
            int x = BitOperations.TrailingZeroCount(columns);
            int temperature = (GameMath.BiLerpRgbColor((float)x * Block, (float)z * Block, climate.UpLeft, climate.UpRight, climate.BotLeft, climate.BotRight) >> 16) & 0xFF;
            float vary = (float)warpX.Noise(worldX + x, worldZ + z) / 20f;
            if (Climate.GetScaledAdjustedTemperatureFloat(temperature, 0) + vary < (float)TerraGenConfig.WaterFreezingTempOnGen) freezing |= 1u << x;
        }
        return freezing;
    }

    // The noise

    /// <summary>The constructor of NewNormalizedSimplexFractalNoise.ColumnNoise. Returns how many octaves matter; those that can change the most come first.</summary>
    internal static int Prepare(NewNormalizedSimplexFractalNoise noise, double relativeFrequencyY, Span<Octave> column, ReadOnlySpan<double> amplitudes, ReadOnlySpan<double> thresholds,
        Span<double> bounds, Span<int> order, double x, double z, out double boundMin, out double boundMax)
    {
        int used = 0;
        double sum = 0.0;
        for (int k = amplitudes.Length - 1; k >= 0; k--)
        {
            bounds[k] = Math.Max(0.0, Math.Abs(amplitudes[k]) - thresholds[k]) * 1.1845758506756423;
            sum += bounds[k];
            if (bounds[k] == 0.0) continue;
            order[used] = k;
            for (int i = used - 1; i >= 0; i--)
            {
                if (bounds[order[i + 1]] > bounds[order[i]]) (order[i], order[i + 1]) = (order[i + 1], order[i]);
            }
            used++;
        }
        boundMin = NewNormalizedSimplexFractalNoise.NoiseValueCurve(0.0 - sum);
        boundMax = NewNormalizedSimplexFractalNoise.NoiseValueCurve(sum);
        double stop = 0.0;
        for (int i = used - 1; i >= 0; i--)
        {
            int k = order[i];
            stop += bounds[k];
            double frequency = noise.frequencies[k], atX = x * frequency, atZ = z * frequency;
            // The first half of NewSimplexNoiseLayer.Evaluate_ImprovedXZ
            double both = atX + atZ, turned = both * -0.211324865405187;
            column[i] = new Octave
            {
                Seed = noise.octaveSeeds[k], X = atX + turned, Y = both * -0.577350269189626, Z = atZ + turned, FrequencyY = frequency * relativeFrequencyY,
                Amplitude = amplitudes[k] * 1.1845758506756423, Threshold = thresholds[k] * 1.2000000000000002, Smoothing = amplitudes[k] * frequency * 3.5, StopBound = stop, PastY = double.NaN,
            };
        }
        return used;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double ApplyThresholding(double value, double threshold, double smoothing) =>
        GameMath.SmoothMax(0.0, value - threshold, smoothing) + GameMath.SmoothMin(0.0, value + threshold, smoothing);

    /// <summary>NewNormalizedSimplexFractalNoise.ColumnNoise.NoiseSign: above 0 where there is rock. First tries to tell from the noise a little further down.</summary>
    internal static double NoiseSign(Span<Octave> column, double y, double start)
    {
        double low = start, high = start;
        foreach (ref var octave in column)
        {
            // Not turned around, as these may not be numbers.
            if (!(high <= 0.0) && !(low >= 0.0)) break;
            if (low >= octave.StopBound) return low;
            if (high <= 0.0 - octave.StopBound) return high;
            double far = Math.Abs(octave.PastY - y * octave.FrequencyY);
            low += ApplyThresholding(Math.Max(-1.0, octave.PastValue - far * 5.0) * octave.Amplitude, octave.Threshold, octave.Smoothing);
            high += ApplyThresholding(Math.Min(1.0, octave.PastValue + far * 5.0) * octave.Amplitude, octave.Threshold, octave.Smoothing);
        }
        double value = start;
        ref float gradients = ref MemoryMarshal.GetArrayDataReference(Gradients);
        foreach (ref var octave in column)
        {
            if (value >= octave.StopBound || value <= 0.0 - octave.StopBound) break;
            double at = y * octave.FrequencyY, up = at * 0.577350269189626;
            octave.PastValue = Noise3(octave.Seed, octave.X + up, octave.Y + up, octave.Z + up, ref gradients);
            octave.PastY = at;
            value += ApplyThresholding(octave.PastValue * octave.Amplitude, octave.Threshold, octave.Smoothing);
        }
        return value;
    }

    /// <summary>1024 numbers, as Grad expects.</summary>
    static readonly float[] Gradients = AccessTools.Field(typeof(NewSimplexNoiseLayer), "Gradients3D")?.GetValue(null) is float[] { Length: 1024 } known ? known
        : throw new MissingFieldException(nameof(NewSimplexNoiseLayer), "Gradients3D");

    const long PrimeX = 5910200641878280303L, PrimeY = 6452764530575939509L, PrimeZ = 6614699811220273867L;
    const long TwiceX = -6626342789952991010L, TwiceY = -5541215012557672598L, TwiceZ = -5217344451269003882L;

    /// <summary>NewSimplexNoiseLayer.Grad. The place is always below 1023, so it needn't be checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Grad(ref float gradients, long hash, float x, float y, float z)
    {
        hash *= 6026932503003350773L;
        hash ^= hash >> 58;
        ref float at = ref Unsafe.Add(ref gradients, (int)hash & 0x3FC);
        return at * x + Unsafe.Add(ref at, 1) * y + Unsafe.Add(ref at, 2) * z;
    }

    /// <summary>
    /// NewSimplexNoiseLayer.Noise3_UnrotatedBase, step by step the same: adding up in another order would change the last bits, and with them single blocks.
    /// </summary>
    static float Noise3(long seed, double xr, double yr, double zr, ref float gradients)
    {
        int cellX = (int)Math.Floor(xr), cellY = (int)Math.Floor(yr), cellZ = (int)Math.Floor(zr);
        float inX = (float)(xr - (double)cellX), inY = (float)(yr - (double)cellY), inZ = (float)(zr - (double)cellZ);
        long px = cellX * PrimeX, py = cellY * PrimeY, pz = cellZ * PrimeZ;
        long seed2 = seed ^ -5968755714895566377L;
        // Each is 0 or -1.
        int mx = (int)(-0.5f - inX), my = (int)(-0.5f - inY), mz = (int)(-0.5f - inZ);
        float x0 = inX + (float)mx, y0 = inY + (float)my, z0 = inZ + (float)mz;
        float a0 = 0.75f - x0 * x0 - y0 * y0 - z0 * z0;
        float value = a0 * a0 * (a0 * a0) * Grad(ref gradients, seed ^ (px + (mx & PrimeX)) ^ (py + (my & PrimeY)) ^ (pz + (mz & PrimeZ)), x0, y0, z0);
        float x1 = inX - 0.5f, y1 = inY - 0.5f, z1 = inZ - 0.5f;
        float a1 = 0.75f - x1 * x1 - y1 * y1 - z1 * z1;
        value += a1 * a1 * (a1 * a1) * Grad(ref gradients, seed2 ^ (px + PrimeX) ^ (py + PrimeY) ^ (pz + PrimeZ), x1, y1, z1);

        float flipX0 = (float)((mx | 1) << 1) * x1, flipY0 = (float)((my | 1) << 1) * y1, flipZ0 = (float)((mz | 1) << 1) * z1;
        float flipX1 = (float)(-2 - (mx << 2)) * x1 - 1f, flipY1 = (float)(-2 - (my << 2)) * y1 - 1f, flipZ1 = (float)(-2 - (mz << 2)) * z1 - 1f;

        bool skipX = false;
        float a2 = flipX0 + a0;
        if (a2 > 0f)
        {
            value += a2 * a2 * (a2 * a2) * Grad(ref gradients, seed ^ (px + (~mx & PrimeX)) ^ (py + (my & PrimeY)) ^ (pz + (mz & PrimeZ)), x0 - (float)(mx | 1), y0, z0);
        }
        else
        {
            float a3 = flipY0 + flipZ0 + a0;
            if (a3 > 0f) value += a3 * a3 * (a3 * a3) * Grad(ref gradients, seed ^ (px + (mx & PrimeX)) ^ (py + (~my & PrimeY)) ^ (pz + (~mz & PrimeZ)), x0, y0 - (float)(my | 1), z0 - (float)(mz | 1));
            float a4 = flipX1 + a1;
            if (a4 > 0f)
            {
                value += a4 * a4 * (a4 * a4) * Grad(ref gradients, seed2 ^ (px + (mx & TwiceX)) ^ (py + PrimeY) ^ (pz + PrimeZ), (float)(mx | 1) + x1, y1, z1);
                skipX = true;
            }
        }

        bool skipY = false;
        float a5 = flipY0 + a0;
        if (a5 > 0f)
        {
            value += a5 * a5 * (a5 * a5) * Grad(ref gradients, seed ^ (px + (mx & PrimeX)) ^ (py + (~my & PrimeY)) ^ (pz + (mz & PrimeZ)), x0, y0 - (float)(my | 1), z0);
        }
        else
        {
            float a6 = flipX0 + flipZ0 + a0;
            if (a6 > 0f) value += a6 * a6 * (a6 * a6) * Grad(ref gradients, seed ^ (px + (~mx & PrimeX)) ^ (py + (my & PrimeY)) ^ (pz + (~mz & PrimeZ)), x0 - (float)(mx | 1), y0, z0 - (float)(mz | 1));
            float a7 = flipY1 + a1;
            if (a7 > 0f)
            {
                value += a7 * a7 * (a7 * a7) * Grad(ref gradients, seed2 ^ (px + PrimeX) ^ (py + (my & TwiceY)) ^ (pz + PrimeZ), x1, (float)(my | 1) + y1, z1);
                skipY = true;
            }
        }

        bool skipZ = false;
        float a8 = flipZ0 + a0;
        if (a8 > 0f)
        {
            value += a8 * a8 * (a8 * a8) * Grad(ref gradients, seed ^ (px + (mx & PrimeX)) ^ (py + (my & PrimeY)) ^ (pz + (~mz & PrimeZ)), x0, y0, z0 - (float)(mz | 1));
        }
        else
        {
            float a9 = flipX0 + flipY0 + a0;
            if (a9 > 0f) value += a9 * a9 * (a9 * a9) * Grad(ref gradients, seed ^ (px + (~mx & PrimeX)) ^ (py + (~my & PrimeY)) ^ (pz + (mz & PrimeZ)), x0 - (float)(mx | 1), y0 - (float)(my | 1), z0);
            float a10 = flipZ1 + a1;
            if (a10 > 0f)
            {
                value += a10 * a10 * (a10 * a10) * Grad(ref gradients, seed2 ^ (px + PrimeX) ^ (py + PrimeY) ^ (pz + (mz & TwiceZ)), x1, y1, (float)(mz | 1) + z1);
                skipZ = true;
            }
        }

        if (!skipX)
        {
            float a11 = flipY1 + flipZ1 + a1;
            if (a11 > 0f) value += a11 * a11 * (a11 * a11) * Grad(ref gradients, seed2 ^ (px + PrimeX) ^ (py + (my & TwiceY)) ^ (pz + (mz & TwiceZ)), x1, (float)(my | 1) + y1, (float)(mz | 1) + z1);
        }
        if (!skipY)
        {
            float a12 = flipX1 + flipZ1 + a1;
            if (a12 > 0f) value += a12 * a12 * (a12 * a12) * Grad(ref gradients, seed2 ^ (px + (mx & TwiceX)) ^ (py + PrimeY) ^ (pz + (mz & TwiceZ)), (float)(mx | 1) + x1, y1, (float)(mz | 1) + z1);
        }
        if (!skipZ)
        {
            float a13 = flipX1 + flipY1 + a1;
            if (a13 > 0f) value += a13 * a13 * (a13 * a13) * Grad(ref gradients, seed2 ^ (px + (mx & TwiceX)) ^ (py + (my & TwiceY)) ^ (pz + PrimeZ), (float)(mx | 1) + x1, (float)(my | 1) + y1, z1);
        }
        return value;
    }

    // Writing the blocks. The palettes and the number of bits are those the game ends up with, so that the save file is the same, too.

    static BlockChunkDataLayer Layer(ChunkDataPool pool, int[] palette, int count, params ReadOnlySpan<int[]> planes)
    {
        var all = new int[15][];
        planes.CopyTo(all);
        var layer = new BlockChunkDataLayer(pool);
        PackedLayer.Fill(layer, all, planes.Length, palette, count);
        return layer;
    }

    /// <summary>The rock of one chunk, and the mantle in the lowest one. Null if there is only air.</summary>
    BlockChunkDataLayer? Rock(ChunkDataPool pool, int chunkY, int firstAir, int rockId, int mantleId)
    {
        int bottom = chunkY * 32;
        bool any = false;
        for (int z = 0; z < 32 && !any; z++) any = solid.AsSpan(z * stride + bottom, 32).ContainsAnyExcept(0u);
        if (!any && chunkY > 0) return null;

        int[]? rock = any ? PackedLayer.NewPlane(pool) : null;
        if (rock != null && chunkY > 0 && bottom + 32 <= firstAir) Array.Fill(rock, -1);
        else if (rock != null)
        {
            // Nothing is marked at height 0, where the mantle is.
            for (int y = 0; y < 32; y++)
            {
                for (int z = 0; z < 32; z++) rock[y * 32 + z] = (int)solid[z * stride + bottom + y];
            }
        }
        if (chunkY > 0) return Layer(pool, [0, rockId], 2, rock!);

        var mantle = PackedLayer.NewPlane(pool);
        mantle.AsSpan(0, 32).Fill(-1);
        mantle.AsSpan(32).Clear();
        return rock == null ? Layer(pool, [0, mantleId], 2, mantle) : Layer(pool, [0, mantleId, rockId, 0], 3, mantle, rock);
    }

    /// <summary>The water and ice of one chunk between two heights, or null if all of it is rock.</summary>
    BlockChunkDataLayer? Water(ChunkDataPool pool, int from, int to)
    {
        // The game numbers them as it comes across them: along z, then x, then upwards.
        Span<int> seen = stackalloc int[4];
        seen[0] = 0;
        int count = 1, waterNumber = 0, saltNumber = 0, iceNumber = 0;
        int surface = sea - 1;
        for (int z = 0; z < 32; z++)
        {
            uint below = 0, onTop = 0;
            for (int y = from; y < to; y++)
            {
                uint air = ~solid[z * stride + y];
                if (y == surface) onTop = air;
                else below |= air;
            }
            for (uint left = below | onTop; left != 0; left &= left - 1)
            {
                uint bit = 1u << BitOperations.TrailingZeroCount(left);
                if ((salt[z] & bit) != 0)
                {
                    Note(ref saltNumber, saltId, seen, ref count);
                    continue;
                }
                if ((below & bit) != 0 || (ice[z] & bit) == 0) Note(ref waterNumber, waterId, seen, ref count);
                if ((onTop & ice[z] & bit) != 0) Note(ref iceNumber, iceId, seen, ref count);
            }
        }
        if (count == 1) return null;

        int bits = count > 2 ? 2 : 1;
        var planes = new int[bits][];
        for (int b = 0; b < bits; b++)
        {
            var plane = planes[b] = PackedLayer.NewPlane(pool);
            Array.Clear(plane);
            uint water = All(waterNumber, b), salty = All(saltNumber, b), frozen = All(iceNumber, b);
            for (int y = from; y < to; y++)
            {
                for (int z = 0; z < 32; z++)
                {
                    uint fresh = y == surface ? ice[z] & frozen | ~ice[z] & water : water;
                    plane[(y & 31) * 32 + z] = (int)(~solid[z * stride + y] & (salt[z] & salty | ~salt[z] & fresh));
                }
            }
        }
        var palette = new int[1 << bits];
        seen[..count].CopyTo(palette);
        return Layer(pool, palette, count, planes);

        static void Note(ref int number, int id, Span<int> seen, ref int count)
        {
            if (number != 0) return;
            number = seen[..count].IndexOf(id);
            if (number > 0) return;
            seen[count] = id;
            number = count++;
        }

        static uint All(int number, int bit) => (number >> bit & 1) != 0 ? uint.MaxValue : 0;
    }

    /// <summary>The highest rock of each column, and where rain ends, which is also on water. Returns the highest of those.</summary>
    ushort Heights(ushort[] rain, ushort[] rock, int firstAir, int end)
    {
        ushort highest = 0;
        for (int z = 0; z < 32; z++)
        {
            Span<ushort> rainRow = rain.AsSpan(z * 32, 32), rockRow = rock.AsSpan(z * 32, 32);
            rockRow.Fill((ushort)(firstAir - 1));
            var rows = solid.AsSpan(z * stride, height);
            uint left = uint.MaxValue;
            for (int y = end - 1; y >= firstAir && left != 0; y--)
            {
                for (uint hit = rows[y] & left; hit != 0; hit &= hit - 1) rockRow[BitOperations.TrailingZeroCount(hit)] = (ushort)y;
                left &= ~rows[y];
            }
            rockRow.CopyTo(rainRow);
            if (firstAir < sea)
            {
                for (uint wet = ~rows[sea - 1]; wet != 0; wet &= wet - 1)
                {
                    ref ushort to = ref rainRow[BitOperations.TrailingZeroCount(wet)];
                    to = Math.Max(to, (ushort)(sea - 1));
                }
            }
            foreach (ushort y in rainRow) highest = Math.Max(highest, y);
        }
        return highest;
    }
}
