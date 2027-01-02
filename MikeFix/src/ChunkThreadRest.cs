using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// Columns at the edge of generated land wait in the queue for neighbours that nobody asked for. While any do, the
/// server's chunk thread never sleeps and keeps one core busy for good. This gives it the game's own pause for
/// an empty queue once a few looks in a row found nothing to do. What it does, and in which order, stays the same.
/// </summary>
internal static class ChunkThreadRestPatch
{
    const long AwakeMs = 20;

    /// <summary>
    /// What the thread waits for often comes from the main thread, once per tick. Without players the game lets its threads sleep for a
    /// whole tick at a time, and resting between two ticks then made new land take twice as long. So stay awake for a few of them.
    /// </summary>
    const int AwakeSleeps = 3;

    static readonly AccessTools.FieldRef<object, ServerMain> serverOf = AccessTools.FieldRefAccess<ServerMain>(System, "server");
    static readonly AccessTools.FieldRef<ServerMain, UniqueQueue<ClientChunkRequest>> requestsOf = AccessTools.FieldRefAccess<ServerMain, UniqueQueue<ClientChunkRequest>>("requestedChunkColumns");
    static readonly AccessTools.FieldRef<ServerMain, ConcurrentQueue<KeyValuePair<HorRectanglei, ChunkLoadOptions>>> fastRequestsOf =
        AccessTools.FieldRefAccess<ServerMain, ConcurrentQueue<KeyValuePair<HorRectanglei, ChunkLoadOptions>>>("fastChunkQueue");
    static readonly ConditionalWeakTable<object, StrongBox<long>> lastProgress = new();

    internal static Type System => AccessTools.TypeByName("Vintagestory.Server.ServerSystemSupplyChunks");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(System, "tryLoadOrGenerateChunkColumnsInQueue"), postfix: new HarmonyMethod(typeof(ChunkThreadRestPatch), nameof(AfterStep)));
        harmony.Patch(AccessTools.Method(System, "GetUpdateInterval"), postfix: new HarmonyMethod(typeof(ChunkThreadRestPatch), nameof(AfterInterval)));
    }

    static void AfterStep(object __instance, bool __result)
    {
        if (__result) lastProgress.GetOrCreateValue(__instance).Value = Environment.TickCount64;
    }

    static void AfterInterval(object __instance, ref int __result)
    {
        if (__result >= 0 || !MF.Config.RestIdleChunkThread) return;
        var server = serverOf(__instance);
        bool waiting = requestsOf(server).Count > 0 || !fastRequestsOf(server).IsEmpty;
        __result = Interval(__result, waiting, Environment.TickCount64, lastProgress.GetOrCreateValue(__instance).Value, ServerThread.SleepMs);
    }

    /// <summary>Milliseconds until the next look. The game's -1 means at once, without sleeping.</summary>
    public static int Interval(int game, bool requestsWaiting, long now, long lastProgress, int sleepMs) =>
        game >= 0 || requestsWaiting || now - lastProgress < Math.Max(AwakeMs, AwakeSleeps * sleepMs) ? game : MagicNum.ChunkThreadTickTime;
}
