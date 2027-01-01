using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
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

/// <summary>Soil, sand, lake beds and grass are compared with what the game's own GenBlockLayers puts on the same land, down to how it is stored.</summary>
[Collection("config")]
public sealed class BlockLayersTests : IDisposable
{
    const int Height = 256, Sea = 110, RegionChunks = 16;
    const int Mantle = 3, Rock = 5, OtherRock = 6, Water = 11, SaltWater = 12, Ice = 13, BoilingWater = 14, SolidWater = 15;
    const int Snow = 20, Soil = 21, PoorSoil = 22, Sand = 23, Gravel = 24, Peat = 25, OtherSand = 26, Clay = 27, OceanFloor = 28, Beach = 29, OtherBeach = 30, OldSoil = 31;
    const int Grass = 40;

    static readonly MethodInfo generate = AccessTools.Method(typeof(GenBlockLayers), "OnChunkColumnGeneration");
    static readonly GameCode code = (GameCode)AccessTools.Field(typeof(BlockLayersPatch), "code").GetValue(null)!;

    // All of these are shared by the whole game.
    readonly MikeFixConfig configBefore = MF.Config;
    readonly int seaBefore = TerraGenConfig.seaLevel, climateSeaBefore = Climate.Sealevel;

    /// <summary>Off, so that "the game" is the game, whatever another test may have patched.</summary>
    public BlockLayersTests()
    {
        MF.Config = new MikeFixConfig { SpeedUpBlockLayers = false };
        TerraGenConfig.seaLevel = Climate.Sealevel = Sea;
    }

    public void Dispose()
    {
        MF.Config = configBefore;
        (TerraGenConfig.seaLevel, Climate.Sealevel) = (seaBefore, climateSeaBefore);
    }

    static T Make<T>(params (string Method, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, WorldGenTests.Fake>();
        foreach (var (method, value) in answers) ((WorldGenTests.Fake)(object)fake).Answers[method] = value;
        return fake;
    }

    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    static T Get<T>(object target, string field) => (T)AccessTools.Field(target.GetType(), field).GetValue(target)!;

    static IntDataMap2D Map(int padding, System.Func<int> value)
    {
        int size = RegionChunks + 2 * padding;
        return new IntDataMap2D { Data = [.. Enumerable.Range(0, size * size).Select(_ => value())], Size = size, TopLeftPadding = padding, BottomRightPadding = padding };
    }

    static Block[] Blocks()
    {
        var blocks = new Block[64];
        for (int i = 0; i < blocks.Length; i++)
        {
            var material = i switch
            {
                0 => EnumBlockMaterial.Air,
                Water or SaltWater or BoilingWater or SolidWater => EnumBlockMaterial.Water,
                Ice => EnumBlockMaterial.Ice,
                Snow => EnumBlockMaterial.Snow,
                Soil or PoorSoil or Peat or OldSoil => EnumBlockMaterial.Soil,
                Sand or OtherSand or Beach or OtherBeach => EnumBlockMaterial.Sand,
                Gravel or Clay or OceanFloor => EnumBlockMaterial.Gravel,
                >= Grass => EnumBlockMaterial.Plant,
                _ => EnumBlockMaterial.Stone,
            };
            blocks[i] = new Block { BlockId = i, BlockMaterial = material, Fertility = i switch { Soil => 95, Peat => 70, PoorSoil => 40, _ => 0 } };
        }
        return blocks;
    }

    static LakeBedLayerProperties Bed(params LakeBedBlockCodeByMin[] kinds) => new() { BlockCodeByMin = kinds };

    /// <summary>As the game reads it from its files: layers with one block, with one for each kind of rock, by climate and by biome.</summary>
    static BlockLayerConfig Config(bool byMin, bool byBiome) => new()
    {
        blockLayerTransitionSize = 0.4f,
        Blocklayers =
        [
            new() { BlockCode = new AssetLocation("snow"), BlockId = Snow, MaxTemp = -12, Thickness = 2 },
            new() { Biome = 2, BlockCodeByBiome = [new() { Biome = 2, BlockId = Peat }], Thickness = 3 },
            new() { BlockCode = new AssetLocation("soil"), BlockId = Soil, MinRain = 0.35f, MinTemp = -5, MinFertility = 0.1f },
            new() { BlockCodeByMin = [new() { BlockId = PoorSoil, MinRain = 0.3f }, new() { BlockId = Sand, BlockIdMapping = new() { [Rock] = Sand, [OtherRock] = OtherSand } }], Thickness = 3 },
            new() { BlockCode = new AssetLocation("gravel"), BlockId = Gravel, Thickness = 6, MaxY = 0.8f },
        ],
        LakeBedLayer = Bed(new LakeBedBlockCodeByMin { BlockId = Clay, MinTemp = 5f, MinRain = 0.4f }, new LakeBedBlockCodeByMin { BlockId = Gravel, MinTemp = -10f, MaxY = 0.42f }),
        OceanBedLayer = Bed(new LakeBedBlockCodeByMin { BlockId = OceanFloor, MinTemp = -15f, BlockIdMapping = new() { [Rock] = OceanFloor, [OtherRock] = OtherSand } }),
        BeachLayer = new() { BlockId = Beach, BlockIdMapping = new() { [Rock] = Beach, [OtherRock] = OtherBeach } },
        Tallgrass = new()
        {
            RndWeight = 1f, PerlinWeight = 0.8f,
            BlockCodeByMin = !byMin ? null :
            [
                new() { BlockId = Grass, MinTemp = 10, MinRain = 0.5f, MaxForest = 0.4f }, new() { BlockId = Grass + 1, MinTemp = 0, MinRain = 0.3f, MaxForest = 0.7f },
                new() { BlockId = 0, MinTemp = 0, MinRain = 0.2f, MaxForest = 0.8f }, new() { BlockId = Grass + 2, MinTemp = -20, MaxForest = 1f },
            ],
            BlockCodeByBiome = !byBiome ? null : [new() { Biome = 1, BlockId = Grass + 3 }, new() { Biome = 2, BlockId = Grass + 4 }, new() { Biome = 1, BlockId = Grass + 5 }],
        },
    };

    /// <summary>What the land is like before this step.</summary>
    sealed class Land
    {
        /// <summary>Up to where there is rock, by x and z.</summary>
        public System.Func<int, int, int> Ground = (_, _) => 120;
        public (int From, int To) Temperature = (120, 200), Rain = (60, 200), Forest = (0, 256), Beaches = (0, 256);
        /// <summary>The block at a place, by x, y, z and the height of the ground. Null for rock below the ground and air above.</summary>
        public System.Func<int, int, int, int, int?> Special = (_, _, _, _) => null;
        /// <summary>What lies between the ground and the level of the sea, by x, y and z.</summary>
        public System.Func<int, int, int, int> Fluid = (_, _, _) => Water;
        public bool Biomes, GrassByMin = true, GrassByBiome;
    }

    sealed class World
    {
        public readonly GenBlockLayers Game = new();
        public readonly ICoreServerAPI Api;
        public readonly ServerMapRegion Region;
        public readonly TerrainGenTests.Log Log;
        readonly Land land;
        readonly ChunkDataPool pool = new(32, (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain)));

        public World(Land land, int seed)
        {
            this.land = land;
            var random = new Random(seed);
            int Between((int From, int To) range) => random.Next(range.From, range.To);
            Region = ServerMapRegion.CreateNew();
            Region.ClimateMap = Map(3, () => Between(land.Temperature) << 16 | Between(land.Rain) << 8 | random.Next(256));
            Region.ForestMap = Map(1, () => Between(land.Forest));
            Region.BeachMap = Map(1, () => Between(land.Beaches));
            Region.BiomeMap = null;
            if (land.Biomes)
            {
                Region.BiomeMap = Map(1, () => 0);
                // So that there is each of them among the chunks that are compared.
                for (int i = 0; i < RegionChunks * RegionChunks; i++) Region.BiomeMap.SetUnpaddedInt(i % RegionChunks, i / RegionChunks, (i % RegionChunks + 2 * (i / RegionChunks)) % 4);
            }

            var log = DispatchProxy.Create<ILogger, TerrainGenTests.Log>();
            Log = (TerrainGenTests.Log)(object)log;
            Api = Make<ICoreServerAPI>(("get_Logger", log), ("get_World", Make<IServerWorldAccessor>(("get_Blocks", Blocks()))),
                ("get_WorldManager", Make<IWorldManagerAPI>(("get_MapSizeY", Height), ("get_RegionSize", RegionChunks * 32), ("get_Seed", seed), ("get_SeedWorldgen", seed))));
            Set(Game, "api", Api);
            Set(Game, "mapheight", Height);
            Set(Game, "boilingWaterBlockId", BoilingWater);
            Game.gcfg = new GlobalConfig { mantleBlockId = Mantle, defaultRockId = Rock, waterBlockId = Water, saltWaterBlockId = SaltWater, lakeIceBlockId = Ice, boilingWaterBlockId = BoilingWater };
            Game.blockLayerConfig = Config(land.GrassByMin, land.GrassByBiome);
            Game.distort2dx = new SimplexNoise([14.0, 9.0, 6.0, 3.0], [0.01, 0.02, 0.04, 0.08], seed + 20980);
            Game.distort2dz = new SimplexNoise([14.0, 9.0, 6.0, 3.0], [0.01, 0.02, 0.04, 0.08], seed + 20981);
            StartAnew(seed);
        }

        /// <summary>As in InitWorldGen.</summary>
        public void StartAnew(int seed)
        {
            var rnd = new LCGRandom(seed);
            Set(Game, "rnd", rnd);
            Set(Game, "grassDensity", new ClampedSimplexNoise([4.0], [0.5], rnd.NextInt()));
            Set(Game, "grassHeight", new ClampedSimplexNoise([1.5], [0.5], rnd.NextInt()));
        }

        public IServerChunk[] Column()
        {
            var map = new ServerMapChunk { MapRegion = Region, RainHeightMap = new ushort[1024], WorldGenTerrainHeightMap = new ushort[1024], TopRockIdMap = new int[1024] };
            var chunks = new IServerChunk[Height / 32];
            for (int cy = 0; cy < chunks.Length; cy++)
            {
                var chunk = ServerChunk.CreateNew(pool);
                chunk.serverMapChunk = map;
                chunks[cy] = chunk;
            }
            for (int z = 0; z < 32; z++)
            {
                for (int x = 0; x < 32; x++)
                {
                    int ground = land.Ground(x, z);
                    map.WorldGenTerrainHeightMap[z * 32 + x] = (ushort)ground;
                    map.RainHeightMap[z * 32 + x] = (ushort)Math.Max(ground, Sea - 1);
                    for (int y = 0; y <= Math.Max(ground, Sea - 1); y++)
                    {
                        int at = (y % 32 * 32 + z) * 32 + x;
                        int id = land.Special(x, y, z, ground) ?? (y == 0 ? Mantle : y > ground ? 0 : (x / 7 + z / 9) % 2 == 0 ? Rock : OtherRock);
                        if (id != 0) Data(chunks[y / 32]).SetBlockUnsafe(at, id);
                        else if (y > ground && land.Fluid(x, y, z) is not 0 and var fluid) Data(chunks[y / 32]).SetFluid(at, fluid);
                    }
                }
            }
            return chunks;
        }

        public void ByGame(IServerChunk[] chunks, int chunkX, int chunkZ) => generate.Invoke(Game, [Request(chunks, chunkX, chunkZ)]);

        /// <summary>What this step leaves behind besides the land.</summary>
        (long Seed, long PlaceSeed, string Layers, string UnderWater) State() => (Rnd.currentSeed, Rnd.mapGenSeed,string.Join(" ", Get<List<int>>(Game, "BlockLayersIds")), string.Join(" ", Game.layersUnderWater));

        public LCGRandom Rnd =>Get<LCGRandom>(Game, "rnd");

        /// <summary>Compares one column, and notes what is in it.</summary>
        public void Compare(int chunkX, int chunkZ, bool terraPrety = false)
        {
            IServerChunk[] before = Column(), game = Column(), ours = Column();
            ByGame(game, chunkX, chunkZ);
            var state = State();
            Assert.True(BlockLayersPatch.Generate(Game, Api, ours, chunkX, chunkZ, terraPrety));
            Assert.Equal(state, State());
            for (int cy = 0; cy < game.Length; cy++)
            {
                for (int i = 0; i < 32768; i++)
                {
                    int id = Data(game[cy]).GetSolidBlock(i), old = Data(before[cy]).GetSolidBlock(i);
                    if (id == old) continue;
                    Placed[id] = Placed.GetValueOrDefault(id) + 1;
                    if (old == 0 && id is Rock or OtherRock) Raised++;
                }
            }
            NoRoomForWater += game.Zip(ours).Count(pair => Data(pair.First).fluidsLayer != null && Data(pair.Second).fluidsLayer == null);
            Same(game, ours, $"{chunkX}, {chunkZ}");
        }

        /// <summary>How many blocks of each kind this step has placed so far.</summary>
        public readonly Dictionary<int, int> Placed = [];
        public int Raised;
        /// <summary>Chunks in which the game has made room for water, though there is none.</summary>
        public int NoRoomForWater;

        public void HasPlaced(params int[] ids) => Assert.All(ids, id => Assert.True(Placed.GetValueOrDefault(id) > 0, $"no block {id}: {string.Join(", ", Placed)}"));
    }

    static IChunkColumnGenerateRequest Request(IServerChunk[] chunks, int chunkX, int chunkZ) => Make<IChunkColumnGenerateRequest>(("get_Chunks", chunks), ("get_ChunkX", chunkX), ("get_ChunkZ", chunkZ));

    static ChunkData Data(IServerChunk chunk) => (ChunkData)chunk.Data;

    static bool HasRoom(ChunkDataLayer? layer) => layer is { palette: not null } && PackedLayer.Bits(layer) > 0;

    /// <summary>A layer that was made but never got a block counts as none: it is saved as nothing, too.</summary>
    internal static void SameLayer(ChunkDataLayer? game, ChunkDataLayer? ours, string where)
    {
        Assert.True(HasRoom(game) == HasRoom(ours), $"{where}: {(HasRoom(game) ? "only the game" : "only we")} made some");
        if (!HasRoom(game)) return;
        Assert.Equal(ChunkDataLayer.Compress(game, new int[15 * 1024]), ChunkDataLayer.Compress(ours, new int[15 * 1024]));
        TerrainGenTests.Same(game, ours, where);
    }

    static void Same(IServerChunk[] game, IServerChunk[] ours, string where)
    {
        var (map, ourMap) = (game[0].MapChunk, ours[0].MapChunk);
        Assert.Equal(map.RainHeightMap, ourMap.RainHeightMap);
        Assert.Equal(map.WorldGenTerrainHeightMap, ourMap.WorldGenTerrainHeightMap);
        Assert.Equal(map.TopRockIdMap, ourMap.TopRockIdMap);
        for (int y = 0; y < game.Length; y++)
        {
            SameLayer(Data(game[y]).blocksLayer, Data(ours[y]).blocksLayer, $"{where}: blocks of chunk {y}");
            SameLayer(Data(game[y]).fluidsLayer, Data(ours[y]).fluidsLayer, $"{where}: fluids of chunk {y}");
        }
    }

    /// <summary>Hills around a height.</summary>
    static System.Func<int, int, int> Hills(int middle, double wide) => (x, z) => middle + (int)(wide * (Math.Sin(x * 0.31) + Math.Cos(z * 0.23)) / 2);

    static World CompareSome(Land land, int seed, bool terraPrety = false)
    {
        var world = new World(land, seed);
        // All corners of a region are among them.
        foreach (var (x, z) in new[] { (0, 0), (15, 15), (0, 15), (15, 0), (7, 4), (8, 11) }) world.Compare(8000 + x, 7984 + z, terraPrety);
        return world;
    }

    // The land

    static Land Coast(bool dry) => new() { Ground = Hills(Sea - 8, 22), Rain = dry ? (0, 40) : (150, 256) };

    [Theory]
    [InlineData(1)]
    [InlineData(77)]
    public void Dry_coasts_are_the_same(int seed)
    {
        var world = CompareSome(Coast(dry: true), seed);
        Assert.True(world.Raised > 1000, $"{world.Raised}");
        world.HasPlaced(Sand, OtherSand, Gravel);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(78)]
    public void Wet_coasts_are_the_same(int seed)
    {
        var world = CompareSome(Coast(dry: false), seed);
        Assert.Equal(0, world.Raised);
        world.HasPlaced(Soil, Clay);
    }

    [Fact]
    public void Beaches_are_the_same()
    {
        // Right below the level of the sea, with and without water in it.
        var world = CompareSome(new() { Ground = (x, z) => Sea - 1 - (x + z) % 3 / 2, Beaches = (60, 256), Special = (x, y, z, ground) => y == Sea - 1 && x % 5 == 0 && ground < y ? SolidWater : null }, 3);
        world.HasPlaced(Beach, OtherBeach);
    }

    [Fact]
    public void Lakes_with_ice_and_boiling_water_are_the_same()
    {
        var land = new Land { Ground = Hills(Sea - 6, 14), Temperature = (0, 60), Fluid = (x, y, _) => y == Sea - 1 && x < 20 ? Ice : x > 28 ? BoilingWater : Water };
        CompareSome(land, 4).HasPlaced(Snow, Gravel);
    }

    [Fact]
    public void Oceans_are_the_same()
    {
        var world = CompareSome(new() { Ground = Hills(Sea - 55, 30), Temperature = (20, 220), Rain = (90, 256), Fluid = (_, _, _) => SaltWater }, 5);
        world.HasPlaced(OceanFloor, OtherSand);
    }

    /// <summary>The game goes down through the caves in them without a result.</summary>
    [Theory]
    [InlineData(6, 180)]
    [InlineData(7, 192)]
    public void Mountains_with_caves_and_overhangs_are_the_same(int seed, int middle)
    {
        var world = CompareSome(new()
        {
            Ground = Hills(middle, 60),
            Special = (x, y, z, ground) => ground - y is >= 1 and <= 3 && (x + z) % 5 == 0 || ground - y is >= 12 and <= 30 && x % 3 != 0 || ground - y is 6 or 7 && z % 4 == 0 ? 0 : null,
        }, seed);
        Assert.True(world.Placed.Values.Sum() > 1000);
        Assert.True(world.NoRoomForWater > 0);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    public void Grass_is_the_same(bool byMin, bool byBiome, bool biomes)
    {
        var world = CompareSome(new() { Ground = Hills(Sea + 16, 14), Temperature = (120, 190), Rain = (120, 256), Forest = (0, 120), GrassByMin = byMin, GrassByBiome = byBiome, Biomes = biomes }, 8);
        world.HasPlaced(Soil);
        if (biomes) world.HasPlaced(Peat);
        if (byMin) world.HasPlaced(Grass + 1, Grass + 2);
        if (byBiome && biomes) world.HasPlaced(Grass + 4, Grass + 5);
    }

    [Fact]
    public void Frozen_land_is_the_same() => CompareSome(new() { Ground = Hills(Sea + 10, 40), Temperature = (0, 14) }, 9).HasPlaced(Snow, Gravel);

    [Fact]
    public void Land_up_to_the_top_of_the_world_is_the_same()
    {
        var land = new Land { Ground = (x, z) => Height - 1 - (x + z) % 7 };
        CompareSome(land, 10);
        // Where the world ends lower, the columns that reach above it are left out.
        var world = new World(land, 10);
        Set(world.Game, "mapheight", Height - 4);
        world.Compare(8001, 8002);
        Assert.NotEmpty(world.Placed);
    }

    /// <summary>Only rock, and water that is stored as a block, get layers.</summary>
    [Fact]
    public void Land_that_already_has_soil_is_the_same()
    {
        var world = CompareSome(new() { Ground = Hills(Sea + 1, 10), Special = (x, y, z, ground) => y == ground ? (x % 4) switch { 0 => OldSoil, 1 => SolidWater, 2 => 0, _ => null } : null }, 11);
        Assert.NotEmpty(world.Placed);
    }

    [Fact]
    public void All_kinds_of_land_at_random_are_the_same()
    {
        for (int seed = 100; seed < 110; seed++)
        {
            var random = new Random(seed);
            int middle = random.Next(40, 200), wide = random.Next(10, 70);
            var land = new Land
            {
                Ground = Hills(middle, wide / 2.0), Temperature = (0, 256), Rain = (0, 256), Biomes = seed % 2 == 0, GrassByBiome = seed % 3 == 0,
                Fluid = (x, y, z) => (x / 8 + z / 8) % 3 switch { 0 => SaltWater, 1 => Water, _ => y == Sea - 1 ? Ice : Water },
                Special = (x, y, z, ground) => y > 0 && (x * 7 + y * 13 + z * 5) % 23 == 0 && y <= ground ? 0 : null,
            };
            var world = new World(land, seed);
            for (int i = 0; i < 3; i++) world.Compare(random.Next(16000), random.Next(16000));
        }
    }

    [Fact]
    public void Another_start_of_the_world_changes_the_grass()
    {
        var world = CompareSome(new() { Ground = Hills(Sea + 16, 14), Temperature = (120, 190), Rain = (120, 256), Forest = (0, 120) }, 12);
        world.StartAnew(4321);
        world.Compare(8000, 8000);
    }

    // Terra Prety

    /// <summary>The same change that Terra Prety makes: the bottom of the sea isn't raised.</summary>
    static IEnumerable<CodeInstruction> WithoutRaising(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Ldc_R4 && instruction.operand is 40f) instruction.operand = 0f;
            yield return instruction;
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void Land_with_Terra_Prety_is_the_same(int seed, bool dry)
    {
        var harmony = new Harmony("mikefix-tests-layers");
        try
        {
            harmony.Patch(generate, transpiler: new HarmonyMethod(typeof(BlockLayersTests), nameof(WithoutRaising)));
            var world = CompareSome(Coast(dry), seed, terraPrety: true);
            Assert.Equal(0, world.Raised);
            Assert.NotEmpty(world.Placed);
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    static void Nothing() { }

    /// <summary>Another version of Terra Prety may do something else there, even if it looks alike.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unknown_Terra_Prety_is_left_alone(bool rewrites)
    {
        MF.Config = new MikeFixConfig { SpeedUpBlockLayers = true };
        var world = new World(Coast(dry: true), 1);
        var chunks = world.Column();
        var harmony = new Harmony("terraprety");
        try
        {
            if (rewrites) harmony.Patch(generate, transpiler: new HarmonyMethod(typeof(BlockLayersTests), nameof(WithoutRaising)));
            else harmony.Patch(generate, prefix: new HarmonyMethod(typeof(BlockLayersTests), nameof(Nothing)));
            Assert.Equal(BlockLayersPatch.Mode.None, BlockLayersPatch.ModeFor(world.Api));
            Assert.Contains(world.Log.Lines, l => l.Contains("terraprety")); // not for another reason
            Assert.True(BlockLayersPatch.Before(world.Game, Request(chunks, 8000, 8000)));
            IsUntouched(world, chunks);
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    // Stepping aside

    static void KnowsTheGame() => Assert.All(code.Methods, m => Assert.True(KnownCode.Knows(m), KnownCode.Name(m)));

    static void IsUntouched(World world, IServerChunk[] chunks) => Same(world.Column(), chunks, "untouched");

    /// <summary>The whole way, as the game calls it for a new column.</summary>
    [Fact]
    public void Patched_generation_makes_the_same_land()
    {
        KnowsTheGame();
        var world = new World(Coast(dry: true), 1);
        var harmony = new Harmony("mikefix-tests-layers");
        try
        {
            BlockLayersPatch.Apply(harmony);
            foreach (bool on in new[] { true, false })
            {
                IServerChunk[] game = world.Column(), ours = world.Column();
                MF.Config = new MikeFixConfig { SpeedUpBlockLayers = false };
                world.ByGame(game, 8003, 8004);
                MF.Config = new MikeFixConfig { SpeedUpBlockLayers = on };
                world.ByGame(ours, 8003, 8004);
                Same(game, ours, on ? "patched" : "switched off");
            }
            Assert.Equal(BlockLayersPatch.Mode.Game, BlockLayersPatch.ModeFor(world.Api));
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    [Fact]
    public void Switched_off_the_game_does_it()
    {
        KnowsTheGame();
        var world = new World(Coast(dry: true), 1);
        var chunks = world.Column();
        Assert.True(BlockLayersPatch.Before(world.Game, Request(chunks, 8000, 8000)));
        Assert.All(chunks[0].MapChunk.TopRockIdMap, id => Assert.Equal(0, id));
        MF.Config = new MikeFixConfig { SpeedUpBlockLayers = true };
        Assert.False(BlockLayersPatch.Before(world.Game, Request(chunks, 8000, 8000))); // only now it is ours
        Assert.Contains(chunks[0].MapChunk.TopRockIdMap, id => id != 0);
    }

    [Theory]
    [InlineData("OnChunkColumnGeneration")]
    [InlineData("RandomlyAdjustPosition")]
    [InlineData("PutLayers")]
    [InlineData("GenBeach")]
    [InlineData("PlaceTallGrass")]
    [InlineData("LoadBlockLayers")]
    public void Changes_by_another_mod_are_left_alone(string method)
    {
        MF.Config = new MikeFixConfig { SpeedUpBlockLayers = true };
        var world = new World(Coast(dry: true), 1);
        var chunks = world.Column();
        var harmony = new Harmony("someothermod");
        try
        {
            harmony.Patch(code.Methods.Single(m => m.Name == method), prefix: new HarmonyMethod(typeof(BlockLayersTests), nameof(Nothing)));
            Assert.True(BlockLayersPatch.Before(world.Game, Request(chunks, 8000, 8000)));
            Assert.Contains(world.Log.Lines, l => l.Contains("someothermod")); // not for another reason
            IsUntouched(world, chunks);
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    sealed class OtherNoise() : SimplexNoise([1.0], [0.01], 5);

    sealed class OtherLayers : GenBlockLayers;

    /// <summary>Nothing may be changed then, and no random number drawn, as the game does the whole column after that.</summary>
    [Fact]
    public void Land_that_is_not_as_in_the_game_is_left_to_it()
    {
        static void IsLeft(System.Action<World, IServerChunk[]> change)
        {
            var world = new World(Coast(dry: true), 1);
            var chunks = world.Column();
            change(world, chunks);
            LCGRandom? rnd = world.Rnd;
            long? before = rnd?.currentSeed;
            Assert.False(BlockLayersPatch.Generate(world.Game, world.Api, chunks, 8000, 8000, false));
            Assert.Equal(before, rnd?.currentSeed);
            Assert.All((chunks[0].MapChunk as ServerMapChunk)?.TopRockIdMap ?? [], id => Assert.Equal(0, id));
        }

        IsLeft((world, _) => world.Game.distort2dx = new OtherNoise());
        IsLeft((world, _) => world.Game.distort2dz = null);
        IsLeft((world, _) => world.Game.blockLayerConfig = null);
        IsLeft((world, _) => world.Game.gcfg = null);
        IsLeft((world, _) => Set(world.Game, "rnd", null));
        IsLeft((world, _) => Set(world.Game, "grassDensity", null));
        IsLeft((world, _) => Set(world.Game, "mapheight", Height + 1));
        IsLeft((world, _) => world.Region.BeachMap = null);
        IsLeft((world, _) => world.Region.ClimateMap = null);
        IsLeft((world, _) => world.Region.ForestMap = null);
        IsLeft((_, chunks) => ((ServerMapChunk)chunks[0].MapChunk).RainHeightMap = null);
        IsLeft((_, chunks) => ((ServerMapChunk)chunks[0].MapChunk).TopRockIdMap = null);
        IsLeft((_, chunks) => chunks[0].MapChunk.WorldGenTerrainHeightMap[1023] = Height); // higher than the world
        IsLeft((_, chunks) => chunks[^1] = Make<IServerChunk>());

        var some = new World(Coast(dry: true), 1);
        Assert.False(BlockLayersPatch.Generate(some.Game, some.Api, [], 8000, 8000, false));
        MF.Config = new MikeFixConfig { SpeedUpBlockLayers = true };
        var other = new OtherLayers();
        Set(other, "api", some.Api);
        Assert.True(BlockLayersPatch.Before(other, Request(some.Column(), 8000, 8000)));
    }
}
