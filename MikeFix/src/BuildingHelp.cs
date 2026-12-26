using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Boats and waterwheels that are built in stages show what the next stage needs. To find out which items that could be, the game goes through every block and
/// item for each material, and with a boat in view it does so about three times a second. The answer only depends on the stage and on the materials that were
/// chosen before (which wood), so it stands until one of them changes.
/// </summary>
internal static class BuildingHelpPatch
{
    sealed class Known
    {
        public ConstructionStage[]? Stages;
        public int Stage;
        public KeyValuePair<string, string>[] Chosen = [];
        public WorldInteraction[]? Help;

        public bool Fits(RightClickConstruction of, WorldInteraction[]? shown)
        {
            // What it shows is compared too: if anything else has set it, the game has to work it out again.
            if (Help == null || !ReferenceEquals(Help, shown) || !ReferenceEquals(Stages, of.Stages) || Stage != of.CurrentCompletedStage || Chosen.Length != of.StoredWildCards.Count) return false;
            foreach (var (key, value) in Chosen)
                if (!of.StoredWildCards.TryGetValue(key, out var now) || now != value) return false;
            return true;
        }
    }

    // Goes away together with the boat.
    static readonly ConditionalWeakTable<RightClickConstruction, Known> known = new();
    static readonly AccessTools.FieldRef<RightClickConstruction, WorldInteraction[]?> help = AccessTools.FieldRefAccess<RightClickConstruction, WorldInteraction[]?>("nextConstructWis");

    static readonly System.Reflection.MethodBase search = AccessTools.Method(typeof(RightClickConstruction), "GenInteractionHelp") ?? throw new MissingMethodException("RightClickConstruction.GenInteractionHelp");
    /// <summary>If another mod changes what is shown, that may depend on more than we compare.</summary>
    static readonly GameMethod game = new(nameof(MikeFixConfig.RememberBuildingHelp), search);

    public static void Apply(Harmony harmony) => harmony.Patch(search,
            prefix: new HarmonyMethod(typeof(BuildingHelpPatch), nameof(Prefix)), postfix: new HarmonyMethod(typeof(BuildingHelpPatch), nameof(Postfix)));

    static bool Prefix(RightClickConstruction __instance, out WorldInteraction[]? __state)
    {
        __state = help(__instance);
        return !MF.Config.RememberBuildingHelp || !known.TryGetValue(__instance, out var before) || !before.Fits(__instance, __state) || !game.IsUnchanged;
    }

    static void Postfix(RightClickConstruction __instance, WorldInteraction[]? __state, bool __runOriginal)
    {
        if (!__runOriginal || !MF.Config.RememberBuildingHelp) return;
        // If a material doesn't exist, the game leaves the help of the stage before. That is no answer, so it is asked again. Without any help there was nothing to search.
        if (help(__instance) is not { } now || ReferenceEquals(now, __state)) { known.Remove(__instance); return; }
        known.AddOrUpdate(__instance, new Known { Stages = __instance.Stages, Stage = __instance.CurrentCompletedStage, Chosen = [.. __instance.StoredWildCards], Help = now });
    }
}
