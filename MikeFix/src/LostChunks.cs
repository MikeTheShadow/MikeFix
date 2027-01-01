using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The client pauses the thread that draws chunks for a moment while it notes many changed lights at once. That thread takes a chunk from its queue first and only then looks
/// whether it is paused. If it is, the chunk is neither drawn nor put back, and since it still counts as waiting, nothing asks for it again: a hole in the land, or a chunk
/// that shows old blocks, until something else changes there. Here, the thread waits for the end of the pause and then draws that chunk, or puts it back if that takes long.
/// </summary>
internal static class LostChunksPatch
{
    /// <summary>The pause is over within microseconds. If it isn't, perhaps another mod has made it, and the chunk goes back to its queue. It loses its place there, so a short wait is better.</summary>
    const int LongestWaitMs = 50;

    /// <summary>In the order in which the thread goes through them.</summary>
    static readonly string[] queueNames = ["dirtyChunksPriority", "dirtyChunks", "dirtyChunksLast"];
    static readonly AccessTools.FieldRef<ClientMain, UniqueQueue<long>>[] queueOf = [.. queueNames.Select(name => AccessTools.FieldRefAccess<ClientMain, UniqueQueue<long>>(name))];
    static readonly AccessTools.FieldRef<ClientMain, object>[] lockOf = [.. queueNames.Select(name => AccessTools.FieldRefAccess<ClientMain, object>(name + "Lock"))];

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(ChunkTesselatorManager), nameof(ChunkTesselatorManager.OnSeperateThreadGameTick)),
            transpiler: new HarmonyMethod(typeof(LostChunksPatch), nameof(Transpiler)));

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var paused = AccessTools.Field(typeof(ClientMain), nameof(ClientMain.ShouldTesselateTerrain));
        var dequeue = AccessTools.Method(typeof(UniqueQueue<long>), nameof(UniqueQueue<long>.Dequeue));
        FieldInfo[] queues = [.. queueNames.Select(name => AccessTools.Field(typeof(ClientMain), name))];
        int found = 0, queue = -1;
        bool taken = false;
        CodeInstruction? chunk = null; // what reads the chunk just taken
        foreach (var ins in instructions)
        {
            if (ins.opcode == OpCodes.Ldfld && Array.IndexOf(queues, ins.operand) is >= 0 and var which) queue = which;
            if (taken) chunk = ins.IsStloc() ? CodeInstruction.LoadLocal(ins.LocalIndex()) : throw new InvalidOperationException("expected the chunk to be kept in a variable");
            taken = ins.Calls(dequeue);
            // The first look comes before anything is taken from a queue.
            if (ins.opcode == OpCodes.Ldfld && Equals(ins.operand, paused) && found++ > 0)
            {
                if (chunk == null || queue != found - 2) throw new InvalidOperationException($"look {found} doesn't belong to queue {queue}");
                yield return chunk.Clone().WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Ldc_I4, queue);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LostChunksPatch), nameof(GoOn)));
            }
            else yield return ins;
        }
        if (found != 4) throw new InvalidOperationException($"expected 4 looks at ShouldTesselateTerrain, found {found}");
    }

    /// <summary>Whether the chunk just taken from a queue is to be drawn now. If not, it is back in its queue. No lock is held here, so the one who notes the lights never waits for this.</summary>
    internal static bool GoOn(ClientMain game, long chunk, int queue)
    {
        if (Volatile.Read(ref game.ShouldTesselateTerrain)) return true;
        if (!MF.Config.DrawChunksAfterPause) return false;
        long until = Environment.TickCount64 + LongestWaitMs;
        var wait = new SpinWait();
        // A world that is being closed pauses the thread for good.
        while (!Volatile.Read(ref game.threadsShouldExit) && Environment.TickCount64 <= until)
        {
            if (Volatile.Read(ref game.ShouldTesselateTerrain)) return true;
            wait.SpinOnce();
        }
        // As the game does with a chunk that it can't draw yet.
        lock (lockOf[queue](game)) queueOf[queue](game).Enqueue(chunk);
        return false;
    }
}
