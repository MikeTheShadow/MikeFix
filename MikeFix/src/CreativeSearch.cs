using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// For the search in the creative inventory, the game writes the description of every item on another thread. It begins when the player's data arrives, which is before mods
/// have worked through the loaded blocks and items (AssetsFinalize). A mod that fills a list there which it also looks into for descriptions can crash the game that way,
/// as TraitRestrictions 1.2.0 did. Here that waits until every mod is done. Until then the search finds nothing by description, as in the game while it is still at it.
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
    static readonly AccessTools.FieldRef<ClientSystem, ClientMain> gameOf = AccessTools.FieldRefAccess<ClientSystem, ClientMain>("game");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "HandleLevelFinalize") ?? throw new MissingMethodException("ClientSystemStartup.HandleLevelFinalize"),
            finalizer: new HarmonyMethod(typeof(CreativeSearchPatch), nameof(Loaded)));
        harmony.Patch(AccessTools.Method(typeof(CreativeTabs), "CreateSearchCache") ?? throw new MissingMethodException("CreativeTabs.CreateSearchCache"),
            prefix: new HarmonyMethod(typeof(CreativeSearchPatch), nameof(Prefix)));
    }

    static readonly Action<CreativeTabs, IWorldAccessor> create = AccessTools.Method(typeof(CreativeTabs), "CreateSearchCache").CreateDelegate<Action<CreativeTabs, IWorldAccessor>>();

    static bool Prefix(CreativeTabs __instance, IWorldAccessor world) =>
        !MF.Config.PrepareCreativeSearchLater || !Patches.IsOn(Name) || !Wait(world, () => create(__instance, world));

    /// <summary>A finalizer, as it also has to run if a mod fails while it finishes loading.</summary>
    static void Loaded(ClientSystemStartup __instance)
    {
        if (gameOf(__instance) is { } game) Finished(game, work => TyronThreadPool.QueueTask(work, "mikefix-creative-search"));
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
