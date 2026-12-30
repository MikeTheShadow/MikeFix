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

/// <summary>The rock is compared with what the game's own GenRockStrataNew makes of the same land, down to how it is stored.</summary>
[Collection("config")]
public sealed class RockStrataTests : IDisposable
{
    const int Mantle = 3, Rock = 5, Water = 11;
    /// <summary>The first kind of rock that is laid out. Each layer has its own.</summary>
    const int First = 20;
    const int RegionChunks = 16;
    const float Endless = 100_000f;

    static readonly MethodInfo generate = AccessTools.Method(typeof(GenRockStrataNew), "GenChunkColumn");
    static readonly GameCode code = (GameCode)AccessTools.Field(typeof(RockStrataPatch), "code").GetValue(null)!;

    // All of these are shared by the whole game.
    readonly MikeFixConfig configBefore = MF.Config;
    readonly GeologicProvinces provincesBefore = NoiseGeoProvince.provinces;
    readonly int seaBefore = TerraGenConfig.seaLevel;

    /// <summary>Off, so that "the game" is the game, whatever another test may have patched.</summary>
    public RockStrataTests() => MF.Config = new MikeFixConfig { SpeedUpRockStrata = false };

    public void Dispose()
    {
        MF.Config = configBefore;
        NoiseGeoProvince.provinces = provincesBefore;
        TerraGenConfig.seaLevel = seaBefore;
    }

    static T Make<T>(params (string Method, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, WorldGenTests.Fake>();
        foreach (var (method, value) in answers) ((WorldGenTests.Fake)(object)fake).Answers[method] = value;
        return fake;
    }

    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    static IntDataMap2D Map(int inner, int padding, System.Func<int> value)
    {
        int size = inner + 2 * padding;
        return new IntDataMap2D { Data = [.. Enumerable.Range(0, size * size).Select(_ => value())], Size = size, TopLeftPadding = padding, BottomRightPadding = padding };
    }

    /// <summary>How thick a layer of rock is, for a whole region.</summary>
    static IntDataMap2D Thickness(System.Func<int> value) => Map(32, 2, value);

    static RockStratum Layer(int block, bool fromBelow, EnumRockGroup group = EnumRockGroup.Igneous) =>
        new() { BlockId = block, GenDir = fromBelow ? EnumStratumGenDir.BottomUp : EnumStratumGenDir.TopDown, RockGroup = group };

    static GeologicProvinceVariant Province(System.Func<float> most) => new() { RockStrataIndexed = [.. Enumerable.Range(0, 4).Select(_ => new GeologicProvinceRockStrata { ScaledMaxThickness = most() })] };

    // One column of blocks

    /// <summary>The game's own loop from genBlockColumn, word for word, except that the blocks are in one list.</summary>
    static void ByGame(int[] blocks, RockStratum[] variants, IntDataMap2D[] rockStrata, float[] rockGroupMaxThickness, float num8, int rdx, int rdz, int lx, int lz, float num6, float num7, int height, int rockBlockId)
    {
        const int regionChunkSize = RegionChunks;
        var rockGroupCurrentThickness = new int[4];
        int num2 = 1;
        int num3 = height;
        int num4 = rockBlockId;
        int num9 = -1;
        RockStratum rockStratum = null!;
        int num10 = 0;
        float num11 = 0f;
        while (num2 <= num3)
        {
            if (--num11 <= 0f)
            {
                num9++;
                if (num9 >= variants.Length || num9 >= rockStrata.Length)
                {
                    break;
                }
                rockStratum = variants[num9];
                IntDataMap2D intDataMap2D = rockStrata[num9];
                float num12 = (float)intDataMap2D.InnerSize / (float)regionChunkSize;
                num10 = (int)rockStratum.RockGroup;
                float val = rockGroupMaxThickness[num10] * num8 - (float)rockGroupCurrentThickness[num10];
                float val2 = (float)rdx * num12 + num12 * ((float)lx + num6) / 32f;
                float val3 = (float)rdz * num12 + num12 * ((float)lz + num7) / 32f;
                val2 = Math.Max(val2, -1.499f);
                val3 = Math.Max(val3, -1.499f);
                num11 = Math.Min(val, intDataMap2D.GetIntLerpedCorrectly(val2, val3));
                if (rockStratum.RockGroup == EnumRockGroup.Sedimentary)
                {
                    num11 -= (float)Math.Max(0, num3 - TerraGenConfig.seaLevel) * 0.5f;
                }
                if (num11 < 2f)
                {
                    num11 = -1f;
                    continue;
                }
                if (rockStratum.BlockId == num4)
                {
                    int num13 = (int)num11;
                    rockGroupCurrentThickness[num10] += num13;
                    if (rockStratum.GenDir == EnumStratumGenDir.BottomUp)
                    {
                        num2 += num13;
                    }
                    else
                    {
                        num3 -= num13;
                    }
                    continue;
                }
            }
            rockGroupCurrentThickness[num10]++;
            if (rockStratum.GenDir == EnumStratumGenDir.BottomUp)
            {
                if (blocks[num2] == num4)
                {
                    blocks[num2] = rockStratum.BlockId;
                }
                num2++;
            }
            else
            {
                if (blocks[num3] == num4)
                {
                    blocks[num3] = rockStratum.BlockId;
                }
                num3--;
            }
        }
    }

    static StratumRun[] Stack(RockStratum[] strata, IntDataMap2D[] maps, float[] thickest, float vary, int height, int inRegionX = 0, int inRegionZ = 0, float atX = 0f, float atZ = 0f)
    {
        int count = Math.Min(strata.Length, maps.Length);
        var runs = new StratumRun[count];
        int found = RockLayers.Stack(strata, maps, [.. maps.Select(m => (float)m.InnerSize / (float)RegionChunks)], count, thickest, vary, inRegionX, inRegionZ, atX, atZ, height, Rock, TerraGenConfig.seaLevel, runs);
        Assert.InRange(found, 0, count);
        return runs[..found];
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Layers_lie_on_top_of_each_other_as_in_the_game(int seed)
    {
        var random = new Random(seed);
        float[] whole = [2f, 3f, 10f];
        float[] exact = [0f, 1.5f, 200f, 9.5f, .. whole, .. whole.Select(f => MathF.BitIncrement(f)), .. whole.Select(f => MathF.BitDecrement(f))];
        IntDataMap2D[] thick = [.. Enumerable.Range(0, 5).Select(_ => Thickness(() => 1000))];
        IntDataMap2D[] mixed = [.. Enumerable.Range(0, 30).Select(i => Thickness(() => random.Next(i < 10 ? 5 : 70)))];
        int changed = 0, skipped = 0, holes = 0;
        for (int i = 0; i < 20_000; i++)
        {
            // Half of them with thicknesses that are known to the last bit.
            bool isExact = i % 2 == 0;
            var strata = new RockStratum[random.Next(1, 13)];
            for (int s = 0; s < strata.Length; s++)
            {
                int block = random.Next(4) == 0 ? Rock : random.Next(30) == 0 ? 0 : First + s;
                strata[s] = Layer(block, random.Next(2) == 0, (EnumRockGroup)random.Next(4));
            }
            // Not always as many as there are layers.
            var maps = new IntDataMap2D[random.Next(10) == 0 ? random.Next(1, 13) : strata.Length];
            for (int m = 0; m < maps.Length; m++) maps[m] = isExact ? thick[random.Next(thick.Length)] : mixed[random.Next(mixed.Length)];
            var thickest = new float[4];
            for (int g = 0; g < 4; g++) thickest[g] = isExact ? exact[random.Next(exact.Length)] : random.NextSingle() * 150f;
            float vary = isExact ? 1f : 0.9f + random.NextSingle() * 0.2f;
            int height = random.Next(5) == 0 ? random.Next(6) : random.Next(256);
            TerraGenConfig.seaLevel = random.Next(256);
            int rdx = random.Next(14), rdz = random.Next(14), lx = random.Next(32), lz = random.Next(32);
            float moveX = random.NextSingle() * 40f - 20f, moveZ = random.NextSingle() * 40f - 20f;

            var game = new int[256];
            bool hasHoles = random.Next(2) == 0;
            for (int y = 0; y < game.Length; y++) game[y] = hasHoles && random.Next(3) == 0 ? random.Next(2) * Water : Rock;
            int[] ours = [.. game], before = [.. game];
            ByGame(game, strata, maps, thickest, vary, rdx, rdz, lx, lz, moveX, moveZ, height, Rock);
            foreach (var run in Stack(strata, maps, thickest, vary, height, rdx, rdz, (float)lx + moveX, (float)lz + moveZ))
            {
                Assert.True(run.Y0 >= 1 && run.Y0 <= run.Y1 && run.Y1 <= height && run.BlockId != Rock, $"column {i}: {run}");
                for (int y = run.Y0; y <= run.Y1; y++) if (ours[y] == Rock) ours[y] = run.BlockId;
            }
            for (int y = 0; y < game.Length; y++) if (game[y] != ours[y]) Assert.Fail($"column {i}, {height} high: block {y} is {game[y]} in the game, {ours[y]} here");

            if (!game.AsSpan().SequenceEqual(before)) changed++;
            if (strata[0].BlockId == Rock) skipped++;
            if (hasHoles) holes++;
        }
        Assert.True(changed > 10_000 && skipped > 2000 && holes > 5000, $"{changed} {skipped} {holes}");
    }

    /// <summary>The game counts the thickness of a layer that changes nothing twice, once at once and once block by block.</summary>
    [Fact]
    public void A_layer_of_the_same_rock_takes_nearly_twice_its_thickness()
    {
        IntDataMap2D[] maps = [Thickness(() => 1000), Thickness(() => 1000)];
        float[] thickest = [0f, 3f, 4f, 0f];
        foreach (bool fromBelow in new[] { true, false })
        {
            RockStratum[] strata = [Layer(Rock, fromBelow, EnumRockGroup.Metamorphic), Layer(First, fromBelow)];
            Assert.Equal(fromBelow ? new StratumRun(6, 9, First) : new StratumRun(92, 95, First), Assert.Single(Stack(strata, maps, thickest, 1f, 100)));
            Assert.Empty(Stack(strata, maps, thickest, 1f, 5));
            Assert.Empty(Stack(strata, maps, thickest, 1f, 2)); // already goes too far with the first half
            Assert.Empty(Stack(strata, maps, thickest, 1f, 0));
        }
    }

    [Fact]
    public void A_thickness_without_end_is_noticed()
    {
        RockStratum[] strata = [Layer(First, true)];
        IntDataMap2D[] maps = [Thickness(() => 1 << 25)];
        var runs = new StratumRun[1];
        int Try(float thickest) => RockLayers.Stack(strata, maps, [2f], 1, [0f, 0f, thickest, 0f], 1f, 0, 0, 0f, 0f, 200, Rock, 110, runs);
        Assert.Equal(1, Try(5f));
        Assert.Equal(-1, Try(float.NaN));
        Assert.Equal(-1, Try(1 << 24));
        Assert.Equal(-1, Try(float.PositiveInfinity));
        Assert.Equal(0, Try(float.NegativeInfinity));
        strata[0].RockGroup = (EnumRockGroup)4;
        Assert.Equal(-1, Try(5f));
    }

    // Whole columns of chunks

    sealed class World
    {
        public readonly GenRockStrataNew Game = new();
        public readonly ServerMapRegion Region;
        public readonly TerrainGenTests.Log Log;
        readonly ChunkDataPool pool = new(32, (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain)));

        public World(RockStratum[] strata, IntDataMap2D[] maps, GeologicProvinceVariant[] provinces, int seed = 1)
        {
            var random = new Random(seed);
            var log = DispatchProxy.Create<ILogger, TerrainGenTests.Log>();
            Log = (TerrainGenTests.Log)(object)log;
            Region = ServerMapRegion.CreateNew();
            Region.GeologicProvinceMap = Map(8, 3, () => random.Next(provinces.Length));
            Set(Game, "api", Make<ICoreServerAPI>(("get_Logger", log)));
            Set(Game, "regionChunkSize", RegionChunks);
            Set(Game, "regionMapSize", 1000);
            Set(Game, "distort2dx", new SimplexNoise([14.0, 9.0, 6.0, 3.0], [0.01, 0.02, 0.04, 0.08], seed + 9876));
            Set(Game, "distort2dz", new SimplexNoise([14.0, 9.0, 6.0, 3.0], [0.01, 0.02, 0.04, 0.08], seed + 9877));
            Game.rockBlockId = Rock;
            NoiseGeoProvince.provinces = new GeologicProvinces { Variants = provinces };
            Lay(strata, maps);
        }

        /// <summary>From now on with these layers.</summary>
        public void Lay(RockStratum[] strata, IntDataMap2D[] maps)
        {
            Set(Game, "strata", new RockStrataConfig { Variants = strata });
            Region.RockStrata = maps;
        }

        /// <param name="block">By x, y and z.</param>
        /// <param name="height">By x and z: up to where there may be rock.</param>
        public IServerChunk[] Column(int chunks, System.Func<int, int, int, int> block, System.Func<int, int, int> height)
        {
            var map = new ServerMapChunk { MapRegion = Region, RainHeightMap = new ushort[1024], WorldGenTerrainHeightMap = [.. Enumerable.Range(0, 1024).Select(i => (ushort)height(i % 32, i / 32))] };
            var column = new IServerChunk[chunks];
            for (int cy = 0; cy < chunks; cy++)
            {
                var chunk = ServerChunk.CreateNew(pool);
                chunk.serverMapChunk = map;
                for (int i = 0; i < 32768; i++)
                {
                    int id = block(i % 32, cy * 32 + i / 1024, i / 32 % 32);
                    if (id != 0) chunk.Data[i] = id;
                }
                column[cy] = chunk;
            }
            return column;
        }

        public void ByGame(IServerChunk[] chunks, int chunkX, int chunkZ) => generate.Invoke(Game, [Request(chunks, chunkX, chunkZ)]);

        /// <summary>Compares one column, and returns ours.</summary>
        public IServerChunk[] Compare(int chunks, System.Func<int, int, int, int> block, System.Func<int, int, int> height, int chunkX = 8000, int chunkZ = 8000)
        {
            IServerChunk[] game = Column(chunks, block, height), ours = Column(chunks, block, height), before = Column(chunks, block, height);
            ByGame(game, chunkX, chunkZ);
            Assert.True(RockStrataPatch.Generate(Game, ours, chunkX, chunkZ));
            for (int cy = 0; cy < chunks; cy++)
            {
                // How many bits and kinds there are now, before the comparison adds a block.
                var layer = Data(ours[cy]).blocksLayer;
                Sizes.Add(layer == null ? (0, 0) : (PackedLayer.Bits(layer), layer.paletteCount));
                for (int i = 0; i < 32768; i++) if (ours[cy].Data[i] != before[cy].Data[i]) Changed++;
            }
            Same(game, ours, $"{chunkX}, {chunkZ}");
            return ours;
        }

        /// <summary>Of all chunks compared so far.</summary>
        public readonly List<(int Bits, int Kinds)> Sizes = [];
        public int Changed;
    }

    static IChunkColumnGenerateRequest Request(IServerChunk[] chunks, int chunkX, int chunkZ) => Make<IChunkColumnGenerateRequest>(("get_Chunks", chunks), ("get_ChunkX", chunkX), ("get_ChunkZ", chunkZ));

    static ChunkData Data(IServerChunk chunk) => (ChunkData)chunk.Data;

    static void Same(IServerChunk[] game, IServerChunk[] ours, string where)
    {
        for (int y = 0; y < game.Length; y++)
        {
            var (layer, ourLayer) = (Data(game[y]).blocksLayer, Data(ours[y]).blocksLayer);
            Assert.Equal(ChunkDataLayer.Compress(layer, new int[15 * 1024]), ChunkDataLayer.Compress(ourLayer, new int[15 * 1024]));
            TerrainGenTests.Same(layer, ourLayer, $"{where}: chunk {y}");
        }
    }

    static GeologicProvinceVariant[] OneProvince() => [Province(() => Endless)];

    /// <summary>Hills with caves and overhangs in them, and the lowest layer that nothing goes through.</summary>
    static int Hills(int x, int z) => 100 + (int)(25 * Math.Sin(x * 0.2) + 20 * Math.Cos(z * 0.3));

    static int Land(int x, int y, int z)
    {
        if (y == 0) return Mantle;
        if (y > Hills(x, z)) return 0;
        if (y > 15 && (x * y + z * 7) % 23 < 4) return y < 40 ? Water : 0;
        // Some of the rock that is laid out later is already there.
        return (x + y * 3 + z) % 97 == 0 ? First + 2 : Rock;
    }

    [Theory]
    [InlineData(1, 5, 8)]
    [InlineData(2, 1, 8)]
    [InlineData(3, 12, 12)]
    [InlineData(4, 70, 8)]
    public void Rock_is_the_same(int seed, int provinceCount, int chunks)
    {
        var random = new Random(seed);
        TerraGenConfig.seaLevel = 110;
        // In the game, layers of some groups come from above and others from below. One of them is of the rock that is there already, and one of a block that wasn't found, which counts as air.
        RockStratum[] strata = [.. Enumerable.Range(0, 14).Select(s => Layer(s == 4 ? Rock : s == 9 ? 0 : First + s, random.Next(2) == 0, (EnumRockGroup)(s % 4)))];
        IntDataMap2D[] maps = [.. strata.Select((_, s) => Thickness(() => random.Next(s % 3 == 0 ? 6 : 30)))];
        var world = new World(strata, maps, [.. Enumerable.Range(0, provinceCount).Select(_ => Province(() => 20f + random.NextSingle() * 60f))], seed);
        for (int i = 0; i < 8; i++)
        {
            // Where the surface has been noted too high or too low, the game goes by what has been noted.
            world.Compare(chunks, Land, (x, z) => (x * 32 + z) % 50 == 0 ? 0 : (x + z * 32) % 41 == 0 ? Hills(x, z) + 30 : Hills(x, z) - (x * z % 37 == 1 ? 9 : 0), 8000 + random.Next(14), 7984 + random.Next(14));
        }
        Assert.True(world.Changed > 100_000, $"{world.Changed}");
        Assert.True(world.Sizes.Select(s => s.Bits).Distinct().Count() > 2, string.Join(" ", world.Sizes));
        Assert.Contains((0, 0), world.Sizes); // the sky
    }

    /// <summary>The game makes room for more kinds of blocks when they no longer fit, and doubles it each time.</summary>
    [Fact]
    public void Chunks_with_few_and_with_many_layers_are_the_same()
    {
        var world = new World([], [], OneProvince());
        foreach (int count in new[] { 15, 0, 1, 2, 3, 5, 6, 7, 13, 14 })
        {
            // Two blocks each: first from the bottom up, then the same rocks from the top down.
            RockStratum[] strata = [.. Enumerable.Range(0, 2 * count).Select(s => Layer(First + s % count, s < count))];
            world.Lay(strata, [.. strata.Select(_ => Thickness(() => 2))]);
            world.Sizes.Clear();
            world.Changed = 0;
            world.Compare(3, (_, y, _) => y == 0 ? Mantle : y < 64 ? Rock : 0, (_, _) => 63);
            Assert.Equal(4 * count * 1024, world.Changed);
            // Air, the lowest layer and the rock from before, which only the lower chunk has all of.
            Assert.Equal([(Bits(3 + count), 3 + count), (Bits(2 + count), 2 + count), (0, 0)], world.Sizes);
        }

        static int Bits(int kinds) => (int)Math.Ceiling(Math.Log2(kinds));
    }

    /// <summary>More than fit into the way in which a whole chunk is changed at once.</summary>
    [Theory]
    [InlineData(55)]
    [InlineData(56)]
    [InlineData(57)]
    [InlineData(61)]
    [InlineData(62)]
    [InlineData(70)]
    public void Chunks_with_very_many_kinds_of_blocks_are_the_same(int others)
    {
        RockStratum[] strata = [.. Enumerable.Range(0, 5).Select(s => Layer(First + s, s % 2 == 0))];
        var world = new World(strata, [.. strata.Select(_ => Thickness(() => 4))], OneProvince());
        // All of them have to be in the chunk before the game begins.
        world.Compare(1, (x, y, z) => y == 0 ? Mantle : y == 15 && z * 32 + x < others ? 200 + z * 32 + x : Rock, (_, _) => 31);
        Assert.Equal(3 + others + 5, Assert.Single(world.Sizes).Kinds);
        Assert.Equal(5 * 4 * 1024, world.Changed);
    }

    /// <summary>Kinds that would no longer be used aren't noted, and a chunk that stays the same isn't written anew.</summary>
    [Fact]
    public void Chunks_without_rock_to_change_are_left_as_they_are()
    {
        var world = new World([Layer(First, true), Layer(First + 1, false)], [Thickness(() => 40), Thickness(() => 20)], OneProvince());
        System.Func<int, int, int, int> block = (_, y, _) => y < 32 ? Water : y < 64 ? Rock : y < 90 ? Mantle : 0;
        world.Compare(4, block, (_, _) => 89);
        Assert.Equal([(1, 2), (2, 3), (1, 2), (0, 0)], world.Sizes);

        var chunks = world.Column(4, block, (_, _) => 89);
        var layers = chunks.Select(c => Data(c).blocksLayer).ToArray();
        Assert.True(RockStrataPatch.Generate(world.Game, chunks, 8000, 8000));
        Assert.Same(layers[0], Data(chunks[0]).blocksLayer);
        Assert.NotSame(layers[1], Data(chunks[1]).blocksLayer);
        Assert.Same(layers[2], Data(chunks[2]).blocksLayer);

        // Only the rock that is there already
        world.Lay([Layer(Rock, true)], [Thickness(() => 40)]);
        layers = [.. chunks.Select(c => Data(c).blocksLayer)];
        Assert.True(RockStrataPatch.Generate(world.Game, chunks, 8000, 8000));
        Assert.All(layers.Zip(chunks), pair => Assert.Same(pair.First, Data(pair.Second).blocksLayer));
    }

    [Fact]
    public void Land_without_any_height_is_the_same()
    {
        var world = new World([Layer(First, true)], [Thickness(() => 40)], OneProvince());
        world.Compare(2, (_, y, _) => y == 0 ? Mantle : Rock, (_, _) => 0);
        Assert.Equal(0, world.Changed);
        world.Compare(2, (_, y, _) => y == 0 ? Mantle : Rock, (x, z) => x == 3 && z == 4 ? 1 : 0);
        Assert.Equal(1, world.Changed);
        world.Compare(2, (_, _, _) => Rock, (_, _) => 63); // the highest block there is
        Assert.Equal(1 + 40 * 1024, world.Changed);
    }

    sealed class OtherNoise() : SimplexNoise([14.0], [0.01], 1);

    [Fact]
    public void Land_that_is_not_as_in_the_game_is_left_to_it()
    {
        RockStratum[] strata = [Layer(First, true)];
        IntDataMap2D[] maps = [Thickness(() => 40)];
        System.Func<int, int, int, int> block = (_, _, _) => Rock;

        void IsLeft(World world, int height = 63)
        {
            var chunks = world.Column(2, block, (_, z) => z == 31 ? height : 20);
            var layers = chunks.Select(c => Data(c).blocksLayer).ToArray();
            Assert.False(RockStrataPatch.Generate(world.Game, chunks, 8000, 8000));
            Assert.All(layers.Zip(chunks), pair => Assert.Same(pair.First, Data(pair.Second).blocksLayer));
            Assert.All(chunks, c => Assert.Equal(2, Data(c).blocksLayer.paletteCount));
        }

        IsLeft(new World(strata, maps, OneProvince()), 64); // higher than the world
        IsLeft(new World(strata, maps, [Province(() => float.NaN)]));
        IsLeft(new World(strata, [Thickness(() => 1 << 25)], [Province(() => 1 << 25)]));
        IsLeft(new World(strata, [null!], OneProvince()));
        IsLeft(new World(strata, null!, OneProvince()));
        var world = new World(strata, maps, OneProvince());
        Set(world.Game, "distort2dx", new OtherNoise());
        IsLeft(world);
        world = new World(strata, maps, OneProvince());
        world.Game.rockBlockId = 0;
        IsLeft(world);
    }

    // Stepping aside

    static void KnowsTheGame() => Assert.All(code.Methods, m => Assert.True(KnownCode.Knows(m), KnownCode.Name(m)));

    static World Simple() => new([Layer(First, true), Layer(First + 1, false)], [Thickness(() => 40), Thickness(() => 20)], OneProvince());

    /// <summary>The whole way, as the game calls it for a new column.</summary>
    [Fact]
    public void Patched_generation_makes_the_same_rock()
    {
        KnowsTheGame();
        var world = Simple();
        var harmony = new Harmony("mikefix-tests-rock");
        try
        {
            RockStrataPatch.Apply(harmony);
            foreach (bool on in new[] { true, false })
            {
                IServerChunk[] game = world.Column(8, Land, Hills), ours = world.Column(8, Land, Hills);
                MF.Config = new MikeFixConfig { SpeedUpRockStrata = false };
                world.ByGame(game, 8003, 8004);
                MF.Config = new MikeFixConfig { SpeedUpRockStrata = on };
                world.ByGame(ours, 8003, 8004);
                Same(game, ours, on ? "patched" : "switched off");
            }
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    [Fact]
    public void Switched_off_the_game_does_it()
    {
        KnowsTheGame();
        var world = Simple();
        var chunks = world.Column(8, Land, Hills);
        var layers = chunks.Select(c => Data(c).blocksLayer).ToArray();
        Assert.True(RockStrataPatch.Before(world.Game, Request(chunks, 8000, 8000)));
        Assert.All(layers.Zip(chunks), pair => Assert.Same(pair.First, Data(pair.Second).blocksLayer));
        MF.Config = new MikeFixConfig { SpeedUpRockStrata = true };
        Assert.False(RockStrataPatch.Before(world.Game, Request(chunks, 8000, 8000))); // only now it is ours
        Assert.NotSame(layers[0], Data(chunks[0]).blocksLayer);
    }

    static void Nothing() { }

    [Theory]
    [InlineData("GenChunkColumn")]
    [InlineData("genBlockColumn")]
    [InlineData("preLoad")]
    [InlineData("WeightsAt")]
    [InlineData("GetIntLerpedCorrectly")]
    public void Changes_by_another_mod_are_left_alone(string method)
    {
        MF.Config = new MikeFixConfig { SpeedUpRockStrata = true };
        var world = Simple();
        var chunks = world.Column(8, Land, Hills);
        var layers = chunks.Select(c => Data(c).blocksLayer).ToArray();
        var harmony = new Harmony("someothermod");
        try
        {
            harmony.Patch(code.Methods.Single(m => m.Name == method), prefix: new HarmonyMethod(typeof(RockStrataTests), nameof(Nothing)));
            Assert.True(RockStrataPatch.Before(world.Game, Request(chunks, 8000, 8000)));
            Assert.Contains(world.Log.Lines, l => l.Contains("someothermod")); // not for another reason
            Assert.All(layers.Zip(chunks), pair => Assert.Same(pair.First, Data(pair.Second).blocksLayer));
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
}
