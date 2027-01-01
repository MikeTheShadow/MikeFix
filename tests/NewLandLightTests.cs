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
using Vintagestory.Server;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The light is compared with what the game's own ChunkIlluminator makes of the same land.</summary>
[Collection("config")]
public class NewLandLightTests
{
    const int Wide = 5, Height = 4, Sun = 24;

    public class Provider : DispatchProxy
    {
        public System.Func<int, int, int, IWorldChunk?> Find = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "GetChunk" && args!.Length == 3) return Find((int)args[0]!, (int)args[1]!, (int)args[2]!);
            if (method.Name == "GetUnpackedChunkFast")
            {
                var chunk = Find((int)args![0]!, (int)args[1]!, (int)args[2]!);
                chunk?.Unpack();
                return chunk;
            }
            return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    /// <summary>Lets through less light the higher it is, as chiselled blocks decide by their shape.</summary>
    class OwnRules : Block
    {
        public override int GetLightAbsorption(IWorldChunk chunk, BlockPos pos) => pos.Y % 5;
    }

    static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    /// <summary>As most kinds of blocks: a class of its own, but not for light.</summary>
    class OtherKind : Block;

    static Block[] Blocks()
    {
        Block Make(int absorb, byte h = 0, byte s = 0, byte v = 0, bool generic = false, bool other = false) =>
            new System.Func<Block>(() => { var b = generic ? new BlockGeneric() : other ? new OtherKind() : new Block(); b.BlockBehaviors = []; b.LightAbsorption = absorb; b.LightHsv = new byte[] { h, s, v }; return b; })();
        Block[] blocks =
        [
            Make(0), Make(99), Make(1, other: true), Make(3, generic: true), Make(0, 7, 3, 14), Make(2, 30, 7, 9), // air, stone, leaves, ice, lamps
            Make(2), Make(5, 7, 7, 18), new OwnRules { BlockBehaviors = [], LightHsv = new byte[3] }, Make(31, 50, 2, 31), // water, lava, own rules, brightest
        ];
        for (int i = 0; i < blocks.Length; i++) blocks[i].BlockId = i;
        return blocks;
    }

    sealed class Land
    {
        public readonly Block[] Blocks = NewLandLightTests.Blocks();
        public readonly ServerChunk?[,,] Chunks = new ServerChunk?[Wide, Height, Wide];
        public readonly ChunkIlluminator Illuminator;
        public readonly IChunkProvider Provider;
        public readonly List<Vec4i> Lamps = [];

        /// <summary>The same number always makes the same land.</summary>
        public Land(int seed, bool ownRules, bool complete = true, int lamps = 0)
        {
            var random = new Random(seed);
            var pool = new ChunkDataPool(32, Bare<ServerMain>());
            Provider = DispatchProxy.Create<IChunkProvider, Provider>();
            ((Provider)(object)Provider).Find = (x, y, z) => x is >= 0 and < Wide && y is >= 0 and < Height && z is >= 0 and < Wide ? Chunks[x, y, z] : null;
            Illuminator = new ChunkIlluminator(Provider, null, 32);
            Illuminator.InitForWorld(Blocks, Sun, Wide * 32, Height * 32, Wide * 32);
            for (int x = 0; x < Wide; x++)
            {
                for (int z = 0; z < Wide; z++)
                {
                    if (!complete && (x + z * 3 + seed) % 7 == 0 && (x, z) != (2, 2)) continue;
                    var map = Bare<ServerMapChunk>();
                    map.YMax = (ushort)random.Next(50, 90);
                    for (int y = 0; y < Height; y++)
                    {
                        var chunk = ServerChunk.CreateNew(pool);
                        chunk.serverMapChunk = map;
                        chunk.LightPositions = [];
                        Chunks[x, y, z] = chunk;
                        Fill(chunk, y * 32, map.YMax, random, ownRules);
                    }
                }
            }
            for (int i = 0; i < lamps; i++)
            {
                // Close together, as in a pool of lava, so that some places get more lights than they take.
                int x = 64 + (i % 2 == 0 ? random.Next(6) : random.Next(32)), y = 28 + random.Next(8), z = 64 + (i % 2 == 0 ? random.Next(6) : random.Next(32));
                int block = new[] { 4, 5, 7, 7, 7, 9 }[random.Next(6)];
                var data = Chunks[2, y / 32, 2]!.Data;
                int index = (y % 32 * 32 + z % 32) * 32 + x % 32;
                if (block == 7) { data[index] = 0; data.SetFluid(index, 7); }
                else if (random.Next(8) > 0) data[index] = block; // sometimes, something else has been put there since
                Lamps.Add(new Vec4i(x, y, z, block));
                if (random.Next(4) == 0) Lamps.Add(random.Next(2) == 0 ? new Vec4i(x, y, z, block) : Lamps[random.Next(Lamps.Count)]); // noted twice
            }
        }

        static void Fill(ServerChunk chunk, int bottom, int top, Random random, bool ownRules)
        {
            var data = chunk.Data;
            for (int i = 0; i < 260; i++)
            {
                int x = random.Next(32), y = random.Next(32), z = random.Next(32), size = random.Next(2, 9), kind = random.Next(ownRules ? 9 : 8);
                if (kind is 4 or 5 or 7) kind = 1;
                for (int a = x; a < Math.Min(32, x + size); a++)
                    for (int b = y; b < Math.Min(32, y + random.Next(1, 5)); b++)
                        for (int c = z; c < Math.Min(32, z + size); c++)
                        {
                            if (bottom + b > top) continue;
                            int index = (b * 32 + c) * 32 + a;
                            if (kind == 6) data.SetFluid(index, 6);
                            else data[index] = kind;
                        }
            }
        }

        public IWorldChunk[] Column(int x, int z) => [.. Enumerable.Range(0, Height).Select(y => (IWorldChunk)Chunks[x, y, z]!)];

        public void GameSunlight(int x, int z)
        {
            var chunks = Column(x, z);
            int top = chunks[0].MapChunk.YMax / 32;
            for (int y = top + 1; y < Height; y++) chunks[y].Lighting.FillWithSunlight(Sun);
            Illuminator.Sunlight(chunks, x, top, z, 0);
            Illuminator.SunlightFlood(chunks, x, top, z);
        }

        public void GameLamps()
        {
            foreach (var lamp in new HashSet<Vec4i>(Lamps)) // as in RunScheduledBlockLightUpdates
            {
                var hsv = Blocks[lamp.W].GetLightHsv(null!, new BlockPos(0));
                if (hsv[2] > 0) Illuminator.PlaceBlockLight(hsv, lamp.X, lamp.Y, lamp.Z);
            }
        }

        public int[] Light()
        {
            var light = new List<int>();
            foreach (var chunk in Chunks)
            {
                for (int i = 0; i < 32768; i++) light.Add(chunk == null ? -1 : ((ChunkData)chunk.Data).lightLayer?.Get(i) ?? 0);
            }
            return [.. light];
        }
    }

    static void Same(Land game, Land ours)
    {
        var (a, b) = (game.Light(), ours.Light());
        Assert.True(a.Distinct().Count() > 10);
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) Assert.Fail($"place {i}: the game has {a[i]:x}, we have {b[i]:x}");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Sunlight_is_the_same(int seed)
    {
        Land game = new(seed, false), ours = new(seed, false);
        // Lamps of a neighbour may have shone in here already.
        foreach (var land in new[] { game, ours })
            for (int i = 0; i < 500; i++) land.Chunks[2, 1, 2]!.Lighting.SetBlocklight(i * 37, (i % 20 + 1) << 5 | (i % 3) << 10);
        var sunlight = new ColumnSunlight();
        for (int x = 1; x < 4; x++)
        {
            for (int z = 1; z < 4; z++)
            {
                game.GameSunlight(x, z);
                Assert.True(sunlight.Light(ours.Column(x, z), ours.Blocks, Sun));
            }
        }
        Same(game, ours);
    }

    [Fact]
    public void Sunlight_is_left_to_the_game_where_blocks_have_rules_of_their_own()
    {
        var land = new Land(4, true);
        var before = land.Light();
        Assert.False(new ColumnSunlight().Light(land.Column(2, 2), land.Blocks, Sun));
        Assert.Equal(before, land.Light());
    }

    static void Nothing() { }

    [Fact]
    public void Blocks_are_asked_when_a_mod_changes_the_rule_for_all_of_them()
    {
        // Ice is a BlockGeneric, whose own code goes on to that of Block.
        var harmony = new Harmony("someothermod-light");
        Land before = new(4, false), after = new(4, false);
        var sunlight = new ColumnSunlight();
        Assert.True(sunlight.Light(before.Column(2, 2), before.Blocks, Sun));
        try
        {
            harmony.Patch(AccessTools.Method(typeof(Block), nameof(Block.GetLightAbsorption), [typeof(IWorldChunk), typeof(BlockPos)]), new HarmonyMethod(typeof(NewLandLightTests), nameof(Nothing)));
            foreach (var kind in new[] { after.Blocks[1], after.Blocks[2], after.Blocks[3] })
            {
                Block[] only = [.. after.Blocks.Select(b => b.BlockId == 0 ? b : kind)]; // another world, asked anew
                Assert.False(sunlight.Light(after.Column(2, 2), only, Sun), kind.GetType().Name);
            }
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
        }
    }

    [Theory]
    [InlineData(5, false, true)]
    [InlineData(6, true, true)]
    [InlineData(7, true, false)]
    public void Sunlight_crosses_borders_the_same(int seed, bool ownRules, bool complete)
    {
        Land game = new(seed, ownRules, complete), ours = new(seed, ownRules, complete);
        foreach (var land in new[] { game, ours })
            for (int x = 0; x < Wide; x++)
                for (int z = 0; z < Wide; z++) if (land.Chunks[x, 0, z] != null) land.GameSunlight(x, z);
        var border = new BorderLight();
        for (int x = 1; x < Wide - 1; x++)
        {
            for (int z = 1; z < Wide - 1; z++)
            {
                if (game.Chunks[x, 0, z] == null) continue;
                Assert.Equal(game.Illuminator.SunLightFloodNeighbourChunks(game.Column(x, z), x, Height - 1, z, 0),
                    border.Flood(ours.Illuminator, ours.Provider, ours.Column(x, z), ours.Blocks, x, Height - 1, z));
            }
        }
        Same(game, ours);
    }

    [Theory]
    [InlineData(8, false, true, 5)]
    [InlineData(9, true, true, 60)]
    [InlineData(10, true, false, 60)]
    public void Lamps_shine_the_same(int seed, bool ownRules, bool complete, int lamps)
    {
        Land game = new(seed, ownRules, complete, lamps), ours = new(seed, ownRules, complete, lamps);
        game.GameSunlight(2, 2);
        ours.GameSunlight(2, 2);
        game.GameLamps();
        new LampLight().Light(ours.Illuminator, ours.Blocks, null!, ours.Lamps);
        Same(game, ours);
        for (int y = 0; y < Height; y++) Assert.Equal(game.Chunks[2, y, 2]!.LightPositions, ours.Chunks[2, y, 2]!.LightPositions);
    }

    [Fact]
    public void A_layer_is_stored_as_the_game_reads_it()
    {
        var pool = new ChunkDataPool(32, Bare<ServerMain>());
        var random = new Random(11);
        foreach (int count in new[] { 2, 3, 4, 5, 17, 33, 200, 256 })
        {
            var numbers = new byte[PackedLayer.Cells];
            for (int i = 0; i < numbers.Length; i++) numbers[i] = (byte)(i / 64 % 3 == 0 ? i / 4096 % count : random.Next(count));
            var layer = PackedLayer.Write(pool, numbers, [.. Enumerable.Range(0, count).Select(i => i * 7)]);
            for (int i = 0; i < numbers.Length; i++) if (layer.Get(i) != numbers[i] * 7 || layer.GetUnsafe(i) != numbers[i] * 7) Assert.Fail($"{count} values, place {i}");
            layer.Set(5, 99_999); // and goes on using it
            Assert.Equal(99_999, layer.Get(5));
            Assert.Equal(numbers[6] * 7, layer.Get(6));
        }
    }

    /// <summary>
    /// A bug of the game, not of MikeFix, but the one case in which light may differ: what is wrong then depends on the order of the
    /// values, which is another one here. If this fails, the game has been repaired, and the parity test needs no exception for it.
    /// </summary>
    [Fact]
    public void The_game_loses_darkness_where_all_is_lit_in_more_than_128_ways()
    {
        var layer = new ChunkDataLayer(new ChunkDataPool(32, Bare<ServerMain>()));
        for (int i = 0; i < PackedLayer.Cells; i++) layer.Set(i, 1);
        for (int value = 1; value <= 127; value++) layer.Set(value, value);
        layer.Set(127, 1); // a value nobody uses any more makes the game tidy up, and it takes 0 for another such
        layer.Set(200, 128);
        layer.Set(300, 0);
        Assert.NotEqual(0, layer.Get(300));
    }
}
