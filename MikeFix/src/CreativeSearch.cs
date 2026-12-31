using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// For the search in the creative inventory, the game writes the description of every item on another thread. It begins when the player's data arrives, which is before mods
/// have worked through the loaded blocks and items (AssetsFinalize). A mod that fills a list there which it also looks into for descriptions can crash the game that way,
/// as TraitRestrictions 1.2.0 did. Here that waits until every mod is done. Until then the search finds nothing by description, as in the game while it is still at it.
/// Descriptions may use patterns the game gives one second to match. Compacting the memory stops all threads for longer than that, which crashed the game with
/// Smithing Plus, so that waits for <see cref="Running"/>.
/// </summary>
internal static class CreativeSearchPatch
{
    internal const string Name = "creative search";

    sealed class Loading
    {
        public bool Done;
        public readonly List<Action> Waiting = [];
    }

    static readonly ConditionalWeakTable<object, Loading> worlds = new();
    // Set in Apply: if one of them is missing in another version of the game, only this feature may fail, and not Running, which is asked for either way.
    static AccessTools.FieldRef<ClientSystem, ClientMain> gameOf = null!;
    static Action<CreativeTabs, IWorldAccessor> create = null!;

    public static void Apply(Harmony harmony)
    {
        var search = AccessTools.Method(typeof(CreativeTabs), "CreateSearchCache") ?? throw new MissingMethodException("CreativeTabs.CreateSearchCache");
        create = search.CreateDelegate<Action<CreativeTabs, IWorldAccessor>>();
        gameOf = AccessTools.FieldRefAccess<ClientSystem, ClientMain>("game");
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "HandleLevelFinalize") ?? throw new MissingMethodException("ClientSystemStartup.HandleLevelFinalize"),
            finalizer: new HarmonyMethod(typeof(CreativeSearchPatch), nameof(Loaded)));
        harmony.Patch(search,
            prefix: new HarmonyMethod(typeof(CreativeSearchPatch), nameof(Prefix)), finalizer: new HarmonyMethod(typeof(CreativeSearchPatch), nameof(Finalizer)));
    }

    static int running;

    /// <summary>Whether descriptions are being written, or are about to be.</summary>
    internal static bool Running => Volatile.Read(ref running) > 0;

    internal static bool Prefix(CreativeTabs __instance, IWorldAccessor world, out bool __state)
    {
        __state = !MF.Config.PrepareCreativeSearchLater || !Patches.IsOn(Name) || !Wait(world, () => create(__instance, world));
        if (__state) Interlocked.Increment(ref running);
        return __state;
    }

    /// <summary>A finalizer, as it also has to run if a description fails.</summary>
    internal static void Finalizer(bool __state)
    {
        if (__state) Interlocked.Decrement(ref running);
    }

    /// <summary>Counts as running from now on, as it can take a while until a thread is free for it.</summary>
    internal static Action Counted(Action work)
    {
        Interlocked.Increment(ref running);
        return () =>
        {
            try { work(); }
            finally { Interlocked.Decrement(ref running); }
        };
    }

    /// <summary>A finalizer, as it also has to run if a mod fails while it finishes loading.</summary>
    static void Loaded(ClientSystemStartup __instance)
    {
        if (gameOf(__instance) is { } game) Finished(game, work => TyronThreadPool.QueueTask(Counted(work), "mikefix-creative-search"));
    }

    /// <returns>False if the world is loaded, so there is nothing to wait for.</returns>
    internal static bool Wait(object world, Action work)
    {
        var loading = worlds.GetOrCreateValue(world);
        lock (loading)
        {
            if (loading.Done) return false;
            loading.Waiting.Add(work);
            return true;
        }
    }

    internal static void Finished(object world, Action<Action> run)
    {
        var loading = worlds.GetOrCreateValue(world);
        Action[] waiting;
        lock (loading)
        {
            loading.Done = true;
            waiting = [.. loading.Waiting];
            loading.Waiting.Clear();
        }
        foreach (var work in waiting) run(work);
    }
}
