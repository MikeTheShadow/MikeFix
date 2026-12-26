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

/// <summary>Everything here is compared with the game's own generators.</summary>
[Collection("config")]
public class WorldGenTests
{
    public class Fake : DispatchProxy
    {
        public readonly Dictionary<string, object?> Answers = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            Answers.TryGetValue(method!.Name, out var answer) ? answer
            : method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    static T Make<T>(params (string Method, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, Fake>();
        foreach (var (method, value) in answers) ((Fake)(object)fake).Answers[method] = value;
        return fake;
    }

    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    static ICoreServerAPI Api() => Make<ICoreServerAPI>(("get_WorldManager", Make<IWorldManagerAPI>(("get_MapSizeY", 256), ("get_RegionSize", 512))),
        ("get_Logger", Make<ILogger>()));

    // Caves

    static bool dug;
    static bool Dug(ref bool __result) { dug = true; return __result = false; }

    static GenCaves Caves(int seed)
    {
        var caves = (GenCaves)RuntimeHelpers.GetUninitializedObject(typeof(GenCaves));
        Set(caves, "api", Api());
        Set(caves, "worldheight", 256);
        Set(caves, "chunkRand", new LCGRandom(seed));
        Set(caves, "caveRand", new LCGRandom(seed + 123128));
        Set(caves, "worldgenBlockAccessor", Make<IWorldGenBlockAccessor>());
        return caves;
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(-77, 16000, 15990)]
    public void Every_cave_the_game_digs_is_known_to_come_near(int seed, int fromX, int fromZ)
    {
        var harmony = new Harmony("mikefix-tests-caves");
        harmony.Patch(AccessTools.Method(typeof(GenCaves), "SetBlocks"), new HarmonyMethod(typeof(WorldGenTests), nameof(Dug)));
        int digs = 0, extra = 0;
        try
        {
            var caves = Caves(seed);
            var rand = (LCGRandom)AccessTools.Field(typeof(GenCaves), "chunkRand").GetValue(caves)!;
            var chunks = new[] { Make<IServerChunk>(("get_MapChunk", Make<IMapChunk>())) };
            var walk = new CaveWalk();
            for (int x = fromX; x < fromX + 24; x++)
            {
                for (int z = fromZ; z < fromZ + 24; z++)
                {
                    rand.InitPositionSeed(x, z);
                    var near = walk.From(rand, 256, x, z);
                    for (int dx = -5; dx <= 5; dx++)
                    {
                        for (int dz = -5; dz <= 5; dz++)
                        {
                            rand.InitPositionSeed(x, z);
                            dug = false;
                            caves.GeneratePartial(chunks, x + dx, z + dz, -dx, -dz);
                            if (dug) digs++;
                            if (dug) Assert.True(CaveWalk.Contains(near, dx, dz), $"cave from {x}, {z} missing {dx}, {dz} away");
                            else if (CaveWalk.Contains(near, dx, dz)) extra++;
                        }
                    }
                }
            }
        }
        finally { harmony.UnpatchAll(harmony.Id); }
        Assert.True(digs > 1000, $"only {digs} columns with caves");
        Assert.True(extra < digs / 5, $"{extra} columns too many for {digs}");
    }

    // Ore

    /// <summary>Notes what it is asked for, as a mod's own generator might.</summary>
    class Noting(LCGRandom rand, List<string> notes, string name) : DepositGeneratorBase(null, null, rand, null)
    {
        public override void GenDeposit(IBlockAccessor blockAccessor, IServerChunk[] chunks, int x, int z, BlockPos pos, ref Dictionary<BlockPos, DepositVariant> children) =>
            notes.Add($"{name} {x} {z} {pos} {DepositRand.NextInt()}");
        public override float GetMaxRadius() => 0;
        public override void GetPropickReading(BlockPos pos, int oreDist, int[] blockColumn, out double ppt, out double totalFactor) => ppt = totalFactor = 0;
        public override void GetYMinMax(BlockPos pos, out double miny, out double maxy) => miny = maxy = 0;
    }

    static T Generator<T>(LCGRandom rand, NatFloat radius) where T : DepositGeneratorBase
    {
        var generator = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        generator.DepositRand = rand;
        Set(generator, "Radius", radius);
        return generator;
    }

    /// <summary>There are no chunks, so the game's generator fails as soon as it goes on to place something.</summary>
    static bool Places(DepositGeneratorBase generator, LCGRandom rand, int seed, int fromX, int fromZ, int x, int z, int chunkX, int chunkZ)
    {
        rand.SetWorldSeed(seed);
        rand.InitPositionSeed(fromX, fromZ);
        var children = new Dictionary<BlockPos, DepositVariant>();
        try
        {
            generator.GenDeposit(null, null, chunkX, chunkZ, new BlockPos(fromX * 32 + x, -99, fromZ * 32 + z, 0), ref children);
            return false;
        }
        catch (NullReferenceException) { return true; }
    }

    [Theory]
    [InlineData(typeof(AnywhereDiscGenerator))]
    [InlineData(typeof(FollowSurfaceDiscGenerator))]
    [InlineData(typeof(FollowSurfaceBelowDiscGenerator))]
    [InlineData(typeof(FollowSealevelDiscGenerator))]
    [InlineData(typeof(AlluvialDepositGenerator))]
    public void Veins_reach_exactly_the_columns_the_game_places_them_in(Type type)
    {
        var rolls = new Random(5);
        var rand = new LCGRandom(1);
        var make = AccessTools.Method(typeof(WorldGenTests), nameof(Generator)).MakeGenericMethod(type);
        NatFloat[] sizes = [NatFloat.createUniform(10, 5), NatFloat.createGauss(40, 40), NatFloat.createInvexp(0, 30), NatFloat.createUniform(0, 3)];
        var generators = sizes.Select(s => (DepositGeneratorBase)make.Invoke(null, [rand, s])!).ToArray();
        var veins = new OreVeinsPatch.Veins();
        int placed = 0;
        for (int i = 0; i < 40_000; i++)
        {
            var generator = generators[i % generators.Length];
            int fromX = rolls.Next(0, 2000), fromZ = rolls.Next(0, 2000), x = rolls.Next(32), z = rolls.Next(32), seed = rolls.Next(10_000_000);
            int chunkX = fromX + rolls.Next(-3, 4), chunkZ = fromZ + rolls.Next(-3, 4);
            bool places = Places(generator, rand, seed, fromX, fromZ, x, z, chunkX, chunkZ);
            bool reaches = veins.Size(generator, seed, fromX, fromZ) is var (radiusX, radiusZ)
                && new OreVeinsPatch.Vein(0, (byte)x, (byte)z, seed, radiusX, radiusZ).Reaches(fromX, fromZ, chunkX, chunkZ);
            Assert.Equal(places, reaches);
            if (places) placed++;
        }
        Assert.InRange(placed, 1000, 39_000);
    }

    [Fact]
    public void Generators_of_mods_and_changing_sizes_are_always_asked()
    {
        var veins = new OreVeinsPatch.Veins();
        var always = (OreVeinsPatch.Vein.Anywhere, OreVeinsPatch.Vein.Anywhere);
        Assert.Equal(always, veins.Size(new Noting(new(1), [], ""), 1, 2, 3));
        Assert.Equal(always, veins.Size(null, 1, 2, 3));
        Assert.Equal(always, veins.Size(Generator<AnywhereDiscGenerator>(new(1), new NatFloat(10, 5, EnumDistribution.DIRAC)), 1, 2, 3));
        Assert.True(new OreVeinsPatch.Vein(0, 0, 0, 1, -1, -1).Reaches(0, 0, 50, 50));
    }

    [Fact]
    public void Generators_are_called_in_the_same_order_with_the_same_random_numbers()
    {
        var before = MF.Config;
        var harmony = new Harmony("mikefix-tests-ore");
        try
        {
            List<string> Run(bool ours)
            {
                MF.Config = new MikeFixConfig { RememberOreVeins = ours };
                var notes = new List<string>();
                var depositRand = new LCGRandom(9);
                var deposits = Enumerable.Range(0, 30).Select(i => new DepositVariant
                {
                    Code = "d" + i, TriesPerChunk = i * 0.37f, ScaleWithWorldheight = i % 2 == 0, GeneratorInst = new Noting(depositRand, notes, "d" + i),
                }).ToArray();
                var ore = (GenDeposits)RuntimeHelpers.GetUninitializedObject(typeof(GenDeposits));
                var rand = new LCGRandom(77);
                var children = new Dictionary<BlockPos, DepositVariant>();
                (ore.Deposits, ore.depositRand) = (deposits, depositRand);
                Set(ore, "api", Api());
                Set(ore, "chunkRand", rand);
                Set(ore, "tmpPos", new BlockPos(0));
                Set(ore, "chanceMultiplier", 0.9f);
                Set(ore, "subDepositsToPlace", children);
                for (int x = 500; x < 506; x++)
                {
                    for (int dx = -3; dx <= 3; dx++)
                    {
                        rand.InitPositionSeed(x + dx, 400);
                        ore.GeneratePartial(null, x, 400, dx, 0);
                        notes.Add("after " + rand.currentSeed);
                    }
                }
                return notes;
            }

            var game = Run(false);
            OreVeinsPatch.Apply(harmony);
            AssertIsOn(typeof(OreVeinsPatch));
            Assert.Equal(game, Run(true));
            Assert.True(game.Count > 1000);
        }
        finally
        {
            MF.Config = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    /// <summary>Otherwise the feature leaves everything to the game, and a test would compare the game with itself.</summary>
    static void AssertIsOn(Type feature)
    {
        var code = AccessTools.Field(feature, "code").GetValue(null);
        var methods = code is GameCode all ? all.Methods : ((GameMethod)code!).Methods;
        Assert.NotEmpty(methods);
        Assert.Empty(GameCode.OtherOwners(methods));
        Assert.All(methods, m => Assert.True(KnownCode.Knows(m), KnownCode.Name(m)));
    }

    /// <summary>All that is needed of a generator to place one kind of ore anywhere.</summary>
    static AnywhereDiscGenerator Placer(LCGRandom rand, NormalizedSimplexNoise noise)
    {
        var generator = Generator<AnywhereDiscGenerator>(rand, NatFloat.createUniform(14, 12));
        var ore = new Block { BlockId = 2 };
        Set(generator, "Api", Api());
        Set(generator, "DistortNoiseGen", noise);
        Set(generator, "variant", new DepositVariant());
        Set(generator, "Thickness", NatFloat.createUniform(3, 2));
        Set(generator, "YPosRel", NatFloat.createUniform(60, 40));
        Set(generator, "regionChunkSize", 16);
        Set(generator, "PlaceBlock", new DepositBlock());
        Set(generator, "GenSurfaceBlockChance", 1f);
        Set(generator, "MaxYRoughness", 999);
        Set(generator, "worldheight", 128);
        Set(generator, "targetPos", new BlockPos(0));
        Set(generator, "placeBlockByInBlockId", new Dictionary<int, ResolvedDepositBlock> { [1] = new() { Blocks = [ore] } });
        return generator;
    }

    [Fact]
    public void Veins_have_the_same_outline()
    {
        var before = MF.Config;
        var harmony = new Harmony("mikefix-tests-noise");
        var noise = NormalizedSimplexNoise.FromDefaultOctaves(3, 0.1f, 0.9f, 1);
        int[][] Run(bool ours)
        {
            MF.Config = new MikeFixConfig { RememberOreVeins = ours };
            var rand = new LCGRandom(3);
            var generator = Placer(rand, noise);
            var rolls = new Random(8);
            var made = new List<int[]>();
            for (int column = 0; column < 6; column++)
            {
                var chunks = Stone(out var stored);
                int chunkX = 15 + column % 3, chunkZ = column;
                for (int i = 0; i < 150; i++)
                {
                    rand.SetWorldSeed(rolls.Next(1_000_000));
                    rand.InitPositionSeed(chunkX, chunkZ);
                    var children = new Dictionary<BlockPos, DepositVariant>();
                    generator.GenDeposit(null, chunks, chunkX, chunkZ, new BlockPos(chunkX * 32 + rolls.Next(-20, 52), -99, chunkZ * 32 + rolls.Next(-20, 52), 0), ref children);
                    made.Add([(int)rand.currentSeed]);
                }
                made.AddRange(stored.Select(c => Enumerable.Range(0, 32768).Select(i => c.GetBlockIdUnsafe(i)).ToArray()));
            }
            return [.. made];
        }
        try
        {
            var game = Run(false);
            OreNoisePatch.Apply(harmony);
            Assert.True(OreNoisePatch.changed);
            AssertIsOn(typeof(OreNoisePatch));
            var ours = Run(true);
            Assert.Equal(game.Length, ours.Length);
            for (int i = 0; i < game.Length; i++) Assert.True(game[i].AsSpan().SequenceEqual(ours[i]), $"part {i}");
            Assert.InRange(game.Sum(c => c.Count(b => b == 2)), 5_000, 600_000);
        }
        finally
        {
            MF.Config = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    // Digging caves

    /// <summary>A column of solid stone, four chunks high.</summary>
    static IServerChunk[] Stone(out ChunkData[] stored)
    {
        var pool = new ChunkDataPool(32, (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain)));
        var data = Enumerable.Range(0, 4).Select(_ => ChunkData.CreateNew(32, pool)).ToArray();
        foreach (var chunk in data) for (int i = 0; i < 32768; i++) chunk.SetBlockUnsafe(i, 1);
        stored = data;
        var height = Enumerable.Repeat((ushort)100, 1024).ToArray();
        var distort = new IntDataMap2D { Data = [.. Enumerable.Range(0, 400).Select(i => i * 13 % 40)], Size = 20, TopLeftPadding = 2, BottomRightPadding = 2 };
        var region = Make<IMapRegion>(("get_OreMapVerticalDistortTop", distort), ("get_OreMapVerticalDistortBottom", distort));
        var map = Make<IMapChunk>(("get_MapRegion", region), ("get_WorldGenTerrainHeightMap", height), ("get_RainHeightMap", height.ToArray()),
            ("get_CaveHeightDistort", Enumerable.Range(0, 1024).Select(i => (byte)(i * 7 % 256)).ToArray()));
        return [.. data.Select(d => Make<IServerChunk>(("get_Data", d), ("get_MapChunk", map)))];
    }

    [Fact]
    public void Caves_are_dug_the_same()
    {
        var blocks = new List<Block> { new(), new(), new() { LiquidCode = "water" }, new(), new() { LiquidCode = "lava" } };
        var climate = new IntDataMap2D { Data = [.. Enumerable.Repeat(90, 400)], Size = 20 };
        List<string> scheduled = [];
        var accessor = DispatchProxy.Create<IWorldGenBlockAccessor, Recorder>();
        ((Recorder)(object)accessor).Answers["GetMapRegion"] = Make<IMapRegion>(("get_ClimateMap", climate));
        ((Recorder)(object)accessor).Calls = scheduled;
        var caves = Caves(5);
        Set(caves, "api", Make<ICoreServerAPI>(("get_World", Make<IServerWorldAccessor>(("get_Blocks", blocks)))));
        Set(caves, "worldheight", 128);
        Set(caves, "regionsize", 512);
        Set(caves, "worldgenBlockAccessor", accessor);
        Set(caves, "gcfg", new GlobalConfig { basaltBlockId = 3, lavaBlockId = 4 });
        Set(caves, "basaltNoise", NormalizedSimplexNoise.FromDefaultOctaves(2, 0.2857142984867096, 0.8999999761581421, 12));
        var game = AccessTools.Method(typeof(GenCaves), "SetBlocks");
        var rolls = new Random(6);
        int wet = 0, dugBlocks = 0;
        for (int round = 0; round < 40; round++)
        {
            var theirs = Stone(out var a);
            var ours = Stone(out var b);
            for (int i = 0; i < 40 && round % 2 == 0; i++)
            {
                int y = rolls.Next(4), index = rolls.Next(32768);
                a[y].SetFluid(index, 2);
                b[y].SetFluid(index, 2);
            }
            for (int i = 0; i < 60; i++)
            {
                float horizontal = 1 + (float)rolls.NextDouble() * 7, vertical = 0.6f + (float)rolls.NextDouble() * 6;
                double x = rolls.NextDouble() * 60 - 14, y = i % 3 == 0 ? rolls.NextDouble() * 20 : rolls.NextDouble() * 135, z = rolls.NextDouble() * 60 - 14;
                int before = scheduled.Count;
                bool result = (bool)game.Invoke(caves, [theirs, horizontal, vertical, x, y, z, theirs[0].MapChunk.WorldGenTerrainHeightMap, theirs[0].MapChunk.RainHeightMap, 9, 9, false])!;
                var calls = scheduled.Skip(before).ToArray();
                before = scheduled.Count;
                Assert.Equal(result, CaveDiggingPatch.Dig(caves, ours, horizontal, vertical, x, y, z, ours[0].MapChunk.WorldGenTerrainHeightMap, ours[0].MapChunk.RainHeightMap, 9, 9, false));
                Assert.Equal(calls, scheduled.Skip(before));
                if (!result) wet++;
            }
            for (int y = 0; y < 4; y++)
            {
                for (int i = 0; i < 32768; i++)
                {
                    if (a[y].GetBlockIdUnsafe(i) != b[y].GetBlockIdUnsafe(i) || a[y].GetFluid(i) != b[y].GetFluid(i)) Assert.Fail($"round {round}, chunk {y}, place {i}");
                    if (a[y].GetBlockIdUnsafe(i) == 0) dugBlocks++;
                }
            }
            Assert.Equal(theirs[0].MapChunk.WorldGenTerrainHeightMap, ours[0].MapChunk.WorldGenTerrainHeightMap);
            Assert.Equal(theirs[0].MapChunk.RainHeightMap, ours[0].MapChunk.RainHeightMap);
        }
        Assert.True(wet > 20 && dugBlocks > 100_000 && scheduled.Count > 100, $"{wet} {dugBlocks} {scheduled.Count}");
    }

    /// <summary>Notes the lights that are to be placed.</summary>
    public class Recorder : Fake
    {
        public List<string> Calls = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "ScheduleBlockLightUpdate") Calls.Add(string.Join(" ", args!));
            return base.Invoke(method, args);
        }
    }

    // Other mods

    static void Nothing() { }

    [Fact]
    public void Caves_from_further_away_than_the_game_looks_are_always_followed()
    {
        Assert.False(CaveWalk.Contains(0, 5, -5));
        foreach (var (dx, dz) in new[] { (6, 0), (-6, 0), (0, 6), (0, -6), (6, 1), (40, 40) }) Assert.True(CaveWalk.Contains(0, dx, dz));
    }

    [Fact]
    public void A_patch_by_another_mod_switches_a_feature_off()
    {
        var method = AccessTools.Method(typeof(WorldGenTests), nameof(Target));
        var ours = new Harmony("mikefix");
        var theirs = new Harmony("someothermod");
        try
        {
            ours.Patch(method, new HarmonyMethod(typeof(WorldGenTests), nameof(Nothing)));
            Assert.True(new GameCode("Test", () => [method]).IsUnchanged(Api()));
            Assert.True(new GameMethod("SpeedUpCrafting", method).IsUnchanged);
            theirs.Patch(method, new HarmonyMethod(typeof(WorldGenTests), nameof(Nothing)));
            Assert.False(new GameCode("Test", () => [method]).IsUnchanged(Api()));
            Assert.False(new GameMethod("SpeedUpCrafting", method).IsUnchanged);
        }
        finally
        {
            ours.UnpatchAll(ours.Id);
            theirs.UnpatchAll(theirs.Id);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Target() { }
}
