using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Client.Tesselation;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Xunit;
using Xunit.Abstractions;

namespace MikeFix.Tests;

[Collection("config")]
public class ChunkSnapshotTests(ITestOutputHelper output)
{
    /// <summary>As much of a client as the game's own methods need.</summary>
    sealed class World
    {
        const int Middle = 5;
        static readonly MethodInfo build = AccessTools.Method(typeof(ChunkTesselator), "BuildExtendedChunkData");

        public readonly ClientMain Game = Bare<ClientMain>();
        public readonly ChunkTesselator Tesselator = Bare<ChunkTesselator>();
        public readonly ClientChunkDataPool Pool;
        public readonly Block[] Blocks;
        public readonly ColorUtil.LightUtil Light;
        readonly Dictionary<long, ClientChunk> chunks = [];
        readonly ClientWorldMap map = Bare<ClientWorldMap>();

        static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        static void Set(object target, string field, object value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);
        public T Get<T>(string field) => (T)AccessTools.Field(typeof(ChunkTesselator), field).GetValue(Tesselator)!;

        public World(Block[] blocks)
        {
            int[] moves = [-34, 1, 34, -1, 1156, -1156];
            for (int i = 0; i < 6; i++) TileSideEnum.MoveIndex[i] = moves[i];

            Blocks = blocks;
            for (int i = 0; i < blocks.Length; i++) blocks[i].BlockId = i;
            Game.Blocks = new BlockList(Game, blocks);
            Game.WorldMap = map;
            Pool = new ClientChunkDataPool(32, Game);
            map.index3dMulX = map.index3dMulZ = 64;
            Set(map, "chunksLock", new object());
            Set(map, "chunks", chunks);
            var empty = ClientChunk.CreateNew(Pool);
            empty.Lighting.FillWithSunlight(22);
            empty.Empty = true;
            Set(map, "EmptyChunk", empty);

            float[] levels = [.. Enumerable.Range(0, 32).Select(i => i / 31f)];
            Light = new ColorUtil.LightUtil(levels, [.. levels.Select(l => l * l)], [.. Enumerable.Range(0, 64).Select(i => (byte)(i * 4))], [.. Enumerable.Range(0, 8).Select(i => (byte)(i * 36))]);
            Set(Tesselator, "game", Game);
            Set(Tesselator, "blocksFast", blocks);
            Set(Tesselator, "lightConverter", Light);
            Set(Tesselator, "tmpPos", new BlockPos(0));
            Set(Tesselator, "currentChunkRgbsExt", new int[ChunkSnapshot.Cells]);
            Set(Tesselator, "currentChunkBlocksExt", new Block[ChunkSnapshot.Cells]);
            Set(Tesselator, "currentChunkFluidBlocksExt", new Block[ChunkSnapshot.Cells]);
            Set(Tesselator, "chunksNearby", new ClientChunk[27]);
            Set(Tesselator, "extendedReadBuffers", Activator.CreateInstance(AccessTools.Inner(AccessTools.TypeByName("Vintagestory.Client.NoObf.ClientChunkData"), "ExtendedReadBuffers"), true)!);
            Set(Tesselator, "currentChunkDraw32", new byte[ChunkSnapshot.Inner]);
            Set(Tesselator, "currentChunkDrawFluids", new byte[ChunkSnapshot.Inner]);
        }

        public ClientChunk Add(int x, int y, int z)
        {
            var chunk = ClientChunk.CreateNew(Pool);
            chunks[MapUtil.Index3dL(Middle + x, Middle + y, Middle + z, 64, 64)] = chunk;
            return chunk;
        }

        public ClientChunk[] Around()
        {
            var around = new ClientChunk[27];
            AccessTools.Method(typeof(ClientWorldMap), "GetNeighbouringChunks").Invoke(map, [around, Middle, Middle, Middle]);
            return around;
        }

        public void Build() =>
            build.Invoke(Tesselator, [chunks[MapUtil.Index3dL(Middle, Middle, Middle, 64, 64)], Middle, Middle, Middle, false]);

        public (bool Fluids, bool Blocks) FindFaces() =>
            (Tesselator.CalculateVisibleFaces_Fluids(false, 160, 160, 160), Tesselator.CalculateVisibleFaces(false, 160, 160, 160));

        public void Read(ChunkSnapshot snapshot, ClientChunk[] around)
        {
            for (int i = 0; i < 27; i++) snapshot.Read(i, (ChunkData)around[i].Data, Blocks, Blocks.Length, Light);
        }
    }

    static Block MakeBlock(Random random, int i)
    {
        var modes = Enum.GetValues<EnumFaceCullMode>();
        EnumDrawType[] drawn = [EnumDrawType.Cube, EnumDrawType.JSON, EnumDrawType.JSONAndSnowLayer, EnumDrawType.JSONAndWater, EnumDrawType.Liquid, EnumDrawType.TopSoil];
        EnumBlockMaterial[] materials = [EnumBlockMaterial.Stone, EnumBlockMaterial.Water, EnumBlockMaterial.Snow, EnumBlockMaterial.Ice];
        var block = i % 3 == 1 ? new BlockGeneric() : new Block();
        block.BlockBehaviors = [];
        block.FaceCullMode = i == 0 ? EnumFaceCullMode.Default : modes[i % modes.Length];
        block.DrawType = i == 0 ? EnumDrawType.Empty : drawn[random.Next(drawn.Length)];
        block.BlockMaterial = i == 0 ? EnumBlockMaterial.Air : materials[random.Next(materials.Length)];
        block.snowLevel = random.Next(4);
        for (int side = 0; side < 6; side++)
        {
            block.SideOpaque[side] = i > 0 && random.Next(3) > 0;
            block.SideSolid[side] = i > 0 && random.Next(3) > 0;
        }
        return block;
    }

    /// <summary>Random land: layers, holes and single blocks, with light, and some of it being lit anew.</summary>
    static World MakeWorld(int seed, int kinds, bool relight = false, bool natural = false)
    {
        var random = new Random(seed);
        var world = new World([.. Enumerable.Range(0, kinds + 1).Select(i => MakeBlock(random, i))]);
        for (int n = 0; n < 27; n++)
        {
            if (n != 13 && random.Next(6) == 0) continue; // not loaded
            var chunk = world.Add(n / 9 - 1, n / 3 % 3 - 1, n % 3 - 1);
            var data = (ChunkData)chunk.Data;
            int some = random.Next(1, kinds + 1);
            for (int i = 0; natural && i < ChunkSnapshot.Inner; i++)
            {
                // Hilly ground in layers, plants and a few ores, sunlight that fades below ground.
                int x = i % 32, z = i / 32 % 32, y = i / 1024, top = 14 + (int)(4 * Math.Sin(x / 6.0) + 3 * Math.Cos(z / 5.0));
                int id = y > top + 1 || (y == top + 1 && random.Next(3) > 0) ? 0 : random.Next(60) == 0 ? 1 + random.Next(kinds) : 1 + Math.Clamp(top + 1 - y, 0, 4) % kinds;
                if (id > 0) data[i] = id;
                int light = Math.Clamp(22 - Math.Max(0, top - y) * 4, 0, 22);
                if (light > 0) data.SetSunlight(i, light);
            }
            if (natural) continue;
            for (int i = 0; i < ChunkSnapshot.Inner; i++)
            {
                int id = random.Next(8) == 0 ? random.Next(some + 1) : i / 1024 < 16 ? 1 + i / 4096 % some : 0;
                if (id > 0) data[i] = id;
                if (random.Next(20) == 0) data.SetFluid(i, random.Next(some + 1));
                if (random.Next(4) == 0) data.SetSunlight(i, random.Next(32));
                if (random.Next(10) == 0) data.SetBlocklight(i, random.Next(32) << 5 | random.Next(64) << 10 | random.Next(8) << 16);
            }
            if (relight && random.Next(2) == 0) for (int i = 0; i < 500; i++) data.SetSunlight_Buffered(random.Next(ChunkSnapshot.Inner), random.Next(32));
        }
        return world;
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(3, 7, true)]
    [InlineData(4, 13, false)]
    [InlineData(5, 40, true)]
    [InlineData(6, 40, false)]
    [InlineData(7, 300, true)]
    [InlineData(8, 12, false, true)]
    public void Snapshot_is_what_the_game_would_have_collected(int seed, int kinds, bool relight, bool natural = false)
    {
        var world = MakeWorld(seed, kinds, relight, natural);
        var snapshot = new ChunkSnapshot();
        world.Read(snapshot, world.Around());
        world.Build();

        Assert.True(snapshot.Blocks.AsSpan().SequenceEqual(world.Get<Block[]>("currentChunkBlocksExt")));
        Assert.True(snapshot.Fluids.AsSpan().SequenceEqual(world.Get<Block[]>("currentChunkFluidBlocksExt")));
        Assert.True(snapshot.Light.AsSpan().SequenceEqual(world.Get<int[]>("currentChunkRgbsExt")));

        var expected = world.FindFaces();
        Assert.True(snapshot.FindFaces(world.Blocks[0]));
        Assert.Equal(expected, (snapshot.AnyFluids, snapshot.AnyBlocks));
        Assert.True(snapshot.Faces.AsSpan().SequenceEqual(world.Get<byte[]>("currentChunkDraw32")));
        Assert.True(snapshot.FluidFaces.AsSpan().SequenceEqual(world.Get<byte[]>("currentChunkDrawFluids")));
        Assert.True(kinds < 7 || natural || snapshot.Faces.Distinct().Count() > 20);
    }

    [Fact]
    public void Blocks_of_removed_mods_count_as_air()
    {
        var world = MakeWorld(8, 5);
        ((ChunkData)world.Around()[13].Data)[7] = 5000;
        ((ChunkData)world.Around()[13].Data).SetFluid(9, 5000);
        var snapshot = new ChunkSnapshot();
        world.Read(snapshot, world.Around());
        world.Build();
        Assert.True(snapshot.Blocks.AsSpan().SequenceEqual(world.Get<Block[]>("currentChunkBlocksExt")));
        Assert.True(snapshot.Fluids.AsSpan().SequenceEqual(world.Get<Block[]>("currentChunkFluidBlocksExt")));
    }

    class LooksAround : Block { public override bool SideIsSolid(BlockPos pos, int side) => pos.X > 0; }
    class AsksForSnow : Block { public override bool AllowSnowCoverage(IWorldAccessor world, BlockPos pos) => world != null; }
    class Merges : Block { public override bool ShouldMergeFace(int side, Block other, int index) => index > 5; }
    class HasSnow : Block { public override float GetSnowLevel(BlockPos pos) => 3; }
    class OnlyInherits : Block;

    [Theory]
    [InlineData(typeof(Block), true)]
    [InlineData(typeof(LooksAround), false)]
    [InlineData(typeof(AsksForSnow), false)]
    [InlineData(typeof(Merges), false)]
    [InlineData(typeof(HasSnow), false)]
    [InlineData(typeof(OnlyInherits), true)]
    public void Blocks_with_code_of_their_own_are_left_to_the_games_thread(Type type, bool harmless)
    {
        Block Make(Type t, EnumFaceCullMode mode, EnumDrawType drawn = EnumDrawType.Cube)
        {
            var block = (Block)Activator.CreateInstance(t)!;
            (block.BlockBehaviors, block.FaceCullMode, block.DrawType) = ([], mode, drawn);
            for (int side = 0; side < 6; side++) block.SideOpaque[side] = drawn == EnumDrawType.JSONAndSnowLayer;
            return block;
        }
        var modes = new Dictionary<Type, EnumFaceCullMode> { [typeof(Merges)] = EnumFaceCullMode.Callback, [typeof(HasSnow)] = EnumFaceCullMode.MergeSnowLayer, [typeof(OnlyInherits)] = EnumFaceCullMode.MergeSnowLayer };
        var around = type == typeof(OnlyInherits) ? type : typeof(Block); // no plain Block, for which a patch is found at once
        var water = Make(around, EnumFaceCullMode.Liquid);
        water.BlockMaterial = EnumBlockMaterial.Water;
        var snowy = Make(around, EnumFaceCullMode.Default, EnumDrawType.JSONAndSnowLayer);
        var world = new World([Make(around, EnumFaceCullMode.Default, EnumDrawType.Empty), Make(type, modes.GetValueOrDefault(type)), water, snowy]);
        var data = (ChunkData)world.Add(0, 0, 0).Data;
        int at = 10 * 1024 + 10 * 32 + 10;
        (data[at], data[at + 1], data[at + 1024]) = (1, 2, 3);

        var snapshot = new ChunkSnapshot();
        world.Read(snapshot, world.Around());
        Assert.Equal(harmless, snapshot.FindFaces(world.Blocks[0]));
    }

    static void Nothing() { }

    [Fact]
    public void Blocks_that_inherit_code_changed_by_a_mod_are_left_to_the_games_thread()
    {
        var harmony = new Harmony("someothermod-snow");
        try
        {
            harmony.Patch(AccessTools.Method(typeof(Block), nameof(Block.GetSnowLevel)), new HarmonyMethod(typeof(ChunkSnapshotTests), nameof(Nothing)));
            Blocks_with_code_of_their_own_are_left_to_the_games_thread(typeof(OnlyInherits), false);
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
        }
    }

    [Fact]
    public void Reading_a_chunk_is_faster_than_in_the_game()
    {
        var world = MakeWorld(9, 12, natural: true);
        var around = world.Around();
        var snapshot = new ChunkSnapshot();
        double Time(Action action)
        {
            for (int i = 0; i < 60; i++) action();
            Thread.Sleep(300);
            for (int i = 0; i < 60; i++) action();
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 60; i++) action();
            return watch.Elapsed.TotalMilliseconds / 60;
        }
        double game = Time(world.Build), mine = Time(() => world.Read(snapshot, around));
        double gameFaces = Time(() => world.FindFaces()), myFaces = Time(() => snapshot.FindFaces(world.Blocks[0]));
        output.WriteLine($"collect: game {game:0.000} ms, here {mine:0.000} ms; faces: game {gameFaces:0.000} ms, here {myFaces:0.000} ms");
#if !DEBUG
        Assert.True(mine < game);
#endif
    }

    // Slots

    static ChunkMeshesPatch.Slot? TakeSoon(ChunkMeshesPatch.Slots slots, int x)
    {
        Thread.Sleep(50);
        return slots.Take(x, 0, 0);
    }

    [Fact]
    public void Prepared_chunks_are_handed_out_and_their_place_is_used_again()
    {
        var prepared = new List<int>();
        var slots = new ChunkMeshesPatch.Slots(4, 1, s => { lock (prepared) prepared.Add(s.X); });
        slots.Want([(1, 0, 0), (2, 0, 0), (3, 0, 0), (4, 0, 0), (5, 0, 0)]);

        Assert.Equal(1, TakeSoon(slots, 1)!.X);
        slots.PutBack();
        Assert.Null(slots.Take(5, 0, 0));
        slots.Want([(2, 0, 0), (3, 0, 0), (4, 0, 0), (5, 0, 0)]);
        Assert.Equal(5, TakeSoon(slots, 5)!.X);
        slots.PutBack();
        Assert.Equal([1, 2, 3, 4, 5], prepared);
    }

    [Fact]
    public void The_chunk_just_taken_from_the_queue_is_not_given_up_when_more_are_looked_for()
    {
        int prepared = 0;
        var slots = new ChunkMeshesPatch.Slots(4, 1, _ => Interlocked.Increment(ref prepared));
        slots.Want([(1, 0, 0), (2, 0, 0)]);
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref prepared) == 2, 5000));
        // The game's thread has taken 1 from the queue, so it is no longer among those that come next.
        slots.Want([(2, 0, 0), (3, 0, 0)], (1, 0, 0));
        Assert.NotNull(slots.Take(1, 0, 0));
        slots.PutBack();
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref prepared) == 3, 5000)); // none twice
    }

    [Fact]
    public void A_change_next_to_a_prepared_chunk_discards_it()
    {
        var slots = new ChunkMeshesPatch.Slots(4, 1, _ => { });
        slots.Want([(1, 0, 0), (9, 0, 0)]);
        Thread.Sleep(50);
        slots.Changed(2, 1, -1);
        slots.Changed(11, 0, 0);
        Assert.Null(slots.Take(1, 0, 0));
        Assert.NotNull(slots.Take(9, 0, 0));
    }

    [Fact]
    public void A_change_while_a_chunk_is_being_prepared_discards_it()
    {
        using ManualResetEventSlim started = new(), go = new();
        var slots = new ChunkMeshesPatch.Slots(2, 1, _ => { started.Set(); go.Wait(); });
        slots.Want([(1, 0, 0)]);
        started.Wait();
        slots.Changed(1, 0, 0);
        Assert.Null(slots.Take(1, 0, 0)); // doesn't wait for a useless result
        go.Set();
        Thread.Sleep(50);
        slots.Want([(1, 0, 0)]);
        Assert.NotNull(TakeSoon(slots, 1));
    }

    [Fact]
    public void A_failure_or_a_busy_helper_leaves_the_chunk_to_the_game()
    {
        using var go = new ManualResetEventSlim();
        var slots = new ChunkMeshesPatch.Slots(4, 1, s =>
        {
            if (s.X == 1) throw new InvalidOperationException();
            go.Wait();
        });
        slots.Want([(1, 0, 0), (2, 0, 0), (3, 0, 0)]);
        Assert.Null(TakeSoon(slots, 1));
        Assert.Null(slots.Take(3, 0, 0)); // not started yet: given back at once
        go.Set();
        Assert.NotNull(slots.Take(2, 0, 0)); // being worked on: waited for
    }

    [Fact]
    public void The_games_thread_prepares_a_chunk_itself_if_no_helper_did()
    {
        var on = new List<Thread>();
        var slots = new ChunkMeshesPatch.Slots(2, 1, s => { on.Add(Thread.CurrentThread); if (s.X == 2) throw new InvalidOperationException(); });
        Assert.Equal(1, slots.Now(1, 0, 0)!.X);
        Assert.Same(slots.InUse, slots.Now(1, 0, 0));
        slots.PutBack();
        Assert.Null(slots.InUse);
        Assert.Null(slots.Now(2, 0, 0));
        Assert.All(on, t => Assert.Same(Thread.CurrentThread, t));
    }

    [Fact]
    public void Helpers_only_start_when_there_is_something_to_prepare()
    {
        var slots = new ChunkMeshesPatch.Slots(2, 1, _ => { });
        slots.Want([]);
        Assert.False(slots.HasHelpers);
        slots.Want([(1, 0, 0)]);
        Assert.True(slots.HasHelpers);
        Thread.Sleep(3500);
        Assert.False(slots.HasHelpers); // and then the world is let go
    }

    /// <summary>The last helper to end lets go of the world, also in the middle of a chunk that the game's thread is building.</summary>
    [Fact]
    public void Helpers_can_end_while_a_chunk_is_being_built()
    {
        var world = new World([new Block { BlockMaterial = EnumBlockMaterial.Air }, new Block()]);
        AccessTools.Field(typeof(ClientMain), "TerrainChunkTesselator").SetValue(world.Game, world.Tesselator);
        var preparer = new ChunkMeshesPatch.Preparer(world.Game);
        var active = AccessTools.Field(typeof(ChunkMeshesPatch), "active");
        var use = AccessTools.PropertySetter(typeof(ChunkMeshesPatch.Slots), "InUse").CreateDelegate<Action<ChunkMeshesPatch.Slots, ChunkMeshesPatch.Slot?>>();
        var afterFaces = AccessTools.Method(typeof(ChunkMeshesPatch), "AfterFaces").CreateDelegate<Action<ChunkTesselator, bool>>();
        var before = active.GetValue(null);
        bool done = false;
        var ending = new Thread(() => { while (!Volatile.Read(ref done)) { preparer.LetGo(); Volatile.Write(ref chunkMeshesActive(), preparer); } }) { IsBackground = true };
        try
        {
            Volatile.Write(ref chunkMeshesActive(), preparer);
            ending.Start();
            var slot = new ChunkMeshesPatch.Slot();
            var until = Stopwatch.StartNew();
            while (until.ElapsedMilliseconds < 1500)
            {
                use(preparer, slot);
                afterFaces(world.Tesselator, true);
            }
        }
        finally
        {
            Volatile.Write(ref done, true);
            ending.Join();
            active.SetValue(null, before);
        }
    }

    static readonly AccessTools.FieldRef<ChunkMeshesPatch.Preparer?> chunkMeshesActive = AccessTools.StaticFieldRefAccess<ChunkMeshesPatch.Preparer?>(AccessTools.Field(typeof(ChunkMeshesPatch), "active"));

    /// <summary>
    /// The game puts chunks into these queues while it holds the lock of all chunks, for example when a door in a chunk that is just being replaced
    /// starts to move. If looking ahead waited for that lock while holding a queue, both would wait forever.
    /// </summary>
    [Theory]
    [InlineData("dirtyChunks")]
    [InlineData("dirtyChunksPriority")]
    public void Looking_ahead_never_holds_a_queue_while_it_waits_for_the_chunks(string queueName)
    {
        var world = new World([new Block { BlockMaterial = EnumBlockMaterial.Air }, new Block()]);
        foreach (var name in new[] { "dirtyChunks", "dirtyChunksPriority" })
        {
            AccessTools.Field(typeof(ClientMain), name).SetValue(world.Game, new UniqueQueue<long>());
            AccessTools.Field(typeof(ClientMain), name + "Lock").SetValue(world.Game, new object());
        }
        var queue = (UniqueQueue<long>)AccessTools.Field(typeof(ClientMain), queueName).GetValue(world.Game)!;
        object queueLock = AccessTools.Field(typeof(ClientMain), queueName + "Lock").GetValue(world.Game)!, chunksLock = AccessTools.Field(typeof(ClientWorldMap), "chunksLock").GetValue(world.Game.WorldMap)!;
        AccessTools.Field(typeof(WorldMap), "chunkMapSizeY").SetValue(world.Game.WorldMap, 8);
        for (int i = 1; i <= 3; i++) queue.Enqueue(MapUtil.Index3dL(i, 1, 1, 64, 64));
        var preparer = new ChunkMeshesPatch.Preparer(world.Game);
        var looking = new Thread(() => preparer.LookAhead(default)) { IsBackground = true };
        bool gotIt;
        lock (chunksLock)
        {
            looking.Start();
            // Until it waits for the chunks.
            Assert.True(SpinWait.SpinUntil(() => (looking.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000), "it never looked up a chunk");
            gotIt = Monitor.TryEnter(queueLock, 1000);
            if (gotIt) Monitor.Exit(queueLock);
        }
        Assert.True(looking.Join(5000));
        Assert.True(gotIt, $"{queueName} was held while waiting for the chunks");
    }

    [Fact]
    public void Client_patches_find_the_code_they_change()
    {
        var harmony = new Harmony("mikefix-tests-chunk-meshes");
        ChunkMeshesPatch.Apply(harmony);
        // With fewer than four cores there is nobody to help, and the game stays as it is.
        Assert.Equal(Environment.ProcessorCount < 4 ? 0 : 8, Harmony.GetAllPatchedMethods().Count(m => Harmony.GetPatchInfo(m).Owners.Contains(harmony.Id)));
        harmony.UnpatchAll(harmony.Id);
    }
}
