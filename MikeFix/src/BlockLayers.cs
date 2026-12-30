using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>
/// The step of new land that puts soil, sand, lake beds and tall grass on the bare rock. For each column of blocks, the game works out six noises one after the other, two of which only depend on the place
/// within the chunk, and in the end goes down through the whole column to count air, without using the result. Here, the noise is worked out side by side or only once, and nothing is counted.
/// The columns themselves are still done one after the other, as they share a random number generator and add to the same lists of kinds of blocks.
/// Terra Prety changes one number of this step. The version this was compared with is known, and its change is made here as well.
/// </summary>
internal static class BlockLayersPatch
{
    internal enum Mode { None, Game, TerraPrety }

    const string TerraPrety = "terraprety";

    static readonly AccessTools.FieldRef<GenBlockLayers, ICoreServerAPI?> apiOf = AccessTools.FieldRefAccess<GenBlockLayers, ICoreServerAPI?>("api");

    static readonly MethodBase generate = TerrainGenPatch.Named(typeof(GenBlockLayers), "OnChunkColumnGeneration").Single();

    /// <summary>What isn't called any more or called in another way, with the smaller methods it leads to.</summary>
    static readonly GameCode code = new("Soil, sand and grass are put on new land", () =>
    [
        generate,
        .. TerrainGenPatch.Named(typeof(GenBlockLayers), nameof(GenBlockLayers.RandomlyAdjustPosition), "PutLayers", "GenBeach", nameof(GenBlockLayers.PlaceTallGrass), "LoadBlockLayers"),
        TerrainGenPatch.Overload(typeof(SimplexNoise), nameof(SimplexNoise.Noise), typeof(double), typeof(double)),
        TerrainGenPatch.Overload(typeof(SimplexNoiseOctave), nameof(SimplexNoiseOctave.Evaluate), typeof(double), typeof(double)),
        .. TerrainGenPatch.Named(typeof(ClampedSimplexNoise), nameof(ClampedSimplexNoise.Noise)),
        TerrainGenPatch.Overload(typeof(ChunkData), nameof(ChunkData.GetBlockIdUnsafe), typeof(int)),
        .. TerrainGenPatch.Named(typeof(ChunkData), nameof(ChunkData.GetSolidBlock), nameof(ChunkData.GetFluid), nameof(ChunkData.SetBlockUnsafe), nameof(ChunkData.SetFluid), "get_Item", "set_Item"),
        .. TerrainGenPatch.Named(typeof(ChunkDataLayer), nameof(ChunkDataLayer.GetUnsafe), nameof(ChunkDataLayer.SetUnsafe), nameof(ChunkDataLayer.SetZero), nameof(ChunkDataLayer.Set),
            "NewDataBitsWithFirstValue", "MakeSpaceInPalette"),
    ], IsKnown);

    static readonly ConditionalWeakTable<ICoreAPI, StrongBox<Mode>> modes = new();
    static readonly ConditionalWeakTable<GenBlockLayers, LayerWork> works = new();

    public static void Apply(Harmony harmony) => harmony.Patch(generate, prefix: new HarmonyMethod(typeof(BlockLayersPatch), nameof(Before)));

    static bool IsKnown(MethodBase method, string owner) => owner == TerraPrety && method == generate && IsVerifiedTerraPrety();

    static readonly AccessTools.FieldRef<Patch, string> patchModuleOf = AccessTools.FieldRefAccess<Patch, string>("moduleGUID");
    static readonly AccessTools.FieldRef<Patch, int> patchTokenOf = AccessTools.FieldRefAccess<Patch, int>("methodToken");

    /// <summary>Whether Terra Prety has done nothing to this step but rewrite it once, with code that we know: it takes away that the bottom of the sea is raised where it is dry.</summary>
    static bool IsVerifiedTerraPrety()
    {
        if (Harmony.GetPatchInfo(generate) is not { } info || info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Any(p => p.owner == TerraPrety)) return false;
        if (info.Transpilers.Where(p => p.owner == TerraPrety).ToArray() is not [var patch]) return false;
        // Comparing the module and token directly avoids Harmony's PatchMethod lookup, which scans all assemblies with Parallel.ForEach.
        if (AccessTools.TypeByName("TerraPrety.Patch") is not { } type || AccessTools.DeclaredMethod(type, "DisableSeaLevelRiseTranspiler") is not { } expected) return false;
        return patchModuleOf(patch) == expected.Module.ModuleVersionId.ToString() && patchTokenOf(patch) == expected.MetadataToken && KnownCode.IsSame(expected, "43CD4CC727889667");
    }

    /// <summary>Settled when a world first needs it, together with the question whether other mods are in the way.</summary>
    internal static Mode ModeFor(ICoreAPI api) => modes.GetValue(api, a => new StrongBox<Mode>(!code.IsUnchanged(a) ? Mode.None
        : Harmony.GetPatchInfo(generate)?.Owners.Contains(TerraPrety) == true ? Mode.TerraPrety : Mode.Game)).Value;

    internal static bool Before(GenBlockLayers __instance, IChunkColumnGenerateRequest request)
    {
        if (!MF.Config.SpeedUpBlockLayers || __instance.GetType() != typeof(GenBlockLayers) || apiOf(__instance) is not { } api) return true;
        var mode = ModeFor(api);
        return mode == Mode.None || !Generate(__instance, api, request.Chunks, request.ChunkX, request.ChunkZ, mode == Mode.TerraPrety);
    }

    /// <summary>False if there is something this can't do. Nothing has been changed then, and no random number used up.</summary>
    internal static bool Generate(GenBlockLayers game, ICoreServerAPI api, IServerChunk[] chunks, int chunkX, int chunkZ, bool terraPrety)
    {
        var work = works.GetOrCreateValue(game);
        lock (work) return work.Generate(game, api, chunks, chunkX, chunkZ, terraPrety);
    }
}

/// <summary>GenBlockLayers.OnChunkColumnGeneration, with room that is used again for each column of chunks.</summary>
internal sealed class LayerWork
{
    /// <summary>Columns of blocks in a column of chunks.</summary>
    const int Columns = 32 * 32;

    delegate void LoadLayers(GenBlockLayers game, double posRand, float rainRel, float temperature, int unscaledTemp, int posY, BlockPos pos, int firstBlockId, bool isOcean, int biome);

    static readonly AccessTools.FieldRef<GenBlockLayers, LCGRandom?> rndOf = AccessTools.FieldRefAccess<GenBlockLayers, LCGRandom?>("rnd");
    static readonly AccessTools.FieldRef<GenBlockLayers, int> mapHeightOf = AccessTools.FieldRefAccess<GenBlockLayers, int>("mapheight");
    static readonly AccessTools.FieldRef<GenBlockLayers, ClampedSimplexNoise?> grassDensityOf = AccessTools.FieldRefAccess<GenBlockLayers, ClampedSimplexNoise?>("grassDensity");
    static readonly AccessTools.FieldRef<GenBlockLayers, ClampedSimplexNoise?> grassHeightOf = AccessTools.FieldRefAccess<GenBlockLayers, ClampedSimplexNoise?>("grassHeight");
    static readonly AccessTools.FieldRef<GenBlockLayers, int> boilingWaterOf = AccessTools.FieldRefAccess<GenBlockLayers, int>("boilingWaterBlockId");
    static readonly AccessTools.FieldRef<GenBlockLayers, List<int>?> layerIdsOf = AccessTools.FieldRefAccess<GenBlockLayers, List<int>?>("BlockLayersIds");
    /// <summary>Which layers a column gets is still worked out by the game.</summary>
    static readonly LoadLayers loadLayers = AccessTools.MethodDelegate<LoadLayers>(AccessTools.Method(typeof(GenBlockLayers), "LoadBlockLayers"));

    readonly Action<int> workOutNoise;

    // By x * 32 + z, as the columns of blocks are gone through in this order.
    readonly double[] moveX = new double[Columns], moveZ = new double[Columns];
    readonly int[] lower = new int[Columns];
    /// <summary>The game asks for this noise with the place within the chunk, so that it is the same in every chunk of the world.</summary>
    readonly double[] grassDensities = new double[Columns], grassHeights = new double[Columns];
    ClampedSimplexNoise? grassDensity, grassHeight;
    readonly BlockPos pos = new(0);

    // Of this column of chunks
    GenBlockLayers game = null!;
    ChunkData[] data = [];
    IList<Block> blocks = [];
    BlockLayerConfig config = null!;
    GlobalConfig ids = null!;
    LCGRandom rnd = null!;
    SimplexNoise noiseX = null!, noiseZ = null!;
    ushort[] rain = [];
    int[] topRocks = [];
    int worldX, worldZ, mapHeight, boilingWater;

    public LayerWork() => workOutNoise = WorkOutNoise;

    public bool Generate(GenBlockLayers game, ICoreServerAPI api, IServerChunk[] chunks, int chunkX, int chunkZ, bool terraPrety)
    {
        if (chunks == null || chunks.Length == 0 || chunkX < 0 || chunkZ < 0 || chunks[0]?.MapChunk is not { MapRegion: { } region } mapChunk) return false;
        if (rndOf(game) is not { } random || game.blockLayerConfig is not { Tallgrass: not null, BeachLayer: not null } layerConfig || game.gcfg is not { } globalConfig || layerIdsOf(game) == null) return false;
        if (game.distort2dx is not { } warpX || game.distort2dz is not { } warpZ || grassDensityOf(game) is not { } density || grassHeightOf(game) is not { } tallness
            || warpX.GetType() != typeof(SimplexNoise) || warpZ.GetType() != typeof(SimplexNoise)
            || density.GetType() != typeof(ClampedSimplexNoise) || tallness.GetType() != typeof(ClampedSimplexNoise)) return false;
        if (region.ForestMap is not { } forestMap || region.ClimateMap is not { } climateMap || region.BeachMap is not { } beachMap) return false;
        if (mapChunk.RainHeightMap is not { Length: >= Columns } rainHeights || mapChunk.WorldGenTerrainHeightMap is not { Length: >= Columns } heights || mapChunk.TopRockIdMap is not { Length: >= Columns } rocks) return false;
        int regionChunks = api.WorldManager.RegionSize / 32, sea = TerraGenConfig.seaLevel, top = chunks.Length * 32;
        mapHeight = mapHeightOf(game);
        if (regionChunks <= 0 || mapHeight > top || sea > top) return false;
        for (int i = 0; i < Columns; i++)
        {
            if (heights[i] >= top) return false;
        }

        if (data.Length != chunks.Length) data = new ChunkData[chunks.Length];
        try
        {
            for (int cy = 0; cy < chunks.Length; cy++)
            {
                if (chunks[cy]?.Data is not ChunkData its) return false;
                data[cy] = its;
            }
            (this.game, blocks, config, ids, rnd, boilingWater) = (game, api.World.Blocks, layerConfig, globalConfig, random, boilingWaterOf(game));
            (noiseX, noiseZ, rain, topRocks, worldX, worldZ) = (warpX, warpZ, rainHeights, rocks, chunkX * 32, chunkZ * 32);
            if (density != grassDensity || tallness != grassHeight) WorkOutGrass(density, tallness);
            Threads.For(32, workOutNoise);

            rnd.InitPositionSeed(chunkX, chunkZ);
            int inX = chunkX % regionChunks, inZ = chunkZ % regionChunks;
            var forests = TerrainShape.Corners.Of(forestMap, inX, inZ, regionChunks);
            var beaches = TerrainShape.Corners.Of(beachMap, inX, inZ, regionChunks);
            float climateSize = (float)climateMap.InnerSize / (float)regionChunks;
            var biomeMap = region.BiomeMap;
            float biomeSize = biomeMap == null ? 0f : (float)biomeMap.InnerSize / (float)regionChunks;
            float transition = config.blockLayerTransitionSize;

            for (int x = 0; x < 32; x++)
            {
                for (int z = 0; z < 32; z++)
                {
                    int column = z * 32 + x, noise = x * 32 + z;
                    int surface = rain[column];
                    if (surface >= mapHeight) continue;
                    int biome = biomeMap == null ? 0 : biomeMap.GetUnpaddedInt((int)((float)inX * biomeSize + (float)x / 32f * biomeSize), (int)((float)inZ * biomeSize + (float)z / 32f * biomeSize));
                    pos.Set(worldX + x, 1, worldZ + z);
                    int shift = (int)(moveX[noise] / 5.0);
                    double posRand = ((double)GameMath.MurmurHash3(pos.X, 1, pos.Z) / 2147483647.0 + 1.0) * (double)transition;

                    int climate = climateMap.GetUnpaddedColorLerped((float)inX * climateSize + climateSize * ((float)x + (float)moveX[noise]) / 32f, (float)inZ * climateSize + climateSize * ((float)z + (float)moveZ[noise]) / 32f);
                    int unscaledTemp = (climate >> 16) & 0xFF;
                    float temp = Climate.GetScaledAdjustedTemperatureFloat(unscaledTemp, surface - sea + shift);
                    float tempRel = (float)Climate.GetAdjustedTemperature(unscaledTemp, surface - sea + shift) / 255f;
                    float rainRel = (float)Climate.GetRainFall((climate >> 8) & 0xFF, surface + shift) / 255f;
                    float forestRel = forests.At((float)x / 32f, (float)z / 32f) / 255f;

                    int ground = heights[column];
                    int rockId = data[ground / 32].GetBlockIdUnsafe(At(x, ground, z));
                    if (blocks[rockId].BlockMaterial is not (EnumBlockMaterial.Stone or EnumBlockMaterial.Water)) continue;
                    // Terra Prety multiplies with 0 instead of 40 here, so that nothing is raised.
                    if (!terraPrety && ground < sea) Raise(heights, x, z, ground, (int)Math.Min(Math.Max(0f, (0.5f - rainRel) * 40f), sea - ground), rockId);

                    pos.Y = surface;
                    PutLayers(posRand, x, z, lower[noise], rainRel, temp, unscaledTemp, biome);
                    if (surface == sea - 1) PutBeach(x, surface, z, beaches.At((float)x / 32f, (float)z / 32f) / 255f, rockId);
                    PlaceTallGrass(x, surface, z, rainRel, tempRel, temp, forestRel, biome);
                }
            }
            return true;
        }
        finally
        {
            // Nothing of the world is kept in memory from here.
            Array.Clear(data);
            blocks = [];
            rain = [];
            topRocks = [];
            (this.game, config, ids, rnd, noiseX, noiseZ) = (null!, null!, null!, null!, null!, null!);
        }
    }

    /// <summary>The number of a block within its chunk.</summary>
    static int At(int x, int y, int z) => (32 * (y % 32) + z) * 32 + x;

    void WorkOutGrass(ClampedSimplexNoise density, ClampedSimplexNoise tallness)
    {
        for (int x = 0; x < 32; x++)
        {
            for (int z = 0; z < 32; z++)
            {
                grassDensities[x * 32 + z] = density.Noise(x, z, -0.5);
                grassHeights[x * 32 + z] = tallness.Noise(x, z);
            }
        }
        (grassDensity, grassHeight) = (density, tallness);
    }

    void WorkOutNoise(int x)
    {
        int blockX = worldX + x;
        for (int z = 0; z < 32; z++)
        {
            int blockZ = worldZ + z, noise = x * 32 + z;
            moveX[noise] = noiseX.Noise(blockX, blockZ);
            moveZ[noise] = noiseZ.Noise(blockX, blockZ);
            lower[noise] = (int)(noiseX.Noise(-blockX, -blockZ) / 4.0);
        }
    }

    /// <summary>Raises the bottom of the sea where it is dry.</summary>
    void Raise(ushort[] heights, int x, int z, int ground, int by, int rockId)
    {
        if (by <= 0) return;
        ref ushort height = ref heights[z * 32 + x];
        height = (ushort)Math.Max(ground + by - 1, height);
        for (int y = ground; y < ground + by; y++)
        {
            var its = data[y / 32];
            int at = At(x, y, z);
            its.SetBlockUnsafe(at, rockId);
            ClearFluid(its, at);
        }
    }

    /// <summary>From the top down, the first blocks that aren't air, water or ice become the layers.</summary>
    void PutLayers(double posRand, int x, int z, int lowerBy, float rainRel, float temp, int unscaledTemp, int biome)
    {
        int used = 0, usedUnderWater = 0, top = pos.Y, column = z * 32 + x;
        bool isUnderWater = false, isOcean = false, isUnderIce = false, isLoaded = false;
        var layers = layerIdsOf(game)!;
        while (pos.Y > 0)
        {
            var its = data[pos.Y / 32];
            int at = At(x, pos.Y, z), id = its.GetBlockIdUnsafe(at);
            if (id == 0) id = its.GetFluid(at);
            pos.Y--;
            if (id == 0)
            {
                if (used > 0 && temp > -18f || usedUnderWater > 0) return;
                continue;
            }
            if (id == ids.saltWaterBlockId)
            {
                isOcean = isUnderWater = true;
                continue;
            }
            if (id == ids.waterBlockId || id == boilingWater)
            {
                isUnderWater = true;
                continue;
            }
            if (id == ids.lakeIceBlockId)
            {
                isUnderIce = true;
                continue;
            }
            if (!isLoaded)
            {
                topRocks[column] = id;
                if (isUnderIce) return;
                loadLayers(game, posRand, rainRel, temp, unscaledTemp, top + lowerBy, pos, id, isOcean, biome);
                isLoaded = true;
                if (!isUnderWater) rain[column] = (ushort)(pos.Y + 1);
            }
            var underWater = game.layersUnderWater;
            if (used >= layers.Count || isUnderWater && usedUnderWater >= underWater.Length) return;
            its.SetBlockUnsafe(at, isUnderWater ? underWater[usedUnderWater++] : layers[used++]);
            ClearFluid(its, at);
        }
    }

    void PutBeach(int x, int y, int z, float beachRel, int rockId)
    {
        var beach = config.BeachLayer;
        int id = beach.BlockId;
        if (beach.BlockIdMapping != null && !beach.BlockIdMapping.TryGetValue(rockId, out id) || !((double)beachRel > 0.5)) return;
        var its = data[y / 32];
        int at = At(x, y, z);
        if (its.GetBlockIdUnsafe(at) == 0) return;
        int fluid = its.GetFluid(at);
        if (fluid == ids.waterBlockId || fluid == ids.lakeIceBlockId) return;
        its.SetBlockUnsafe(at, id);
        if (fluid != 0) ClearFluid(its, at);
    }

    /// <summary>Each random number is drawn exactly when the game draws it, as all later ones depend on that.</summary>
    void PlaceTallGrass(int x, int y, int z, float rainRel, float tempRel, float temp, float forestRel, int biome)
    {
        var grass = config.Tallgrass;
        int noise = x * 32 + z;
        double chance = (double)grass.RndWeight * rnd.NextDouble() + (double)grass.PerlinWeight * grassDensities[noise];
        double extra = Math.Max(0.0, (double)(rainRel * tempRel) - 0.25);
        if (chance <= GameMath.Clamp((double)forestRel - extra, 0.05, 0.99) || y >= mapHeight - 1 || y < 1) return;
        var its = data[y / 32];
        int at = At(x, y, z), id = its.GetBlockIdUnsafe(at);
        if (id == 0) id = its.GetFluid(at);
        if (blocks[id].Fertility <= rnd.NextInt(100)) return;

        if (grass.BlockCodeByBiome is { } byBiome)
        {
            for (int i = FirstKind(noise, byBiome.Length); i < byBiome.Length; i++)
            {
                if (byBiome[i].Biome != -1 && byBiome[i].Biome != biome) continue;
                SetBlock(data[(y + 1) / 32], At(x, y + 1, z), byBiome[i].BlockId);
                return;
            }
        }
        if (grass.BlockCodeByMin is not { } byMin) return;
        for (int i = FirstKind(noise, byMin.Length); i < byMin.Length; i++)
        {
            var kind = byMin[i];
            if (!(forestRel <= kind.MaxForest && rainRel >= kind.MinRain && temp >= (float)kind.MinTemp)) continue;
            SetBlock(data[(y + 1) / 32], At(x, y + 1, z), kind.BlockId);
            return;
        }
    }

    /// <summary>The kinds of grass go from tall to short.</summary>
    int FirstKind(int noise, int count)
    {
        double first = Math.Max(0.0, grassHeights[noise] * (double)count - 1.0);
        return (int)first + (rnd.NextDouble() < first ? 1 : 0);
    }

    /// <summary>Nobody else has these chunks yet, so there is no need to lock them. A layer without blocks is left to the game.</summary>
    static void SetBlock(ChunkData its, int at, int id)
    {
        if (its.blocksLayer is { palette: not null } layer && PackedLayer.Bits(layer) > 0) layer.SetUnsafe(at, id);
        else its[at] = id;
    }

    /// <summary>The game also makes room for water in chunks without any, just to note that there is none.</summary>
    static void ClearFluid(ChunkData its, int at)
    {
        if (its.fluidsLayer is { palette: not null } fluids && PackedLayer.Bits(fluids) > 0) fluids.SetZero(at);
    }
}
