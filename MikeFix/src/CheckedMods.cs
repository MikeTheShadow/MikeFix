using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace MikeFix;

/// <summary>
/// Patches of other mods that were read and compared with a feature of ours: both do their part, and the result is the same as without ours. Only for exactly
/// the code that was read, with all it calls in that mod. After an update that changes it, the feature makes way again until somebody has looked.
/// To add one: read the patch, make sure of the reason given here, then add its <see cref="KnownCode.FingerprintWithCalled"/>.
/// </summary>
internal static class CheckedMods
{
    /// <param name="Owner">The name under which the mod patches.</param>
    /// <param name="Method">The game's method, as in the log.</param>
    /// <param name="Patch">The mod's method, with its class.</param>
    /// <param name="Takes">Its parameters, as Harmony goes by their names.</param>
    internal sealed record Entry(string Owner, string Method, HarmonyPatchType Kind, string Patch, string Fingerprint, string Takes, params string[] Features);

    internal static Entry[] Known =
    [
        // Toolsmith 1.2.20. Only acts on two stacks of the same item, and then compares more of their attributes than the game, not fewer. All that ours needs is
        // that stacks of different items, or with attributes that the game tells apart, are never equal.
        new("toolsmith", "CollectibleObject.Equals", HarmonyPatchType.Prefix, "Toolsmith.ToolTinkering.ToolTinkeringCraftingPatches.EqualsModularPartPrefix", "6CB75796F0698836", "Boolean (ItemStack thisStack, ItemStack otherStack, Boolean& __result, String[] ignoreAttributeSubTrees)",
            nameof(MikeFixConfig.SpeedUpCrafting), nameof(MikeFixConfig.SpeedUpHandbookRecipes), nameof(MikeFixConfig.NarrowHandbookPages)),
        // XLib Fork 1.0.44. Takes away the trait that a recipe asks for while it is compared, if the player has it from a skill. Our search doesn't look at traits, and
        // the game's method, with these patches, still decides about each recipe it finds.
        new("XEffectsPatch", "GridRecipe.Matches", HarmonyPatchType.Prefix, "XLib.XLeveling.GridRecipeTraitPatch.Prefix", "B43E5FD09A77C831", "Void (GridRecipe __instance, IPlayer forPlayer, String& __state)", nameof(MikeFixConfig.SpeedUpCrafting)),
        new("XEffectsPatch", "GridRecipe.Matches", HarmonyPatchType.Postfix, "XLib.XLeveling.GridRecipeTraitPatch.Postfix", "9FC0FF9232736C38", "Void (GridRecipe __instance, String __state)", nameof(MikeFixConfig.SpeedUpCrafting)),
        new("XEffectsPatch", "GridRecipe.Matches", HarmonyPatchType.Finalizer, "XLib.XLeveling.GridRecipeTraitPatch.Finalizer", "B0A46768C751998A", "Exception (GridRecipe __instance, String __state, Exception __exception)", nameof(MikeFixConfig.SpeedUpCrafting)),
    ];

    static readonly ConcurrentDictionary<(MethodInfo Patch, string Fingerprint), bool> same = new();

    /// <summary>Whether all that this mod has done to the method is known to go together with the feature.</summary>
    public static bool Accepts(string feature, MethodBase method, string owner, IReadOnlyCollection<(HarmonyPatchType Kind, MethodInfo? Method)> patches)
    {
        string name = KnownCode.Name(method);
        var known = Known.Where(e => e.Owner == owner && e.Method == name && e.Features.Contains(feature)).ToList();
        // All of them and each once: what one patch changes, another may have to put back.
        return known.Count > 0 && known.Count == patches.Count && known.All(e => patches.Any(p => p.Method is { } patch && e.Kind == p.Kind
            && e.Patch == patch.DeclaringType?.FullName + "." + patch.Name && e.Takes == Parameters(patch) && same.GetOrAdd((patch, e.Fingerprint), k => KnownCode.IsSame(k.Patch, k.Fingerprint))));
    }

    /// <summary>
    /// Patches that only make threads take turns at a map of new land, by their owner. Nobody has read these. From outside it can be seen that they return nothing and take
    /// neither the numbers that the method is called with nor its result, and that the maps are the same, which was compared. Ours then runs last, so that it's still their turn while it works.
    /// </summary>
    static readonly (string Owner, string[] Features)[] turns = [("ghostchunks.maplayerturns", [nameof(MikeFixConfig.SpeedUpTerraPretyMaps), nameof(MikeFixConfig.SpeedUpMapRegionNoise)])];

    public static bool OnlyWaits(string feature, string owner, IEnumerable<MethodInfo?> patches) =>
        turns.Any(e => e.Owner == owner && e.Features.Contains(feature)) && patches.All(patch => patch != null && patch.ReturnType == typeof(void)
            && patch.GetParameters().All(p => p.Name == "__state" || p.Name == "__instance" && !p.ParameterType.IsByRef));

    internal static string Parameters(MethodInfo patch) => $"{patch.ReturnType.Name} ({string.Join(", ", patch.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})";
}
