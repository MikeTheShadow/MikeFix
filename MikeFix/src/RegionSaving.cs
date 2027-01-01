using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// An autosave stops the server while it packs every loaded map region, usually all of them, because the weather stores its state in each. They are packed on all cores here.
/// What is written, when and by whom stays the game's.
/// </summary>
internal static class RegionSavingPatch
{
    static readonly Type saving = AccessTools.TypeByName("Vintagestory.Server.ServerSystemLoadAndSaveGame");
    static readonly AccessTools.FieldRef<object, ServerMain> serverOf = AccessTools.FieldRefAccess<ServerMain>(saving, "server");
    static readonly AccessTools.FieldRef<object, ChunkServerThread> threadOf = AccessTools.FieldRefAccess<ChunkServerThread>(saving, "chunkthread");
    static readonly AccessTools.FieldRef<ChunkServerThread, GameDatabase> databaseOf = AccessTools.FieldRefAccess<ChunkServerThread, GameDatabase>("gameDatabase");
    static readonly AccessTools.FieldRef<ServerMain, ConcurrentDictionary<long, ServerMapRegion>> regionsOf = AccessTools.FieldRefAccess<ServerMain, ConcurrentDictionary<long, ServerMapRegion>>("loadedMapRegions");

    static readonly MethodBase saveRegions = AccessTools.Method(saving, "SaveAllDirtyMapRegions") ?? throw new MissingMethodException("ServerSystemLoadAndSaveGame.SaveAllDirtyMapRegions");
    /// <summary>And how a region is packed: what another mod adds there may not be made for several threads.</summary>
    static readonly GameMethod gameSaves = new(nameof(MikeFixConfig.PackRegionsOnAllCores), saveRegions, AccessTools.Method(typeof(ServerMapRegion), nameof(ServerMapRegion.ToBytes), [typeof(FastMemoryStream)]) ?? throw new MissingMethodException("ServerMapRegion.ToBytes"));

    public static void Apply(Harmony harmony) => harmony.Patch(saveRegions, prefix: new HarmonyMethod(typeof(RegionSavingPatch), nameof(SaveRegions)));

    static bool SaveRegions(object __instance, ref int __result)
    {
        if (!MF.Config.PackRegionsOnAllCores || !gameSaves.IsUnchanged) return true;
        var server = serverOf(__instance);
        var dirty = regionsOf(server).Where(r => r.Value.DirtyForSaving).ToArray();
        // If one can't be packed, the game packs them itself, and does with the error what it does with errors.
        if (Pack([.. dirty.Select(r => r.Value)]) is not { } packed) return true;
        Write(databaseOf(threadOf(__instance)), dirty.Select((r, i) => new DbChunk { Position = server.WorldMap.MapRegionPosFromIndex2D(r.Key), Data = packed[i] }).ToList());
        __result = dirty.Length;
        return false;
    }

    /// <summary>The game keeps what it has unloaded since the last save apart. That is older than what is loaded.</summary>
    internal static void Write(GameDatabase database, List<DbChunk> regions)
    {
        database.MoveStageMapRegions();
        database.SetMapRegions(regions);
    }

    /// <summary>In the order they came in. Null if one couldn't be packed; all are marked as changed again then.</summary>
    internal static byte[][]? Pack(ServerMapRegion[] regions)
    {
        var packed = new byte[regions.Length][];
        // Marked as saved before they are packed, as the game does it: a change that comes in meanwhile marks them again.
        foreach (var region in regions) region.DirtyForSaving = false;
        try
        {
            void One(int i) { using var stream = new FastMemoryStream(); packed[i] = regions[i].ToBytes(stream); }
            if (regions.Length > 0) One(0); // alone, because the first one ever makes the code that packs them
            Threads.For(regions.Length - 1, i => One(i + 1));
            return packed;
        }
        catch (Exception)
        {
            foreach (var region in regions) region.DirtyForSaving = true;
            return null;
        }
    }
}

/// <summary>Before it saves, the server waits until all its other threads have stopped, and looks only every 10 ms whether they have. They usually need two or three.</summary>
internal static class PauseSoonerPatch
{
    const int GameWaits = 10, SoonerFor = 50;

    /// <summary>How long this thread has slept since it last asked for a pause, and how much of that has been counted.</summary>
    [ThreadStatic] static double slept;
    [ThreadStatic] static int counted;

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(ServerMain), nameof(ServerMain.Suspend)) ?? throw new MissingMethodException("ServerMain.Suspend"),
            prefix: new HarmonyMethod(typeof(PauseSoonerPatch), nameof(Begin)), transpiler: new HarmonyMethod(typeof(PauseSoonerPatch), nameof(Transpiler)));

    static void Begin() { slept = 0; counted = 0; }

    /// <summary>Thread.Sleep(10); maxWaitMilliseconds -= 10; becomes maxWaitMilliseconds -= Wait().</summary>
    internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var all = instructions.ToList();
        var sleep = AccessTools.Method(typeof(Thread), nameof(Thread.Sleep), [typeof(int)]);
        int found = 0;
        for (int i = 1; i + 4 < all.Count; i++)
        {
            if (!all[i].Calls(sleep) || !all[i - 1].LoadsConstant(GameWaits) || !all[i + 1].IsLdarg(2) || !all[i + 2].LoadsConstant(GameWaits) || all[i + 3].opcode != System.Reflection.Emit.OpCodes.Sub) continue;
            found++;
            (all[i - 1].opcode, all[i - 1].operand) = (System.Reflection.Emit.OpCodes.Nop, null);
            (all[i].opcode, all[i].operand) = (System.Reflection.Emit.OpCodes.Nop, null);
            (all[i + 2].opcode, all[i + 2].operand) = (System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PauseSoonerPatch), nameof(Wait)));
        }
        if (found != 1) throw new InvalidOperationException($"expected 1 wait in ServerMain.Suspend, found {found}");
        return all;
    }

    /// <returns>
    /// What counts as waited: whole milliseconds that were really slept, and never more than the game would count for a sleep. A sleep of 1 ms can be over in half of one or take 16 on Windows,
    /// and any sleep takes long while memory is being cleaned up. So the server never gives up sooner than without this.
    /// </returns>
    internal static int Wait()
    {
        if (!MF.Config.NoticePauseSooner || counted >= SoonerFor) { Thread.Sleep(GameWaits); return GameWaits; }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        Thread.Sleep(1);
        return Count(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    internal static int Count(double milliseconds)
    {
        slept += Math.Min(milliseconds, GameWaits);
        int now = (int)slept - counted;
        counted += now;
        return now;
    }
}
