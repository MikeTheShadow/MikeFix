using System;
using System.Runtime.CompilerServices;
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
/// The second step of new land: which kind of rock lies how deep. The game goes through each column of blocks one by one, and looks up and changes every single block. Here, it is first worked out for all
/// columns side by side from where to where each layer of rock goes, with the same steps as in the game. Then the blocks of each chunk are read, changed and written as a whole.
/// </summary>
internal static class RockStrataPatch
{
    static readonly AccessTools.FieldRef<GenRockStrataNew, ICoreServerAPI?> apiOf = AccessTools.FieldRefAccess<GenRockStrataNew, ICoreServerAPI?>("api");

    /// <summary>What isn't called any more, with the smaller methods it leads to.</summary>
    static readonly GameCode code = new("The layers of rock in new land are laid out", () =>
    [
        .. TerrainGenPatch.Named(typeof(GenRockStrataNew), "GenChunkColumn", nameof(GenRockStrataNew.preLoad), nameof(GenRockStrataNew.genBlockColumn), "GetOrLoadLerpedProvinceMap", "CreateLerpedProvinceMap"),
        .. TerrainGenPatch.Named(typeof(LerpedWeightedIndex2DMap), nameof(LerpedWeightedIndex2DMap.WeightsAt), "HalfBiLerp"),
        .. TerrainGenPatch.Named(typeof(IntDataMap2D), nameof(IntDataMap2D.GetIntLerpedCorrectly)),
        TerrainGenPatch.Overload(typeof(SimplexNoise), nameof(SimplexNoise.Noise), typeof(double), typeof(double)),
        TerrainGenPatch.Overload(typeof(SimplexNoiseOctave), nameof(SimplexNoiseOctave.Evaluate), typeof(double), typeof(double)),
        TerrainGenPatch.Overload(typeof(ChunkData), nameof(ChunkData.GetBlockIdUnsafe), typeof(int)),
        .. TerrainGenPatch.Named(typeof(ChunkData), nameof(ChunkData.SetBlockUnsafe)),
        .. TerrainGenPatch.Named(typeof(ChunkDataLayer), nameof(ChunkDataLayer.GetUnsafe), nameof(ChunkDataLayer.SetUnsafe), "NewDataBitsWithFirstValue", "MakeSpaceInPalette"),
    ]);

    static readonly ConditionalWeakTable<GenRockStrataNew, RockLayers> layers = new();

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GenRockStrataNew), "GenChunkColumn"), prefix: new HarmonyMethod(typeof(RockStrataPatch), nameof(Before)));

    internal static bool Before(GenRockStrataNew __instance, IChunkColumnGenerateRequest request)
    {
        if (!MF.Config.SpeedUpRockStrata || __instance.GetType() != typeof(GenRockStrataNew) || apiOf(__instance) is not { } api || !code.IsUnchanged(api)) return true;
        return !Generate(__instance, request.Chunks, request.ChunkX, request.ChunkZ);
    }

    /// <summary>False if there is something this can't do. No block has been changed then.</summary>
    internal static bool Generate(GenRockStrataNew game, IServerChunk[] chunks, int chunkX, int chunkZ)
    {
        var its = layers.GetOrCreateValue(game);
        lock (its) return its.Generate(game, chunks, chunkX, chunkZ);
    }
}

/// <summary>A layer of rock in one column of blocks. Both heights belong to it.</summary>
internal readonly record struct StratumRun(ushort Y0, ushort Y1, int BlockId);

/// <summary>GenRockStrataNew.GenChunkColumn, with room that is used again for each column of chunks.</summary>
internal sealed class RockLayers
{
    /// <summary>Columns of blocks in a column of chunks.</summary>
    const int Columns = 32 * 32;
    /// <summary>How many kinds of blocks a chunk may have here, and the bits that takes. With more, the game also cleans up its list of them, so those are left to its own code.</summary>
    const int MostKinds = 64, MostBits = 6;
    /// <summary>No layer is that thick. From 16 million on, taking 1 away from such a number changes nothing.</summary>
    const float TooThick = 1 << 20;

    static readonly AccessTools.FieldRef<GenRockStrataNew, RockStrataConfig?> strataOf = AccessTools.FieldRefAccess<GenRockStrataNew, RockStrataConfig?>("strata");
    static readonly AccessTools.FieldRef<GenRockStrataNew, SimplexNoise?> warpXOf = AccessTools.FieldRefAccess<GenRockStrataNew, SimplexNoise?>("distort2dx");
    static readonly AccessTools.FieldRef<GenRockStrataNew, SimplexNoise?> warpZOf = AccessTools.FieldRefAccess<GenRockStrataNew, SimplexNoise?>("distort2dz");
    static readonly AccessTools.FieldRef<GenRockStrataNew, int> regionChunksOf = AccessTools.FieldRefAccess<GenRockStrataNew, int>("regionChunkSize");
    static readonly AccessTools.FieldRef<GenRockStrataNew, IMapChunk?> mapChunkOf = AccessTools.FieldRefAccess<GenRockStrataNew, IMapChunk?>("mapChunk");
    static readonly AccessTools.FieldRef<GenRockStrataNew, ushort[]?> heightsOf = AccessTools.FieldRefAccess<GenRockStrataNew, ushort[]?>("heightMap");
    static readonly AccessTools.FieldRef<GenRockStrataNew, int> inRegionXOf = AccessTools.FieldRefAccess<GenRockStrataNew, int>("rdx");
    static readonly AccessTools.FieldRef<GenRockStrataNew, int> inRegionZOf = AccessTools.FieldRefAccess<GenRockStrataNew, int>("rdz");
    static readonly AccessTools.FieldRef<GenRockStrataNew, LerpedWeightedIndex2DMap?> provinceMapOf = AccessTools.FieldRefAccess<GenRockStrataNew, LerpedWeightedIndex2DMap?>("map");
    static readonly AccessTools.FieldRef<GenRockStrataNew, float> stepOf = AccessTools.FieldRefAccess<GenRockStrataNew, float>("lerpMapInv");
    static readonly AccessTools.FieldRef<GenRockStrataNew, float> provinceXOf = AccessTools.FieldRefAccess<GenRockStrataNew, float>("chunkInRegionX");
    static readonly AccessTools.FieldRef<GenRockStrataNew, float> provinceZOf = AccessTools.FieldRefAccess<GenRockStrataNew, float>("chunkInRegionZ");
    static readonly AccessTools.FieldRef<GenRockStrataNew, GeologicProvinces?> provincesOf = AccessTools.FieldRefAccess<GenRockStrataNew, GeologicProvinces?>("provinces");

    /// <summary>The number of each block of a chunk.</summary>
    [ThreadStatic] static byte[]? cells;

    readonly Action<int> findRuns, changeBlocks;

    // Of this column of chunks
    ChunkData?[] data = [];
    RockStratum[] strata = [];
    IntDataMap2D[] thicknesses = [];
    GeologicProvinceVariant[] provinces = [];
    WeightedIndex[][] provincesNear = [];
    ushort[] heights = [];
    SimplexNoise warpX = null!, warpZ = null!;
    float[] scales = [];
    int count, rockId, sea, inRegionX, inRegionZ, worldX, worldZ, provincesWide, provincePadding;
    float provinceX, provinceZ, step;
    volatile bool isUnusual;

    /// <summary>For each column of blocks, room for as many layers as there are. Those with the same x follow each other, as one thread works them out.</summary>
    StratumRun[] runs = [];
    readonly int[] runCounts = new int[Columns];

    public RockLayers()
    {
        findRuns = FindRuns;
        changeBlocks = ChangeBlocks;
    }

    public bool Generate(GenRockStrataNew game, IServerChunk[] chunks, int chunkX, int chunkZ)
    {
        if (chunks == null || chunks.Length == 0 || strataOf(game)?.Variants is not { } variants) return false;
        // If the game has to do it after all, it does this again, which changes nothing.
        game.preLoad(chunks, chunkX, chunkZ);
        int regionChunks = regionChunksOf(game);
        if (mapChunkOf(game)?.MapRegion?.RockStrata is not { } maps || heightsOf(game) is not { Length: >= Columns } heightMap || provinceMapOf(game) is not { } provinceMap
            || provincesOf(game)?.Variants is not { Length: > 0 } allProvinces || warpXOf(game) is not { } noiseX || warpZOf(game) is not { } noiseZ
            || noiseX.GetType() != typeof(SimplexNoise) || noiseZ.GetType() != typeof(SimplexNoise) || game.rockBlockId == 0 || regionChunks <= 0) return false;
        count = Math.Min(variants.Length, maps.Length);
        if (count == 0) return true;
        if (scales.Length < count) scales = new float[count];
        for (int s = 0; s < count; s++)
        {
            if (variants[s] == null || maps[s] == null) return false;
            scales[s] = (float)maps[s].InnerSize / (float)regionChunks;
        }

        int highest = 0;
        for (int i = 0; i < Columns; i++) highest = Math.Max(highest, heightMap[i]);
        int used = highest / 32 + 1;
        if (used > chunks.Length) return false;
        if (data.Length < used) data = new ChunkData?[chunks.Length];
        try
        {
            for (int cy = 0; cy < used; cy++)
            {
                if (chunks[cy]?.Data is not ChunkData its) return false;
                data[cy] = its;
            }
            (strata, thicknesses, provinces, heights, warpX, warpZ) = (variants, maps, allProvinces, heightMap, noiseX, noiseZ);
            (provincesNear, provincesWide, provincePadding) = (TerrainShape.groupsOf(provinceMap), provinceMap.sizeX, provinceMap.topleftPadding);
            (provinceX, provinceZ, step) = (provinceXOf(game), provinceZOf(game), stepOf(game));
            (inRegionX, inRegionZ, worldX, worldZ) = (inRegionXOf(game), inRegionZOf(game), chunkX * 32, chunkZ * 32);
            (rockId, sea, isUnusual) = (game.rockBlockId, TerraGenConfig.seaLevel, false);
            if (runs.Length < Columns * count) runs = new StratumRun[Columns * count];

            Threads.For(32, findRuns);
            if (isUnusual) return false;
            Threads.For(used, changeBlocks);
            return true;
        }
        finally
        {
            // Nothing of the world is kept in memory from here.
            Array.Clear(data);
            strata = [];
            thicknesses = [];
            provinces = [];
            provincesNear = [];
            heights = [];
            (warpX, warpZ) = (null!, null!);
        }
    }

    /// <summary>The first half of genBlockColumn, for the 32 columns of blocks with the same x.</summary>
    void FindRuns(int x)
    {
        Span<float> weights = provinces.Length <= 64 ? stackalloc float[64] : new float[provinces.Length];
        weights = weights[..provinces.Length];
        Span<float> thickest = stackalloc float[4];
        for (int z = 0; z < 32; z++)
        {
            int column = x * 32 + z, height = heights[z * 32 + x];
            runCounts[column] = 0;
            if (height == 0) continue;
            Mix(provinceX + (float)x * step, provinceZ + (float)z * step, weights, thickest);
            float moveX = (float)warpX.Noise(worldX + x, worldZ + z), moveZ = (float)warpZ.Noise(worldX + x, worldZ + z);
            float vary = GameMath.Clamp((moveX + moveZ) / 30f, 0.9f, 1.1f);
            int found = Stack(strata, thicknesses, scales, count, thickest, vary, inRegionX, inRegionZ, (float)x + moveX, (float)z + moveZ, height, rockId, sea, runs.AsSpan(column * count, count));
            if (found < 0)
            {
                isUnusual = true;
                return;
            }
            runCounts[column] = found;
        }
    }

    /// <summary>LerpedWeightedIndex2DMap.WeightsAt, and with it how thick each group of rocks may be here.</summary>
    void Mix(float x, float z, Span<float> weights, Span<float> thickest)
    {
        weights.Clear();
        thickest.Clear();
        int left = (int)Math.Floor(x - 0.5f) + provincePadding, up = (int)Math.Floor(z - 0.5f) + provincePadding;
        float toRight = x - ((float)(left - provincePadding) + 0.5f), toBot = z - ((float)(up - provincePadding) + 0.5f);
        Add(provincesNear[up * provincesWide + left], 1f - toRight, 1f - toBot, weights);
        Add(provincesNear[up * provincesWide + left + 1], toRight, 1f - toBot, weights);
        Add(provincesNear[(up + 1) * provincesWide + left], 1f - toRight, toBot, weights);
        Add(provincesNear[(up + 1) * provincesWide + left + 1], toRight, toBot, weights);
        for (int i = 0; i < weights.Length; i++)
        {
            float weight = weights[i];
            if (weight == 0f) continue;
            var groups = provinces[i].RockStrataIndexed;
            for (int g = 0; g < 4; g++) thickest[g] += groups[g].ScaledMaxThickness * weight;
        }

        static void Add(WeightedIndex[] group, float alongX, float alongZ, Span<float> weights)
        {
            foreach (var one in group) weights[one.Index] += alongX * one.Weight * alongZ;
        }
    }

    /// <summary>
    /// The second half of genBlockColumn: lays the layers on top of each other, from below and from above, until they meet. Returns how many there are, or -1 if one has a thickness that the
    /// game would count down from without end.
    /// </summary>
    /// <param name="thickest">How thick each group of rocks may be here.</param>
    /// <param name="atX">The place within the chunk, moved about by noise.</param>
    internal static int Stack(RockStratum[] strata, IntDataMap2D[] thicknesses, float[] scales, int count, ReadOnlySpan<float> thickest, float vary, int inRegionX, int inRegionZ, float atX, float atZ,
        int height, int rockId, int sea, Span<StratumRun> runs)
    {
        Span<int> current = stackalloc int[4];
        current.Clear();
        int found = 0, low = 1, high = height;
        for (int s = 0; s < count && low <= high; s++)
        {
            var stratum = strata[s];
            int group = (int)stratum.RockGroup;
            if (group is < 0 or > 3) return -1;
            float scale = scales[s];
            float most = thickest[group] * vary - (float)current[group];
            float x = Math.Max((float)inRegionX * scale + scale * atX / 32f, -1.499f), z = Math.Max((float)inRegionZ * scale + scale * atZ / 32f, -1.499f);
            float left = Math.Min(most, thicknesses[s].GetIntLerpedCorrectly(x, z));
            if (stratum.RockGroup == EnumRockGroup.Sedimentary) left -= (float)Math.Max(0, high - sea) * 0.5f;
            if (left < 2f) continue;
            if (!(left < TooThick)) return -1; // also if it is not a number

            bool fromBelow = stratum.GenDir == EnumStratumGenDir.BottomUp;
            int blocks;
            if (stratum.BlockId == rockId)
            {
                // Nothing to change here. The game skips the whole thickness at once, and then goes through it a second time, block by block, as it doesn't note that it has already done so.
                blocks = (int)left;
                current[group] += blocks;
                if (fromBelow) low += blocks;
                else high -= blocks;
                blocks = 0;
            }
            else blocks = 1;
            while (--left > 0f) blocks++;
            blocks = Math.Min(blocks, high - low + 1);
            if (blocks <= 0) continue;

            current[group] += blocks;
            int from = fromBelow ? low : high - blocks + 1;
            if (stratum.BlockId != rockId) runs[found++] = new((ushort)from, (ushort)(from + blocks - 1), stratum.BlockId);
            if (fromBelow) low += blocks;
            else high -= blocks;
        }
        return found;
    }

    void ChangeBlocks(int chunkY)
    {
        var its = data[chunkY]!;
        if (its.blocksLayer is not { palette: { } palette } layer) return; // all air
        int kinds = Math.Min(layer.paletteCount, palette.Length), rock = palette.AsSpan(0, kinds).IndexOf(rockId);
        if (rock < 0) return;
        bool isSimple = PackedLayer.Bits(layer) is > 0 and <= MostBits && kinds <= MostKinds && !palette.AsSpan(rock + 1, kinds - rock - 1).Contains(rockId);
        if (!isSimple || !ChangeAtOnce(its, layer, palette.AsSpan(0, kinds), rock, chunkY)) ChangeOneByOne(its, chunkY);
    }

    /// <summary>Where a layer of rock is within a chunk. False if it is above or below.</summary>
    static bool IsIn(in StratumRun run, int chunkY, out int from, out int to)
    {
        int bottom = chunkY * 32;
        (from, to) = (Math.Max(run.Y0 - bottom, 0), Math.Min(run.Y1 - bottom, 31));
        return from <= to;
    }

    /// <summary>
    /// False if the chunk ends up with too many kinds of blocks. Nothing has been changed then. New kinds are numbered as the game comes across them, along x, then z, then layer by layer, so that the
    /// chunk is stored in the same way, too.
    /// </summary>
    bool ChangeAtOnce(ChunkData its, BlockChunkDataLayer layer, ReadOnlySpan<int> palette, int rock, int chunkY)
    {
        int bits = PackedLayer.Bits(layer);
        Span<byte> same = stackalloc byte[MostKinds];
        for (int i = 0; i < same.Length; i++) same[i] = (byte)i;
        var numbers = cells ??= new byte[PackedLayer.Cells];
        PackedLayer.Read(layer, bits, same, numbers);
        Span<int> kinds = stackalloc int[MostKinds];
        palette.CopyTo(kinds);
        int known = palette.Length;
        bool isChanged = false;

        for (int x = 0; x < 32; x++)
        {
            for (int z = 0; z < 32; z++)
            {
                int column = x * 32 + z;
                foreach (ref readonly var run in runs.AsSpan(column * count, runCounts[column]))
                {
                    if (!IsIn(run, chunkY, out int from, out int to)) continue;
                    int number = -1; // only looked up once there is a block to change: otherwise the game doesn't note this kind
                    for (int y = from; y <= to; y++)
                    {
                        ref byte cell = ref numbers[(y * 32 + z) * 32 + x];
                        if (cell != rock) continue;
                        if (number < 0)
                        {
                            // Air is always the first.
                            number = run.BlockId == 0 ? 0 : kinds[1..known].IndexOf(run.BlockId) + 1;
                            if (number == 0 && run.BlockId != 0)
                            {
                                if (known == MostKinds) return false;
                                number = known;
                                kinds[known++] = run.BlockId;
                            }
                        }
                        cell = (byte)number;
                        isChanged = true;
                    }
                }
            }
        }
        if (!isChanged) return true;
        var pool = PackedLayer.Pool(layer);
        its.blocksLayer = PackedLayer.WriteBlocks(pool, numbers, kinds[..known], bits);
        pool.FreeArrays(layer);
        return true;
    }

    /// <summary>As the game does it, in the same order.</summary>
    void ChangeOneByOne(ChunkData its, int chunkY)
    {
        for (int x = 0; x < 32; x++)
        {
            for (int z = 0; z < 32; z++)
            {
                int column = x * 32 + z;
                foreach (ref readonly var run in runs.AsSpan(column * count, runCounts[column]))
                {
                    if (!IsIn(run, chunkY, out int from, out int to)) continue;
                    for (int y = from; y <= to; y++)
                    {
                        int at = (y * 32 + z) * 32 + x;
                        if (its.GetBlockIdUnsafe(at) == rockId) its.SetBlockUnsafe(at, run.BlockId);
                    }
                }
            }
        }
    }
}
