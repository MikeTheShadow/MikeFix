using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Each map is compared with the one that the game's own code makes with the same layer.</summary>
[Collection("config")]
public sealed class MapRegionNoiseTests : IDisposable
{
    const int RegionSize = 512;

    // All of these are shared by the whole game.
    readonly MikeFixConfig configBefore = MF.Config;
    readonly int distortScaleBefore = TerraGenConfig.depositVerticalDistortScale;

    /// <summary>Off, so that "the game" is the game, whatever another test may have patched.</summary>
    public MapRegionNoiseTests() => MF.Config = new MikeFixConfig { SpeedUpMapRegionNoise = false };

    public void Dispose()
    {
        MF.Config = configBefore;
        TerraGenConfig.depositVerticalDistortScale = distortScaleBefore;
    }

    static T Make<T>(params (string Method, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, WorldGenTests.Fake>();
        foreach (var (method, value) in answers) ((WorldGenTests.Fake)(object)fake).Answers[method] = value;
        return fake;
    }

    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    static void Same(int[] game, int[]? ours, string where)
    {
        Assert.NotNull(ours);
        Assert.Equal(game.Length, ours.Length);
        for (int i = 0; i < game.Length; i++) if (game[i] != ours[i]) Assert.Fail($"{where}: place {i} is {game[i]} in the game, {ours[i]} here");
    }

    static readonly (int X, int Z)[] places = [(0, 0), (-131, 254), (512000, -77)];

    // Layers of other mods

    sealed class OtherNormalNoise() : NormalizedSimplexNoise([1.0, 0.5], [0.1, 0.2], 1);
    sealed class OtherNoise() : SimplexNoise([10.0, 5.0], [0.1, 0.2], 1);

    /// <summary>Remembers which threads have asked it.</summary>
    sealed class Stripes(int step) : MapLayerBase(0)
    {
        public readonly List<int> AskedBy = [];

        public override int[] GenLayer(int xCoord, int zCoord, int sizeX, int sizeZ)
        {
            lock (AskedBy) AskedBy.Add(Environment.CurrentManagedThreadId);
            var made = new int[sizeX * sizeZ];
            for (int i = 0; i < made.Length; i++) made[i] = xCoord * 7 + zCoord * 13 + i * step;
            return made;
        }
    }

    // One layer at a time

    [Theory]
    [InlineData(260, 260)]
    [InlineData(300, 17)]
    [InlineData(17, 300)]
    [InlineData(1, 5)]
    public void Perlin_layers_are_the_same(int sizeX, int sizeZ)
    {
        double[] few = [0.1, 0.1, 0.1, 0.1], mixed = [0.0, 0.3, 0.05, 0.2, 0.7];
        var seen = new HashSet<int>();
        foreach (var layer in new[] { new MapLayerPerlin(5, 4, 0.8f, 50, 40, few), new MapLayerPerlin(-9, 4, 0.9f, 5, 255), new MapLayerPerlin(7, 4, 0.9f, 5, 600) })
        {
            foreach (var (x, z) in places)
            {
                var game = layer.GenLayer(x, z, sizeX, sizeZ);
                Same(game, MapRegionNoise.Perlin(layer, x, z, sizeX, sizeZ), $"{x}, {z}");
                Same(layer.GenLayer(x, z, sizeX, sizeZ, mixed), MapRegionNoise.PerlinWith(layer, x, z, sizeX, sizeZ, mixed), $"{x}, {z} with other thresholds");
                seen.UnionWith(game);
            }
        }
        Assert.True(sizeX * sizeZ < 1000 || seen.Count > 100 && seen.Contains(255), $"{seen.Count}");
    }

    [Theory]
    [InlineData(0, 255)]
    [InlineData(-20, 15)]
    public void Custom_perlin_layers_are_the_same(int least, int most)
    {
        var layer = new MapLayerCustomPerlin(77, [40.0, 20.0, 10.0], [0.02, 0.05, 0.1], [1.0, 2.0, 3.0]) { clampMin = least, clampMax = most };
        var seen = new HashSet<int>();
        foreach (var (sizeX, sizeZ) in new[] { (64, 64), (100, 11), (3, 2) })
        {
            foreach (var (x, z) in places)
            {
                var game = layer.GenLayer(x, z, sizeX, sizeZ);
                Same(game, MapRegionNoise.CustomPerlin(layer, x, z, sizeX, sizeZ), $"{x}, {z}");
                seen.UnionWith(game);
            }
        }
        Assert.Contains(least, seen);
        Assert.True(seen.Count > 10 && seen.Max() <= most, $"{seen.Count} {seen.Max()}");
    }

    [Fact]
    public void Wobbled_layers_are_the_same()
    {
        var layers = new[]
        {
            GenMaps.GetOreMap(11, new NoiseOre(12), 1f, 1f, 0f),
            GenMaps.GetOreMap(13, new NoiseOre(14), 0.3f, 2f, 20f),
            new MapLayerPerlinWobble(3, new MapLayerPerlin(5, 4, 0.8f, 50, 40), 4, 0.9f, 8f),
            new MapLayerPerlinWobble(3, new Stripes(3), 4, 0.9f, 8f, 0f),
        };
        foreach (var layer in layers)
        {
            var seen = new HashSet<int>();
            foreach (var (sizeX, sizeZ) in new[] { (65, 65), (90, 23), (2, 1) })
            {
                foreach (var (x, z) in places)
                {
                    var game = layer.GenLayer(x, z, sizeX, sizeZ);
                    Same(game, MapRegionNoise.Wobble((MapLayerPerlinWobble)layer, x, z, sizeX, sizeZ), $"{x}, {z}");
                    seen.UnionWith(game);
                }
            }
            Assert.True(seen.Count > 5, $"{seen.Count}");
        }
    }

    [Fact]
    public void A_layer_below_is_only_asked_once_and_on_the_same_thread()
    {
        var below = new Stripes(3);
        Assert.NotNull(MapRegionNoise.Wobble(new MapLayerPerlinWobble(3, below, 4, 0.9f, 8f), 0, 0, 65, 65));
        Assert.Equal(Environment.CurrentManagedThreadId, Assert.Single(below.AskedBy));
    }

    [Fact]
    public void What_is_not_as_in_the_game_is_left_to_it()
    {
        var perlin = new MapLayerPerlin(5, 4, 0.8f, 50, 40);
        Assert.Null(MapRegionNoise.PerlinWith(perlin, 0, 0, 64, 64, [0.1, 0.1, 0.1]));
        Assert.Null(MapRegionNoise.PerlinWith(perlin, 0, 0, 64, 64, null));
        Assert.Null(MapRegionNoise.Perlin(new MapLayerPerlin(5, 4, 0.8f, 50, 40, [0.1]), 0, 0, 64, 64));
        Set(perlin, "noisegen", new OtherNormalNoise());
        Assert.Null(MapRegionNoise.Perlin(perlin, 0, 0, 64, 64));
        Assert.Null(MapRegionNoise.PerlinWith(perlin, 0, 0, 64, 64, [0.1, 0.1, 0.1, 0.1]));

        Assert.Null(MapRegionNoise.CustomPerlin(new MapLayerCustomPerlin(5, [1.0, 1.0], [0.1, 0.2], [0.1]), 0, 0, 64, 64));
        var custom = new MapLayerCustomPerlin(5, [1.0, 1.0], [0.1, 0.2], [0.1, 0.1]);
        Set(custom, "noisegen", new OtherNoise());
        Assert.Null(MapRegionNoise.CustomPerlin(custom, 0, 0, 64, 64));

        foreach (var field in new[] { "noisegenX", "noisegenY" })
        {
            var below = new Stripes(3);
            var wobble = new MapLayerPerlinWobble(3, below, 4, 0.9f, 8f);
            Set(wobble, field, new OtherNormalNoise());
            Assert.Null(MapRegionNoise.Wobble(wobble, 0, 0, 65, 65));
            Assert.Empty(below.AskedBy);
        }
    }

    // All maps of a region

    static MapLayerBase Ore(int seed, NoiseOre? noise = null) => GenMaps.GetOreMap(seed, noise ?? new NoiseOre(seed + 1), 1f, 1.2f, 5f);

    static DepositVariant Deposit(string code, MapLayerBase? layer, int size = 32, params DepositVariant[] children)
    {
        var deposit = new DepositVariant { Code = code, OreMapLayer = layer, ChildDeposits = children.Length > 0 ? children : null };
        Set(deposit, "noiseSizeOre", size);
        return deposit;
    }

    sealed class World
    {
        public readonly ICoreServerAPI Api;
        public readonly TerrainGenTests.Log Log;
        public readonly GenDeposits Ores = new();
        public readonly GenRockStrataNew Rock = new();

        public World(params DepositVariant[] deposits)
        {
            var log = DispatchProxy.Create<ILogger, TerrainGenTests.Log>();
            Log = (TerrainGenTests.Log)(object)log;
            Api = Make<ICoreServerAPI>(("get_WorldManager", Make<IWorldManagerAPI>(("get_RegionSize", RegionSize), ("get_MapSizeY", 256))), ("get_Logger", log));
            Set(Ores, "api", Api);
            Ores.Deposits = deposits;
            Set(Ores, "verticalDistortBottom", GenMaps.GetDepositVerticalDistort(12));
            Set(Ores, "verticalDistortTop", GenMaps.GetDepositVerticalDistort(28));

            Set(Rock, "api", Api);
            Set(Rock, "strata", new RockStrataConfig { Variants = [.. Enumerable.Range(0, 9).Select(_ => new RockStratum())] });
            Set(Rock, "strataNoises", Enumerable.Range(0, 9).Select(i => new MapLayerCustomPerlin(23423 + i, [60.0 + i, 30.0], [0.02, 0.09], [2.0, i])).ToArray());
        }
    }

    static ServerMapRegion Region()
    {
        var region = ServerMapRegion.CreateNew();
        region.OreMaps["known"] = new IntDataMap2D { Data = [1, 2, 3, 4], Size = 2 };
        return region;
    }

    static void Same(IntDataMap2D game, IntDataMap2D ours, string where)
    {
        Same(game.Data, ours.Data, where);
        Assert.Equal((game.Size, game.TopLeftPadding, game.BottomRightPadding), (ours.Size, ours.TopLeftPadding, ours.BottomRightPadding));
    }

    static void SameOres(ServerMapRegion game, ServerMapRegion ours)
    {
        Same(game.OreMapVerticalDistortBottom, ours.OreMapVerticalDistortBottom, "bottom");
        Same(game.OreMapVerticalDistortTop, ours.OreMapVerticalDistortTop, "top");
        Assert.Equal(game.OreMaps.Keys.ToArray(), ours.OreMaps.Keys.ToArray());
        foreach (var (code, map) in game.OreMaps) Same(map, ours.OreMaps[code], code);
    }

    static void SameRock(ServerMapRegion game, ServerMapRegion ours)
    {
        Assert.Equal(game.RockStrata.Length, ours.RockStrata.Length);
        for (int i = 0; i < game.RockStrata.Length; i++) Same(game.RockStrata[i], ours.RockStrata[i], $"rock {i}");
    }

    static void RockByGame(World world, IMapRegion region, int regionX, int regionZ) => AccessTools.Method(typeof(GenRockStrataNew), "OnMapRegionGen").Invoke(world.Rock, [region, regionX, regionZ, null]);

    [Fact]
    public void All_ore_maps_of_a_region_are_the_same()
    {
        var shared = new NoiseOre(500);
        var custom = new Stripes(1);
        var ignored = new Stripes(2);
        var world = new World(
            Deposit("copper", Ore(1, shared), 32, Deposit("malachite", Ore(2), 8), Deposit("nothing", null), Deposit("copper", ignored)),
            Deposit("known", ignored),
            Deposit("custom", custom),
            Deposit("copper", ignored),
            Deposit("also shared", Ore(3, shared)),
            Deposit("without a map", null, 16, Deposit("child of it", Ore(4)), Deposit("custom child", new Stripes(5))),
            Deposit("wobbled", new MapLayerPerlinWobble(3, new Stripes(4), 4, 0.9f, 8f)),
            Deposit("tin", Ore(5)), Deposit("iron", Ore(6)), Deposit("gold", Ore(7), 16), Deposit("silver", Ore(8)));
        string[] inOrder = ["known", "copper", "malachite", "custom", "also shared", "child of it", "custom child", "wobbled", "tin", "iron", "gold", "silver"];
        foreach (var (x, z) in new[] { (0, 0), (500, 499), (-3, 7) })
        {
            ServerMapRegion game = Region(), ours = Region();
            world.Ores.OnMapRegionGen(game, x, z);
            TerraGenConfig.depositVerticalDistortScale = 8;
            custom.AskedBy.Clear();
            Assert.True(MapRegionNoise.OreMaps(world.Ores, world.Api, ours, x, z));
            Assert.Equal(2, TerraGenConfig.depositVerticalDistortScale);
            Assert.Equal(Environment.CurrentManagedThreadId, Assert.Single(custom.AskedBy));
            Assert.Equal(inOrder, ours.OreMaps.Keys.ToArray());
            Assert.Equal((260, 33, 17), (ours.OreMapVerticalDistortTop.Size, ours.OreMaps["malachite"].Size, ours.OreMaps["child of it"].Size));
            SameOres(game, ours);
            // Most places have no ore, and a single map may have none at all.
            Assert.Contains(new[] { "copper", "malachite", "tin", "iron", "gold", "silver" }, code => ours.OreMaps[code].Data.Any(v => v != 0));
            Assert.False(MapRegionNoise.InBatch);
        }
        Assert.Empty(ignored.AskedBy);

        // Everything is there already.
        var again = Region();
        world.Ores.OnMapRegionGen(again, 1, 1);
        var before = again.OreMaps.ToArray();
        Assert.True(MapRegionNoise.OreMaps(world.Ores, world.Api, again, 1, 1));
        Assert.Equal(before, again.OreMaps.ToArray());
    }

    [Fact]
    public void All_rock_maps_of_a_region_are_the_same()
    {
        var world = new World();
        foreach (var (x, z) in new[] { (0, 0), (500, 499), (-3, 7) })
        {
            ServerMapRegion game = Region(), ours = Region();
            RockByGame(world, game, x, z);
            Assert.True(MapRegionNoise.RockMaps(world.Rock, world.Api, ours, x, z));
            Assert.Equal(9, ours.RockStrata.Length);
            Assert.True(ours.RockStrata[0].Data.Distinct().Count() > 5);
            SameRock(game, ours);
            Assert.False(MapRegionNoise.InBatch);
        }
    }

    [Fact]
    public void A_region_that_is_not_as_in_the_game_is_left_to_it()
    {
        var world = new World(Deposit("copper", Ore(1)), null!);
        var region = Region();
        Assert.False(MapRegionNoise.OreMaps(world.Ores, world.Api, region, 0, 0));
        Assert.False(MapRegionNoise.OreMaps(world.Ores, world.Api, null, 0, 0));
        world.Ores.Deposits = null;
        Assert.False(MapRegionNoise.OreMaps(world.Ores, world.Api, region, 0, 0));
        Assert.Equal("known", Assert.Single(region.OreMaps.Keys));
        Assert.Equal(0, region.OreMapVerticalDistortTop.Size);

        var layer = new MapLayerCustomPerlin(5, [1.0], [0.1], [0.1]);
        Set(layer, "noisegen", new OtherNoise());
        Set(world.Rock, "strataNoises", Enumerable.Repeat(layer, 9).ToArray());
        Assert.False(MapRegionNoise.RockMaps(world.Rock, world.Api, region, 0, 0));
        Set(world.Rock, "strataNoises", Array.Empty<MapLayerCustomPerlin>());
        Assert.False(MapRegionNoise.RockMaps(world.Rock, world.Api, region, 0, 0));
        Assert.Null(region.RockStrata);
    }

    // Stepping aside

    static IEnumerable<FieldInfo> Checks(Type type) => typeof(MapRegionNoisePatch).GetFields(BindingFlags.Static | BindingFlags.NonPublic).Where(f => f.FieldType == type);

    static void KnowsTheGame()
    {
        var methods = Checks(typeof(GameCode)).SelectMany(f => ((GameCode)f.GetValue(null)!).Methods).Concat(Checks(typeof(GameMethod)).SelectMany(f => ((GameMethod)f.GetValue(null)!).Methods));
        Assert.All(methods.Distinct(), m => Assert.True(KnownCode.Knows(m), KnownCode.Name(m)));
    }

    /// <summary>Otherwise an answer from up to a second ago counts.</summary>
    static void AskAgain()
    {
        foreach (var check in Checks(typeof(GameMethod))) AccessTools.Field(typeof(GameMethod), "askAgain").SetValue(check.GetValue(null), long.MinValue);
    }

    /// <summary>What the patches don't do themselves.</summary>
    static string LeftToGame()
    {
        var world = new World(Deposit("copper", Ore(1)));
        int[] made = [];
        var left = new List<string>();
        var perlin = new MapLayerPerlin(5, 4, 0.8f, 50, 40);
        if (MapRegionNoisePatch.BeforePerlin(perlin, 0, 0, 64, 64, ref made)) left.Add("perlin");
        if (MapRegionNoisePatch.BeforePerlinWithThresholds(perlin, 0, 0, 64, 64, [0.1, 0.1, 0.1, 0.1], ref made)) left.Add("thresholds");
        if (MapRegionNoisePatch.BeforeCustomPerlin(new MapLayerCustomPerlin(5, [1.0], [0.1], [0.1]), 0, 0, 32, 32, ref made)) left.Add("custom");
        if (MapRegionNoisePatch.BeforeWobble((MapLayerPerlinWobble)Ore(1), 0, 0, 64, 32, ref made)) left.Add("wobble");
        if (MapRegionNoisePatch.BeforeDeposits(world.Ores, Region(), 0, 0)) left.Add("ores");
        if (MapRegionNoisePatch.BeforeStrata(world.Rock, Region(), 0, 0)) left.Add("rock");
        return string.Join(" ", left);
    }

    [Fact]
    public void Switched_off_the_game_does_it()
    {
        KnowsTheGame();
        AskAgain();
        Assert.Equal("perlin thresholds custom wobble ores rock", LeftToGame());
        MF.Config = new MikeFixConfig { SpeedUpMapRegionNoise = true };
        Assert.Equal("", LeftToGame());
    }

    [Fact]
    public void Small_maps_are_left_to_the_game()
    {
        KnowsTheGame();
        AskAgain();
        MF.Config = new MikeFixConfig { SpeedUpMapRegionNoise = true };
        int[] made = [];
        var perlin = new MapLayerPerlin(5, 4, 0.8f, 50, 40);
        Assert.True(MapRegionNoisePatch.BeforePerlin(perlin, 0, 0, 64, 63, ref made));
        Assert.True(MapRegionNoisePatch.BeforePerlin(perlin, 0, 0, -64, -64, ref made));
        Assert.True(MapRegionNoisePatch.BeforePerlinWithThresholds(perlin, 0, 0, 63, 64, [0.1, 0.1, 0.1, 0.1], ref made));
        Assert.True(MapRegionNoisePatch.BeforeCustomPerlin(new MapLayerCustomPerlin(5, [1.0], [0.1], [0.1]), 0, 0, 31, 33, ref made));
        Assert.True(MapRegionNoisePatch.BeforeWobble((MapLayerPerlinWobble)Ore(1), 0, 0, 64, 31, ref made));
        Assert.Empty(made);
    }

    /// <summary>The whole way, as the game calls it for a new region, with all patches in place at the same time.</summary>
    [Fact]
    public void Patched_maps_are_the_same()
    {
        KnowsTheGame();
        var world = new World(Deposit("copper", Ore(1), 32, Deposit("malachite", Ore(2))), Deposit("custom", new Stripes(1)), Deposit("wobbled", new MapLayerPerlinWobble(3, new Stripes(4), 4, 0.9f, 8f), 64), Deposit("tin", Ore(3)));
        MapLayerBase[] layers = [new MapLayerPerlin(5, 4, 0.8f, 50, 40), new MapLayerCustomPerlin(5, [90.0], [0.1], [0.1]), Ore(1), new MapLayerPerlinWobble(3, new MapLayerPerlin(5, 4, 0.8f, 50, 40), 4, 0.9f, 8f)];
        int[][] single = [.. layers.Select(l => l.GenLayer(-5, 9, 80, 70))];
        var game = Region();
        world.Ores.OnMapRegionGen(game, 40, 41);
        RockByGame(world, game, 40, 41);
        var harmony = new Harmony("mikefix-tests-noise");
        try
        {
            MapRegionNoisePatch.Apply(harmony);
            AskAgain();
            foreach (bool on in new[] { true, false })
            {
                MF.Config = new MikeFixConfig { SpeedUpMapRegionNoise = on };
                for (int i = 0; i < layers.Length; i++) Same(single[i], layers[i].GenLayer(-5, 9, 80, 70), $"layer {i}");
                var ours = Region();
                world.Ores.OnMapRegionGen(ours, 40, 41);
                RockByGame(world, ours, 40, 41);
                SameOres(game, ours);
                SameRock(game, ours);
            }
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    static void Nothing() { }

    [Theory]
    [InlineData("perlin", "perlin thresholds")]
    [InlineData("perlinWithThresholds", "perlin thresholds")]
    [InlineData("customPerlin", "custom rock")]
    [InlineData("wobble", "wobble ores")]
    [InlineData("deposits", "ores")]
    [InlineData("strata", "rock")]
    [InlineData("octave", "perlin thresholds custom wobble ores rock")]
    public void Changes_by_another_mod_are_left_alone(string changed, string left)
    {
        KnowsTheGame(); // so that it isn't for another reason
        MF.Config = new MikeFixConfig { SpeedUpMapRegionNoise = true };
        var harmony = new Harmony("someothermod");
        try
        {
            harmony.Patch((MethodBase)AccessTools.Field(typeof(MapRegionNoisePatch), changed).GetValue(null)!, prefix: new HarmonyMethod(typeof(MapRegionNoiseTests), nameof(Nothing)));
            AskAgain();
            Assert.Equal(left, LeftToGame());
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            AskAgain();
            StepAside.Forget();
        }
        Assert.Equal("", LeftToGame());
    }
}
