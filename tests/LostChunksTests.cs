using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using MikeFix;
using Vintagestory.API.Client;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Xunit;

namespace MikeFix.Tests;

/// <summary>While the client notes many new lights at once, its chunk thread pauses, and used to lose the chunk it had just taken from its queue.</summary>
[Collection("config")]
public class LostChunksTests : IDisposable
{
    const int Size = 64;
    static readonly string[] queues = ["dirtyChunksPriority", "dirtyChunks", "dirtyChunksLast"];
    static Action<long>? onChunk;

    readonly Harmony harmony = new("test.lost-chunks");
    readonly Harmony test = new("test.lost-chunks.test");
    readonly bool before = MF.Config.DrawChunksAfterPause;
    readonly ClientMain game = Bare<ClientMain>();
    readonly ChunkTesselatorManager manager = Bare<ChunkTesselatorManager>();

    static T Bare<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
    static void Set(object target, string field, object? value) => AccessTools.Field(target.GetType(), field).SetValue(target, value);

    public LostChunksTests()
    {
        var tesselator = Bare<ChunkTesselator>();
        Set(tesselator, "started", true);
        Set(game, "TerrainChunkTesselator", tesselator);
        Set(game, "frustumCuller", Bare<FrustumCulling>());
        var map = Bare<ClientWorldMap>();
        Set(map, "index3dMulX", Size);
        Set(map, "index3dMulZ", Size);
        Set(game, "WorldMap", map);
        foreach (string name in queues)
        {
            Set(game, name, new UniqueQueue<long>());
            Set(game, name + "Lock", new object());
        }
        game.ShouldTesselateTerrain = true;
        Set(manager, "game", game);
        Set(manager, "chunkPos", new Vec3i());
        test.Patch(AccessTools.Method(typeof(ChunkTesselatorManager), nameof(ChunkTesselatorManager.TesselateChunk)), prefix: new HarmonyMethod(typeof(LostChunksTests), nameof(Instead)));
    }

    public void Dispose()
    {
        onChunk = null;
        harmony.UnpatchAll(harmony.Id);
        test.UnpatchAll(test.Id);
        MF.Config.DrawChunksAfterPause = before;
    }

    static bool Instead(int chunkX, int chunkY, int chunkZ, ref int __result)
    {
        __result = 1;
        onChunk?.Invoke(MapUtil.Index3dL(chunkX, chunkY, chunkZ, Size, Size));
        return false;
    }

    UniqueQueue<long> Queue(string name) => (UniqueQueue<long>)AccessTools.Field(typeof(ClientMain), name).GetValue(game)!;

    /// <summary>Lets the thread go over four chunks, with a pause that begins while it is at the second. Gives the chunks that are neither drawn nor still waiting.</summary>
    long[] LostIn(string queue, int pauseMs, bool edges = false)
    {
        long[] chunks = [.. Enumerable.Range(1, 4).Select(i => MapUtil.Index3dL(i, 2, 3, Size, Size))];
        foreach (long chunk in chunks) Queue(queue).Enqueue(edges ? chunk | long.MinValue : chunk);
        var drawn = new List<long>();
        Thread? lights = null;
        onChunk = chunk =>
        {
            drawn.Add(chunk);
            if (drawn.Count != 2 || lights != null) return;
            game.ShouldTesselateTerrain = false;
            lights = new Thread(() =>
            {
                Thread.Sleep(pauseMs);
                game.ShouldTesselateTerrain = true;
            });
            lights.Start();
        };
        manager.OnSeperateThreadGameTick(0);
        lights!.Join();
        return [.. chunks.Where(c => !drawn.Contains(c) && !Queue(queue).Contains(c) && !Queue(queue).Contains(c | long.MinValue))];
    }

    /// <summary>If this fails, the game no longer makes the mistake, and the feature can go.</summary>
    [Theory]
    [InlineData("dirtyChunksPriority")]
    [InlineData("dirtyChunks")]
    [InlineData("dirtyChunksLast")]
    public void The_game_loses_a_chunk(string queue) => Assert.Single(LostIn(queue, 20));

    [Theory]
    [InlineData("dirtyChunksPriority", false)]
    [InlineData("dirtyChunks", false)]
    [InlineData("dirtyChunks", true)]
    [InlineData("dirtyChunksLast", false)]
    public void No_chunk_is_lost(string queue, bool edges)
    {
        MF.Config.DrawChunksAfterPause = true;
        LostChunksPatch.Apply(harmony);
        Assert.Empty(LostIn(queue, 20, edges));
    }

    [Fact]
    public void Off_it_is_the_games_way()
    {
        MF.Config.DrawChunksAfterPause = false;
        LostChunksPatch.Apply(harmony);
        Assert.Single(LostIn("dirtyChunks", 20));
    }

    /// <summary>A world that is being closed pauses the thread for good.</summary>
    [Fact]
    public void A_closing_world_is_not_waited_for()
    {
        MF.Config.DrawChunksAfterPause = true;
        game.ShouldTesselateTerrain = false;
        game.threadsShouldExit = true;
        long start = Environment.TickCount64;
        Assert.False(LostChunksPatch.GoOn(game, 7, 1));
        Assert.InRange(Environment.TickCount64 - start, 0, 40);
    }

    /// <summary>Another mod may pause for longer. Nothing is drawn while it does, and the thread doesn't stand still for it, but the chunk is still there afterwards.</summary>
    [Theory]
    [InlineData("dirtyChunksPriority", false)]
    [InlineData("dirtyChunksPriority", true)]
    [InlineData("dirtyChunks", false)]
    [InlineData("dirtyChunks", true)]
    [InlineData("dirtyChunksLast", false)]
    public void In_a_long_pause_the_chunk_goes_back_to_its_queue(string queue, bool edges)
    {
        MF.Config.DrawChunksAfterPause = true;
        LostChunksPatch.Apply(harmony);
        long[] chunks = [.. Enumerable.Range(1, 4).Select(i => MapUtil.Index3dL(i, 2, 3, Size, Size) | (edges ? long.MinValue : 0))];
        foreach (long chunk in chunks) Queue(queue).Enqueue(chunk);
        int drawn = 0;
        onChunk = _ => { if (++drawn == 2) game.ShouldTesselateTerrain = false; };
        long start = Environment.TickCount64;
        manager.OnSeperateThreadGameTick(0);
        manager.OnSeperateThreadGameTick(0);
        Assert.InRange(Environment.TickCount64 - start, 30, 1000);
        Assert.Equal(2, drawn);
        Assert.Equal(chunks[2..].Order(), Queue(queue).Order());
        game.ShouldTesselateTerrain = true;
        manager.OnSeperateThreadGameTick(0);
        Assert.Equal(4, drawn);
        Assert.Equal(0, Queue(queue).Count);
    }
}
