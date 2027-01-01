using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The land is compared with what the game's own GenTerra makes of the same maps, down to how it is stored.</summary>
[Collection("config")]
public sealed class TerrainGenTests : IDisposable
{
    const int Mantle = 3, Rock = 5, Water = 11, SaltWater = 12, Ice = 13;
    const int RegionChunks = 16;

    static readonly MethodInfo generate = AccessTools.Method(typeof(GenTerra), "generate");
    static readonly GameCode code = (GameCode)AccessTools.Field(typeof(TerrainGenPatch), "code").GetValue(null)!;

    // All of these are shared by the whole game.
    readonly MikeFixConfig configBefore = MF.Config;
    readonly LandformsWorldProperty landformsBefore = NoiseLandforms.landforms;
    readonly int seaBefore = TerraGenConfig.seaLevel, smoothingBefore = TerraGenConfig.landFormSmoothingRadius;

    /// <summary>Off, so that "the game" is the game, whatever another test may have patched.</summary>
    public TerrainGenTests() => MF.Config = new MikeFixConfig { SpeedUpTerrainGeneration = false };

    public void Dispose()
    {
        MF.Config = configBefore;
        NoiseLandforms.landforms = landformsBefore;
        (TerraGenConfig.seaLevel, TerraGenConfig.landFormSmoothingRadius) = (seaBefore, smoothingBefore);
    }

    /// <summary>Keeps what is written to the log.</summary>
    public class Log : DispatchProxy
    {
        public readonly List<string> Lines = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (args is [string text, object[] values]) Lines.Add(string.Format(text, values));
            return method!.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    static T Make<T>(params (string Method, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, WorldGenTests.Fake>();
        foreach (var (method, value) in answers) ((WorldGenTests.Fake)(object)fake).Answers[method] = value;
        return fake;
    }

    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    static T Get<T>(object target, string field) => (T)AccessTools.Field(target.GetType(), field).GetValue(target)!;

    static IntDataMap2D Map(int inner, int padding, System.Func<int, int, int> value)
    {
        int size = inner + 2 * padding;
        var data = new int[size * size];
        for (int i = 0; i < data.Length; i++) data[i] = value(i % size, i / size);
        return new IntDataMap2D { Data = data, Size = size, TopLeftPadding = padding, BottomRightPadding = padding };
    }

    /// <summary>Warm, without oceans and mountains, as long as nothing else is set.</summary>
    static ServerMapRegion Region(System.Func<int, int, int> landform, int landformsWide = 32) => new()
    {
        LandformMap = Map(landformsWide, 4, landform), ClimateMap = Map(16, 1, (_, _) => 200 << 16), ModMaps = [],
    };

    /// <summary>Rock below the first height, a mixture up to the second, and air above. Both are parts of the height of the world.</summary>
    static LandformVariant Landform(Random random, float low, float high, float atLow = 1f) => new()
    {
        TerrainOctaves = [.. Enumerable.Range(0, 9).Select(i => i != 4 && random.Next(4) == 0 ? 0.0 : 0.05 + random.NextDouble() * 0.8)],
        TerrainOctaveThresholds = [.. Enumerable.Range(0, 11).Select(_ => random.Next(2) == 0 ? 0.0 : random.NextDouble() * 0.4)],
        TerrainYKeyPositions = [0f, low, high], TerrainYKeyThresholds = [atLow, atLow, 0f],
    };

    /// <summary>All rock or all air. More octaves than any world has, as the game can't add to those that are 0.</summary>
    static LandformVariant Only(bool rock) => new()
    {
        TerrainOctaves = new double[16], TerrainOctaveThresholds = new double[16],
        TerrainYKeyPositions = rock ? [0f, 1f] : [0f], TerrainYKeyThresholds = rock ? [1f, 1f] : [0f],
    };

    static LandformVariant[] Landforms(Random random, int count) =>
    [
        .. Enumerable.Range(0, count).Select(_ => (Low: 0.1f + random.NextSingle() * 0.5f, Wide: 0.05f + random.NextSingle() * 0.3f)).Select(p => Landform(random, p.Low, p.Low + p.Wide)),
        Landform(random, 0.3f, 0.6f, 0.9f), // may have holes down to the mantle
    ];

    sealed class World
    {
        public readonly int Height;
        public readonly ICoreServerAPI Api;
        public readonly GenTerra Game = new();
        public readonly LandformVariant[] Landforms;
        public readonly ServerMapRegion Region;
        public readonly Log Log;
        readonly ChunkDataPool pool = new(32, (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain)));

        /// <param name="region">The same maps for all regions.</param>
        public World(int height, int seed, LandformVariant[] landforms, ServerMapRegion region)
        {
            (Height, Landforms, Region) = (height, landforms, region);
            TerraGenConfig.seaLevel = (int)(0.4313725490196078 * (double)height);
            var ids = new GlobalConfig { mantleBlockId = Mantle, defaultRockId = Rock, waterBlockId = Water, saltWaterBlockId = SaltWater, lakeIceBlockId = Ice };
            var manager = Make<IWorldManagerAPI>(("get_MapSizeX", 512000), ("get_MapSizeY", height), ("get_RegionSize", RegionChunks * 32), ("get_Seed", seed), ("get_SeedWorldgen", seed));
            var log = DispatchProxy.Create<ILogger, Log>();
            Log = (Log)(object)log;
            Api = Make<ICoreServerAPI>(("get_WorldManager", manager), ("get_World", Make<IServerWorldAccessor>(("get_Seed", seed), ("get_SeedWorldgen", seed))),
                ("get_Server", Make<IServerAPI>(("get_Config", Make<IServerConfig>()))), ("get_ModLoader", Make<IModLoader>()), ("get_Event", Make<IServerEventAPI>()),
                ("get_Logger", log), ("get_ObjectCache", new Dictionary<string, object> { [GlobalConfig.cacheKey] = ids }));

            for (int i = 0; i < landforms.Length; i++) landforms[i].Init(manager, i);
            NoiseLandforms.landforms = new LandformsWorldProperty { LandFormsByIndex = landforms };
            Set(Game, "api", Api);
            Game.initWorldGen();
            // The game does this with the first column.
            Set(Game, "landforms", NoiseLandforms.landforms);
            Set(Game, "terrainYThresholds", landforms.Select(l => l.TerrainYThresholds).ToArray());
        }

        public IServerChunk[] Column()
        {
            var map = new ServerMapChunk { MapRegion = Region, RainHeightMap = new ushort[1024], WorldGenTerrainHeightMap = new ushort[1024] };
            var chunks = new IServerChunk[Height / 32];
            for (int y = 0; y < chunks.Length; y++)
            {
                var chunk = ServerChunk.CreateNew(pool);
                chunk.serverMapChunk = map;
                chunks[y] = chunk;
            }
            return chunks;
        }

        public IServerChunk[] ByGame(int chunkX, int chunkZ)
        {
            var chunks = Column();
            generate.Invoke(Game, [chunks, chunkX, chunkZ, false]);
            return chunks;
        }

        public IServerChunk[] ByUs(int chunkX, int chunkZ, bool terraPrety = false)
        {
            var chunks = Column();
            Assert.True(TerrainGenPatch.Generate(Game, Api, chunks, chunkX, chunkZ, terraPrety));
            return chunks;
        }

        /// <summary>Compares one column, and returns it.</summary>
        public IServerChunk[] Compare(int chunkX, int chunkZ)
        {
            var game = ByGame(chunkX, chunkZ);
            Same(game, ByUs(chunkX, chunkZ), $"{chunkX}, {chunkZ}");
            return game;
        }
    }

    static ChunkData Data(IServerChunk chunk) => (ChunkData)chunk.Data;

    static void Same(IServerChunk[] game, IServerChunk[] ours, string where)
    {
        for (int y = 0; y < game.Length; y++)
        {
            Same(Data(game[y]).blocksLayer, Data(ours[y]).blocksLayer, $"{where}: blocks of chunk {y}");
            Same(Data(game[y]).fluidsLayer, Data(ours[y]).fluidsLayer, $"{where}: fluids of chunk {y}");
        }
        var (map, ourMap) = (game[0].MapChunk, ours[0].MapChunk);
        Assert.Equal(map.RainHeightMap, ourMap.RainHeightMap);
        Assert.Equal(map.WorldGenTerrainHeightMap, ourMap.WorldGenTerrainHeightMap);
        Assert.Equal(map.YMax, ourMap.YMax);
    }

    /// <summary>Sets a block in both at the end.</summary>
    internal static void Same(ChunkDataLayer? game, ChunkDataLayer? ours, string where)
    {
        Assert.True(game == null == (ours == null), $"{where}: {(game == null ? "only we" : "only the game")} made some");
        if (game == null || ours == null) return;
        for (int i = 0; i < 32768; i++)
        {
            if (game.Get(i) != ours.Get(i) || game.GetUnsafe(i) != ours.GetUnsafe(i)) Assert.Fail($"{where}: place {i} is {game.Get(i)} in the game, {ours.Get(i)} here");
        }
        // From here on, it is about the save file and about what later steps do with it.
        Assert.True(game.palette.AsSpan().SequenceEqual(ours.palette), $"{where}: palette {string.Join(" ", game.palette)} in the game, {string.Join(" ", ours.palette)} here");
        Assert.True(game.paletteCount == ours.paletteCount, $"{where}: length of the palette");
        int bits = PackedLayer.Bits(game);
        Assert.True(bits == PackedLayer.Bits(ours), $"{where}: number of bits");
        var (planes, ourPlanes) = (PackedLayer.Planes(game), PackedLayer.Planes(ours));
        Assert.Equal(planes.Length, ourPlanes.Length);
        for (int b = 0; b < bits; b++) Assert.True(planes[b].AsSpan().SequenceEqual(ourPlanes[b]), $"{where}: plane {b}");
        Assert.Equal(game.Get.Method, ours.Get.Method);
        // Something else, put in the same way, has to end up the same, too.
        game.Set(77, 99);
        ours.Set(77, 99);
        Assert.True(game.palette.AsSpan().SequenceEqual(ours.palette) && ours.Get(77) == 99 && game.Get(78) == ours.Get(78), $"{where}: a block set later");
    }

    static int Count(IServerChunk[] chunks, int block)
    {
        int count = 0;
        foreach (var chunk in chunks) for (int i = 0; i < 32768; i++) if (chunk.Data[i] == block) count++;
        return count;
    }

    [Theory]
    [InlineData(256, 1, true, true)]
    [InlineData(256, -77, true, false)]
    [InlineData(256, 3, false, true)]
    [InlineData(320, 9, true, true)]
    [InlineData(384, 4, true, true)]
    [InlineData(384, 123456, false, false)]
    public void Land_is_the_same(int height, int seed, bool oceans, bool upheavals)
    {
        var random = new Random(seed);
        var region = Region((_, _) => random.Next(9));
        region.ClimateMap = Map(16, 1, (_, _) => random.Next(256) << 16);
        if (oceans) region.OceanMap = Map(16, 1, (_, _) => random.Next(3) == 0 ? random.Next(256) : 0);
        if (upheavals) region.UpheavelMap = Map(16, 1, (_, _) => random.Next(4) == 0 ? 0 : random.Next(256));
        var world = new World(height, seed, Landforms(random, 8), region);
        int rock = 0, air = 0;
        for (int i = 0; i < 12; i++)
        {
            var made = world.Compare(8000 + random.Next(64), 7950 + random.Next(64));
            rock += Count(made, Rock);
            air += Count(made, 0);
        }
        Assert.True(rock > 100_000 && air > 100_000, $"{rock} {air}");
    }

    /// <summary>The surface may be at the lowest or highest block of a chunk, where the game goes on to the next one.</summary>
    [Theory]
    [InlineData(110)]
    [InlineData(97)]
    [InlineData(96)]
    [InlineData(33)]
    [InlineData(254)]
    public void Water_salt_water_and_ice_in_one_chunk_are_the_same(int sea)
    {
        var region = Region((_, _) => 0);
        region.OceanMap = Map(16, 1, (x, _) => x % 2 * 12);
        region.ClimateMap = Map(16, 1, (_, z) => z % 2 * 255 << 16);
        var random = new Random(sea);
        foreach (var landform in new[] { Only(false), Landform(random, (sea - 25) / 256f, (sea + 1) / 256f) })
        {
            var world = new World(256, sea, [landform], region);
            TerraGenConfig.seaLevel = sea;
            var palettes = new HashSet<string>();
            for (int i = 0; i < 6; i++)
            {
                var made = world.ByGame(8000 + i, 7990 + i / 2);
                if (Data(made[(sea - 1) / 32]).fluidsLayer is { paletteCount: 4 } all) palettes.Add(string.Join(" ", all.palette));
                Same(made, world.ByUs(8000 + i, 7990 + i / 2), $"sea at {sea}, column {i}");
            }
            // Also in more than one order.
            Assert.True(palettes.Count > 1 || landform.TerrainOctaves.Length < 16, $"sea at {sea}: {palettes.Count}");
        }
    }

    [Theory]
    [InlineData(256)]
    [InlineData(384)]
    public void Mountains_at_the_top_of_the_world_are_the_same(int height)
    {
        var random = new Random(height);
        var region = Region((_, _) => random.Next(3));
        region.UpheavelMap = Map(16, 1, (_, _) => 200 + random.Next(56));
        var world = new World(height, 5, [Landform(random, 0.75f, 0.95f), Landform(random, 0.85f, 0.97f), Landform(random, 0.6f, 0.99f)], region);
        int highest = 0;
        for (int i = 0; i < 8; i++) highest = Math.Max(highest, world.Compare(400 + i * 37, 9000 + i * 11)[0].MapChunk.YMax);
        Assert.True(highest > height * 0.9, $"{highest}");
    }

    [Theory]
    [InlineData(256, true)]
    [InlineData(256, false)]
    [InlineData(384, true)]
    [InlineData(384, false)]
    public void Only_rock_or_only_air_is_the_same(int height, bool rock)
    {
        // An empty map counts as none, for oceans only.
        foreach (var ocean in new[] { null, IntDataMap2D.CreateEmpty() })
        {
            var region = Region((_, _) => 0);
            region.OceanMap = ocean;
            var world = new World(height, 1, [Only(rock)], region);
            foreach (int sea in new[] { TerraGenConfig.seaLevel, 1 })
            {
                TerraGenConfig.seaLevel = sea;
                var made = world.ByGame(8000, 8000);
                Assert.Equal(rock ? (height - 2) * 1024 : 0, Count(made, Rock));
                Assert.Equal(rock ? 0 : (sea - 1) * 1024, Count(made, Water));
                Assert.Equal(rock ? 3 : 2, Data(made[0]).blocksLayer.paletteCount);
                Same(made, world.ByUs(8000, 8000), $"sea at {sea}");
            }
        }
    }

    [Fact]
    public void Many_landforms_close_together_are_the_same()
    {
        TerraGenConfig.landFormSmoothingRadius = 5;
        var random = new Random(8);
        var world = new World(256, 21, Landforms(random, 149), Region((_, _) => random.Next(150), 128));
        var near = new LerpedWeightedIndex2DMap(world.Region.LandformMap.Data, world.Region.LandformMap.Size, 5, 4, 4).WeightsAt(64f, 64f, new float[150]);
        Assert.True(near.Count(w => w != 0f) > 64, $"{near.Count(w => w != 0f)}");
        foreach (var (x, z) in new[] { (0, 0), (7, 9), (15, 15) }) world.Compare(8000 + x, 8000 + z);
    }

    /// <summary>The game sets everything up again without starting anew, for instance for /wgen.</summary>
    [Fact]
    public void Other_landforms_count_from_the_next_column_on()
    {
        var random = new Random(3);
        var world = new World(256, 21, Landforms(random, 8), Region((_, _) => random.Next(9)));
        world.Compare(8000, 8000);
        var others = Landforms(random, 8);
        for (int i = 0; i < others.Length; i++) others[i].Init(world.Api.WorldManager, i);
        NoiseLandforms.landforms = new LandformsWorldProperty { LandFormsByIndex = others };
        world.Game.initWorldGen();
        Set(world.Game, "landforms", NoiseLandforms.landforms);
        Set(world.Game, "terrainYThresholds", others.Select(l => l.TerrainYThresholds).ToArray());
        world.Compare(8000, 8000);
    }

    [Fact]
    public void Land_with_something_in_it_is_left_to_the_game()
    {
        var world = new World(256, 1, [Only(false)], Region((_, _) => 0));
        var chunks = world.Column();
        Data(chunks[5]).SetFluid(4, Water);
        Assert.False(TerrainGenPatch.Generate(world.Game, world.Api, chunks, 8000, 8000, false));
        Assert.Null(Data(chunks[0]).blocksLayer);
        Assert.False(TerrainGenPatch.Generate(world.Game, world.Api, world.Column()[..7], 8000, 8000, false));
        Assert.False(TerrainGenPatch.Generate(world.Game, world.Api, world.Column(), -1, 8000, false));
        TerraGenConfig.seaLevel = 255;
        Assert.False(TerrainGenPatch.Generate(world.Game, world.Api, world.Column(), 8000, 8000, false));
    }

    // Stepping aside

    static void KnowsTheGame() => Assert.All(code.Methods, m => Assert.True(KnownCode.Knows(m), KnownCode.Name(m)));

    static IChunkColumnGenerateRequest Request(IServerChunk[] chunks, int chunkX, int chunkZ, bool smoothing)
    {
        var heights = new ushort[8][];
        if (smoothing) heights[Cardinal.North.Index] = [.. Enumerable.Range(0, 1024).Select(i => (ushort)(130 + i % 7))];
        return Make<IChunkColumnGenerateRequest>(("get_Chunks", chunks), ("get_ChunkX", chunkX), ("get_ChunkZ", chunkZ), ("get_RequiresChunkBorderSmoothing", smoothing), ("get_NeighbourTerrainHeight", heights));
    }

    /// <summary>The whole way, as the game calls it for a new column.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Patched_generation_makes_the_same_land(bool smoothing)
    {
        KnowsTheGame();
        var random = new Random(6);
        var world = new World(256, 6, Landforms(random, 8), Region((_, _) => random.Next(9)));
        var start = AccessTools.Method(typeof(GenTerra), "OnChunkColumnGen");
        var harmony = new Harmony("mikefix-tests-terrain");
        try
        {
            var game = world.Column();
            start.Invoke(world.Game, [Request(game, 8003, 8004, smoothing)]);
            TerrainGenPatch.Apply(harmony);
            MF.Config = new MikeFixConfig { SpeedUpTerrainGeneration = true };
            var ours = world.Column();
            start.Invoke(world.Game, [Request(ours, 8003, 8004, smoothing)]);
            Same(game, ours, "patched");
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    [Fact]
    public void Switched_off_or_beside_old_land_the_game_does_it()
    {
        KnowsTheGame();
        var world = new World(256, 1, [Only(false)], Region((_, _) => 0));
        var chunks = world.Column();
        Assert.True(TerrainGenPatch.Before(world.Game, chunks, 8000, 8000, false));
        MF.Config = new MikeFixConfig { SpeedUpTerrainGeneration = true };
        Assert.True(TerrainGenPatch.Before(world.Game, chunks, 8000, 8000, true));
        Assert.All(chunks, c => Assert.True(Data(c) is { blocksLayer: null, fluidsLayer: null }));
        Assert.False(TerrainGenPatch.Before(world.Game, chunks, 8000, 8000, false)); // only now it is ours
        Assert.NotNull(Data(chunks[0]).blocksLayer);
        Assert.Equal(TerrainGenPatch.Mode.Game, TerrainGenPatch.ModeFor(world.Api));
    }

    static void Nothing() { }

    static IEnumerable<CodeInstruction> Unchanged(IEnumerable<CodeInstruction> instructions) => instructions;

    /// <summary>Also for Terra Prety, if only one of its changes is there, or if they aren't those we know.</summary>
    [Theory]
    [InlineData("someothermod", true, false)]
    [InlineData("someothermod", false, true)]
    [InlineData("terraprety", true, false)]
    [InlineData("terraprety", false, true)]
    [InlineData("terraprety", true, true)]
    public void Changes_by_another_mod_are_left_alone(string mod, bool whole, bool column)
    {
        MF.Config = new MikeFixConfig { SpeedUpTerrainGeneration = true };
        var methods = code.Methods;
        Assert.Equal("generate", methods[0].Name);
        Assert.Contains("<generate>b__", methods[1].Name);
        foreach (bool rewrites in new[] { false, true })
        {
            var world = new World(256, 1, [Only(false)], Region((_, _) => 0));
            var harmony = new Harmony(mod);
            var patch = new HarmonyMethod(typeof(TerrainGenTests), rewrites ? nameof(Unchanged) : nameof(Nothing));
            try
            {
                foreach (var method in new[] { whole ? methods[0] : null, column ? methods[1] : null })
                {
                    if (method != null) harmony.Patch(method, prefix: rewrites ? null : patch, transpiler: rewrites ? patch : null);
                }
                Assert.Equal(TerrainGenPatch.Mode.Off, TerrainGenPatch.ModeFor(world.Api));
                Assert.Contains(world.Log.Lines, l => l.Contains(mod)); // not for another reason
                Assert.True(TerrainGenPatch.Before(world.Game, world.Column(), 8000, 8000, false));
            }
            finally { harmony.UnpatchAll(mod); }
        }
    }

    [Fact]
    public void Only_changes_that_are_known_are_allowed()
    {
        var methods = code.Methods[..2];
        var harmony = new Harmony("someothermod");
        try
        {
            harmony.Patch(methods[0], new HarmonyMethod(typeof(TerrainGenTests), nameof(Nothing)));
            harmony.Patch(methods[1], new HarmonyMethod(typeof(TerrainGenTests), nameof(Nothing)));
            Assert.Equal("someothermod", Assert.Single(GameCode.OtherOwners(methods)));
            Assert.Equal("someothermod", Assert.Single(GameCode.OtherOwners(methods, (m, _) => m == methods[0])));
            Assert.Equal("someothermod", Assert.Single(GameCode.OtherOwners(methods, (_, owner) => owner == "terraprety")));
            Assert.Empty(GameCode.OtherOwners(methods, (_, owner) => owner == "someothermod"));
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    // Terra Prety

    static double[] Mixed(World world, float[] weights, System.Func<LandformVariant, double[]> of, int octaves)
    {
        var mixed = new double[octaves];
        for (int k = 0; k < octaves; k++) for (int i = 0; i < weights.Length; i++) if (weights[i] != 0f) mixed[k] += of(world.Landforms[i])[k] * (double)weights[i];
        return mixed;
    }

    static float Between(IntDataMap2D? map, int none, int inX, int inZ, float x, float z)
    {
        if (map == null) return none;
        float size = (float)map.InnerSize / RegionChunks;
        int left = (int)(inX * size), right = (int)(inX * size + size), up = (int)(inZ * size), bot = (int)(inZ * size + size);
        return GameMath.BiLerp(map.GetUnpaddedInt(left, up), map.GetUnpaddedInt(right, up), map.GetUnpaddedInt(left, bot), map.GetUnpaddedInt(right, bot), x, z);
    }

    static (double X, double Z) Moved(double x, double z, double least, double most)
    {
        double length = x * x + z * z;
        if (length <= least * least) return (0, 0);
        double part = (length - least * least) / length * (most * most / (most * most - least * least));
        double factor = part * part * ((most - least) / most);
        return (x * factor, z * factor);
    }

    /// <summary>All blocks of a column, worked out in the plainest way, with the game's own noise. What Terra Prety does differently is marked.</summary>
    static int[] Plainly(World world, int chunkX, int chunkZ, bool terraPrety)
    {
        var made = new int[world.Height * 1024];
        int height = world.Height, sea = TerraGenConfig.seaLevel, inX = chunkX % RegionChunks, inZ = chunkZ % RegionChunks;
        var region = world.Region;
        var noise = Get<NewNormalizedSimplexFractalNoise>(world.Game, "terrainNoise");
        SimplexNoise warpX = Get<SimplexNoise>(world.Game, "distort2dx"), warpZ = Get<SimplexNoise>(world.Game, "distort2dz");
        var upheavals = Get<NormalizedSimplexNoise>(world.Game, "geoUpheavalNoise");
        int octaves = noise.frequencies.Length;
        var landforms = new LerpedWeightedIndex2DMap(region.LandformMap.Data, region.LandformMap.Size, TerraGenConfig.landFormSmoothingRadius, region.LandformMap.TopLeftPadding, region.LandformMap.BottomRightPadding);
        float wide = region.LandformMap.InnerSize / RegionChunks, baseX = inX * wide, baseZ = inZ * wide;
        float[][] corners = [.. new[] { (0f, 0f), (wide, 0f), (0f, wide), (wide, wide) }.Select(c => landforms.WeightsAt(baseX + c.Item1, baseZ + c.Item2, new float[world.Landforms.Length]))];
        double[][] strong = [.. corners.Select(c => Mixed(world, c, l => l.TerrainOctaves, octaves))], limits = [.. corners.Select(c => Mixed(world, c, l => l.TerrainOctaveThresholds, octaves))];

        for (int z = 0; z < 32; z++)
        {
            for (int x = 0; x < 32; x++)
            {
                float partX = x * (1f / 32f), partZ = z * (1f / 32f);
                int blockX = chunkX * 32 + x, blockZ = chunkZ * 32 + z;
                var weights = landforms.WeightsAt(baseX + x * (wide * (1f / 32f)), baseZ + z * (wide * (1f / 32f)), new float[world.Landforms.Length]);
                double[] amplitudes = [.. Enumerable.Range(0, octaves).Select(k => GameMath.BiLerp(strong[0][k], strong[1][k], strong[2][k], strong[3][k], (double)partX, (double)partZ))];
                double[] thresholds = [.. Enumerable.Range(0, octaves).Select(k => GameMath.BiLerp(limits[0][k], limits[1][k], limits[2][k], limits[3][k], (double)partX, (double)partZ))];
                SimplexNoise.NoiseFairWarpVector(warpX, warpZ, blockX / 400.0, blockZ / 400.0, out double x2, out double z2);
                var (moveX, moveZ) = Moved(x2 * 4.0, z2 * 4.0, 40.0, 763.6753236814714);
                float strength = Between(region.UpheavelMap, 0, inX, inZ, partX, partZ);
                float ocean = Between(region.OceanMap, 0, inX, inZ, partX, partZ);

                float lower;
                int water;
                if (terraPrety)
                {
                    ocean *= (float)((height - 64) / 256) * 0.33333f;
                    lower = ocean + strength;
                    region.ModMaps.TryGetValue("TerraPretyCoastMap", out var coast);
                    water = (float)Math.Round(Between(coast, -1, inX, inZ, partX, partZ)) >= 1f ? SaltWater : Water;
                }
                else
                {
                    ocean *= (float)(height / 256) * 0.33333f;
                    var (farX, farZ) = Moved(x2 * 10.0, z2 * 10.0, 10.0, 1909.1883092036783);
                    lower = ocean + strength * Math.Min(0f, 0.5f - (float)upheavals.Noise((blockX + farX) / 400.0, (blockZ + farZ) / 400.0) * 0.9f);
                    water = ocean > 1f ? SaltWater : Water;
                }
                int onTop = water;
                if (water == Water)
                {
                    var climate = region.ClimateMap;
                    float size = (float)climate.InnerSize / RegionChunks;
                    int left = (int)(inX * size), right = (int)(inX * size + size), up = (int)(inZ * size), bot = (int)(inZ * size + size);
                    int temperature = GameMath.BiLerpRgbColor(partX, partZ, climate.GetUnpaddedInt(left, up), climate.GetUnpaddedInt(right, up), climate.GetUnpaddedInt(left, bot), climate.GetUnpaddedInt(right, bot)) >> 16 & 0xFF;
                    if (Climate.GetScaledAdjustedTemperatureFloat(temperature, 0) + (float)warpX.Noise(blockX, blockZ) / 20f < TerraGenConfig.WaterFreezingTempOnGen) onTop = Ice;
                }

                var column = noise.ForColumn(0.5 / TerraGenConfig.terrainNoiseVerticalScale, amplitudes, thresholds, blockX + moveX, blockZ + moveZ);
                int taper = (int)(height * 0.9f);
                float slide = lower - (int)Math.Floor(lower);
                bool open = false;
                made[z * 32 + x] = Mantle;
                for (int y = 1; y <= height - 2; y++)
                {
                    int on = GameMath.Clamp((int)Math.Floor(y + lower), 0, height - 2);
                    double threshold = 0;
                    for (int i = 0; i < weights.Length; i++)
                    {
                        if (weights[i] != 0f) threshold += weights[i] * GameMath.Lerp(world.Landforms[i].TerrainYThresholds[on], world.Landforms[i].TerrainYThresholds[on + 1], slide);
                    }
                    if (y > taper && lower < -2.0) threshold += ((double)y - taper) * GameMath.Clamp(0.0 - lower, (double)y - height, (double)y) / (40.0 * 255.0);
                    bool rock = !open && (threshold <= column.BoundMin || threshold < column.BoundMax && column.NoiseSign(y, 0.0 - NormalizedSimplexNoise.NoiseValueCurveInverse(threshold)) > 0.0);
                    open |= threshold > column.BoundMin && !(threshold < column.BoundMax);
                    made[(y * 32 + z) * 32 + x] = rock ? Rock : y == sea - 1 ? onTop : y < sea ? water : 0;
                }
            }
        }
        return made;
    }

    static void Same(int[] expected, IServerChunk[] chunks, string where)
    {
        for (int i = 0; i < expected.Length; i++)
        {
            if (chunks[i / 32768].Data[i % 32768] != expected[i]) Assert.Fail($"{where}: place {i} should be {expected[i]}, is {chunks[i / 32768].Data[i % 32768]}");
        }
        var map = chunks[0].MapChunk;
        int highest = 0;
        for (int i = 0; i < 1024; i++)
        {
            int rock = 0, any = 0;
            for (int y = 0; y < expected.Length / 1024; y++)
            {
                int block = expected[y * 1024 + i];
                if (block is Rock or Mantle) rock = y;
                if (block != 0) any = y;
            }
            Assert.Equal(rock, map.WorldGenTerrainHeightMap[i]);
            Assert.Equal(any, map.RainHeightMap[i]);
            highest = Math.Max(highest, any);
        }
        Assert.Equal(highest, map.YMax);
    }

    /// <summary>With the rules of the game the plain way has to give the game's land. Only then does it say anything about those of Terra Prety.</summary>
    [Theory]
    [InlineData(256, 2)]
    [InlineData(320, 3)]
    [InlineData(384, 4)]
    public void Land_with_the_rules_of_Terra_Prety_is_right(int height, int seed)
    {
        var random = new Random(seed);
        var region = Region((_, _) => random.Next(9));
        region.ClimateMap = Map(16, 1, (_, _) => random.Next(256) << 16);
        region.OceanMap = Map(16, 1, (_, _) => random.Next(2) * random.Next(120));
        region.UpheavelMap = Map(16, 1, (_, _) => random.Next(-60, 40));
        region.ModMaps["TerraPretyCoastMap"] = Map(16, 1, (_, _) => random.Next(3));
        var world = new World(height, seed, Landforms(random, 8), region);
        int fresh = 0, salty = 0, different = 0;
        for (int i = 0; i < 6; i++)
        {
            int x = 8000 + random.Next(64), z = 7950 + random.Next(64);
            var plain = Plainly(world, x, z, false);
            Same(plain, world.ByGame(x, z), "the plain way, by the rules of the game");
            var expected = Plainly(world, x, z, true);
            var ours = world.ByUs(x, z, terraPrety: true);
            Same(expected, ours, "by the rules of Terra Prety");
            fresh += Count(ours, Water);
            salty += Count(ours, SaltWater);
            if (!plain.AsSpan().SequenceEqual(expected)) different++;
        }
        Assert.True(fresh > 0 && salty > 0 && different > 0, $"{fresh} {salty} {different}");
    }

    [Fact]
    public void Without_a_coast_map_all_water_is_fresh()
    {
        var region = Region((_, _) => 0);
        region.OceanMap = Map(16, 1, (_, _) => 255);
        var world = new World(384, 1, [Only(false)], region);
        Assert.True(Count(world.ByGame(8000, 8000), SaltWater) > 0);
        foreach (var maps in new[] { new Dictionary<string, IntDataMap2D>(), null })
        {
            region.ModMaps = maps;
            var ours = world.ByUs(8000, 8000, terraPrety: true);
            Assert.Equal(0, Count(ours, SaltWater));
            Assert.True(Count(ours, Water) > 0);
        }
    }
}
