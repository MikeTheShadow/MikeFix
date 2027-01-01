using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
// The one for commands is made from the same class, but of other parts, and is left to the game.
using HandbookDialog = Vintagestory.GameContent.GuiDialogHandbook<Vintagestory.GameContent.LoadCraftableInfoWorkSpace>;

namespace MikeFix;

/// <summary>
/// Finds the stacks that could match a meal ingredient without comparing it to every stack in the game.
/// A match needs either a wildcard that fits the item's code, or a stack equal to the option's own (or
/// cooked) stack, and stacks are only equal if they are the same block or item. Collectibles with their
/// own comparison code are always candidates. The caller still runs the game's check on each candidate.
/// </summary>
internal sealed class StackIndex
{
    readonly ItemStack[] stacks;
    readonly bool checkEverything;
    readonly Dictionary<(EnumItemClass, int), List<int>> byId = [];
    readonly List<int> alwaysCheck = [];
    readonly List<(CollectibleObject Collectible, List<int> Positions)> byCollectible = [];
    readonly ConcurrentDictionary<AssetLocation, int[]> byWildcard = new();

    public StackIndex(ItemStack[] stacks)
    {
        this.stacks = stacks;
        checkEverything = HandbookPatch.MatchingRulesChanged();
        if (checkEverything)
        {
            HandbookPatch.NoteMatchingRules();
            return;
        }

        var sameIdOnly = new Dictionary<Type, bool>();
        var positions = new Dictionary<CollectibleObject, List<int>>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < stacks.Length; i++)
        {
            var stack = stacks[i];
            var collectible = stack?.Collectible;
            if (stack == null || collectible == null)
            {
                alwaysCheck.Add(i);
                continue;
            }
            var type = collectible.GetType();
            if (!sameIdOnly.TryGetValue(type, out bool simple)) sameIdOnly[type] = simple = ComparesIdFirst(type, nameof(MikeFixConfig.SpeedUpHandbookRecipes));
            if (!simple) alwaysCheck.Add(i);

            // Comparing a container has a side effect: it unpacks contents given as "ucontents". The full
            // scan did that to every container in the list, and other handbook code sees the same stacks.
            if (collectible is BlockContainer && stack.Attributes.HasAttribute("ucontents")) collectible.Equals(stack, stack);

            if (!byId.TryGetValue((stack.Class, stack.Id), out var sameId)) byId[(stack.Class, stack.Id)] = sameId = [];
            sameId.Add(i);
            if (!positions.TryGetValue(collectible, out var own))
            {
                positions[collectible] = own = [];
                byCollectible.Add((collectible, own));
            }
            own.Add(i);
        }
    }

    /// <summary>Every stack that can match, in the original order. May include some that don't.</summary>
    public IEnumerable<ItemStack> Candidates(CookingRecipeIngredient ingredient)
    {
        if (checkEverything || ingredient.ValidStacks == null) return stacks;
        var found = new SortedSet<int>(alwaysCheck);
        foreach (var option in ingredient.ValidStacks)
        {
            if (option?.Code?.Path == null) return stacks;
            if (option.Code.Path.Contains('*')) found.UnionWith(byWildcard.GetOrAdd(option.Code, FindWildcard));
            AddSameId(option.ResolvedItemstack, found);
            AddSameId(option.CookedStack?.ResolvedItemstack, found);
        }
        return found.Select(i => stacks[i]);
    }

    void AddSameId(ItemStack? wanted, SortedSet<int> found)
    {
        if (wanted != null && byId.TryGetValue((wanted.Class, wanted.Id), out var positions)) found.UnionWith(positions);
    }

    int[] FindWildcard(AssetLocation wildcard) =>
        byCollectible.Where(c => c.Collectible.WildCardMatch(wildcard)).SelectMany(c => c.Positions).ToArray();

    /// <summary>True if this type compares stacks with game code known to require the same block or item.</summary>
    /// <param name="setting">The feature that asks.</param>
    internal static bool ComparesIdFirst(Type type, string setting)
    {
        for (var t = type; t != null; t = t.BaseType)
        {
            var own = t.GetMethod(nameof(CollectibleObject.Equals), BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                [typeof(ItemStack), typeof(ItemStack), typeof(string[])]);
            if (own == null) continue;
            if (HandbookPatch.IsPatched(setting, own)) return false;
            if (t == typeof(CollectibleObject)) return true;
            if (t != typeof(BlockContainer) && t != typeof(BlockMicroBlock)) return false;
        }
        return false;
    }
}

/// <summary>
/// The handbook stays empty until all its pages are built, and before that it works out which stacks fit
/// each ingredient of each meal, pie and mixing recipe. With a big modpack that took minutes. Same results,
/// found through a StackIndex.
/// </summary>
internal static class HandbookPatch
{
    public const string Name = "handbook recipes";
    static readonly ConditionalWeakTable<ItemStack[], StackIndex> indexes = new();
    static readonly MethodInfo getMatchingStack = AccessTools.Method(typeof(CookingRecipeIngredient), nameof(CookingRecipeIngredient.GetMatchingStack));
    static readonly Action<CookingRecipeIngredient, IWorldAccessor, string> resolve =
        AccessTools.MethodDelegate<Action<CookingRecipeIngredient, IWorldAccessor, string>>(AccessTools.Method(typeof(CookingRecipeIngredient), "Resolve"));

    static readonly AccessTools.FieldRef<HandbookDialog, string?> currentSearchText =
        AccessTools.FieldRefAccess<HandbookDialog, string?>("currentSearchText");

    public static void Apply(Harmony harmony)
    {
        var find = AccessTools.Method(typeof(IngredientWithMatchingStacks), nameof(IngredientWithMatchingStacks.Resolve))
            ?? throw new MissingMethodException("IngredientWithMatchingStacks.Resolve");
        var load = AccessTools.Method(typeof(HandbookDialog), "LoadPages_Async")
            ?? throw new MissingMethodException("HandbookDialog.LoadPages_Async");
        var randomMeal = AccessTools.Method(typeof(CookingRecipe), nameof(CookingRecipe.GenerateRandomMeal))
            ?? throw new MissingMethodException("CookingRecipe.GenerateRandomMeal");
        harmony.Patch(randomMeal, finalizer: new HarmonyMethod(typeof(HandbookPatch), nameof(RandomMealFinalizer)));
        harmony.Patch(find, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(FindPrefix)));
        harmony.Patch(load, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(LoadPrefix)),
            postfix: new HarmonyMethod(typeof(HandbookPatch), nameof(LoadPostfix)),
            finalizer: new HarmonyMethod(typeof(HandbookPatch), nameof(LoadFinalizer)));
    }

    /// <summary>For the item pages of A Culinary Artillery. Safe to call every session.</summary>
    public static void ApplyToCulinaryArtillery(Harmony harmony, ICoreAPI api, ILogger log)
    {
        if (!Patches.IsOn(Name)) return; // its pages go through the same code of the game
        try
        {
            var assembly = api.ModLoader.GetMod("aculinaryartillery")?.Systems.FirstOrDefault()?.GetType().Assembly;
            if (assembly == null) return;
            var page = AccessTools.Method(assembly.GetType("ACulinaryArtillery.Util.HandbookInfoExtensions"), "ACAHandbookIngredientForComponents");
            if (page != null && Harmony.GetPatchInfo(page)?.Owners.Contains(harmony.Id) == true) return;
            var additions = assembly.GetTypes().FirstOrDefault(t => t.Name == "ApiAdditions");
            kneadingRecipes = AccessTools.Method(additions, "GetKneadingRecipes", [typeof(ICoreAPI)]);
            simmerRecipes = AccessTools.Method(additions, "GetSimmerRecipes", [typeof(ICoreAPI)]);
            if (page?.GetParameters().Any(p => p.Name == "allStacks" && p.ParameterType == typeof(ItemStack[])) != true || kneadingRecipes == null || simmerRecipes == null
                || !KnownCode.IsSame(page, "ADC67F7928034BFB"))
            {
                log.Notification("A Culinary Artillery's item page code has changed, leaving it as it is");
                return;
            }
            harmony.Patch(page, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(IngredientForPrefix)));
            log.Notification("Patched: A Culinary Artillery item pages");
        }
        catch (Exception e)
        {
            log.Error("Could not patch A Culinary Artillery's item pages, that part stays slow: {0}", e);
        }
    }

    static readonly ConditionalWeakTable<ItemStack[], ItemStack[]> possibleOutputs = new();
    static MethodInfo? kneadingRecipes, simmerRecipes;

    /// <summary>
    /// For an item used in kneading or simmering, A Culinary Artillery compares every stack in the game with every
    /// result, up to 1.7 s for one page. Only stacks of the same item can be equal, so hand it just those.
    /// </summary>
    static void IngredientForPrefix(ICoreClientAPI capi, ref ItemStack[] allStacks)
    {
        if (!MF.Config.SpeedUpHandbookRecipes) return;
        if (!possibleOutputs.TryGetValue(allStacks, out var possible))
        {
            possible = StacksThatCouldEqual(allStacks, CulinaryArtilleryOutputs(capi));
            possibleOutputs.AddOrUpdate(allStacks, possible);
        }
        allStacks = possible;
    }

    internal static List<ItemStack?> CulinaryArtilleryOutputs(ICoreAPI api)
    {
        var outputs = new List<ItemStack?>();
        foreach (dynamic recipe in (System.Collections.IEnumerable)kneadingRecipes!.Invoke(null, [api])!) outputs.Add((ItemStack?)recipe.Output?.ResolvedItemStack);
        foreach (dynamic recipe in (System.Collections.IEnumerable)simmerRecipes!.Invoke(null, [api])!) outputs.Add((ItemStack?)recipe.Simmering?.SmeltedStack?.ResolvedItemStack);
        return outputs;
    }

    /// <summary>The stacks of the same items as the outputs, and all those whose class decides for itself what is equal.</summary>
    internal static ItemStack[] StacksThatCouldEqual(ItemStack[] all, IEnumerable<ItemStack?> outputs)
    {
        var ids = outputs.Where(o => o != null).Select(o => (o!.Class, o.Id)).ToHashSet();
        var ownRules = new Dictionary<Type, bool>();
        return all.Where(stack =>
        {
            if (stack.Collectible is not { } collectible || ids.Contains((stack.Class, stack.Id))) return true;
            var type = collectible.GetType();
            if (!ownRules.TryGetValue(type, out bool own))
            {
                var equals = type.GetMethod(nameof(CollectibleObject.Equals), [typeof(ItemStack), typeof(ItemStack), typeof(string[])]);
                ownRules[type] = own = equals?.DeclaringType != typeof(CollectibleObject) || HandbookPatch.IsPatched(nameof(MikeFixConfig.SpeedUpHandbookRecipes), equals);
            }
            return own;
        }).ToArray();
    }

    /// <param name="setting">The setting of the feature that then leaves the method to the game, for the log.</param>
    public static bool IsPatched(string setting, MethodBase method)
    {
        if (Harmony.GetPatchInfo(method) is not { } p || p.Prefixes.Count + p.Postfixes.Count + p.Transpilers.Count + p.Finalizers.Count == 0) return false;
        var inTheWay = OtherMods.InTheWay(setting, method);
        if (inTheWay.Length == 0) return p.Owners.Any(o => !GameCode.IsOther(o));
        StepAside.NotePatched(setting, method, only: inTheWay);
        return true;
    }

    /// <summary>
    /// True if a mod other than A Culinary Artillery changes how ingredients match. Its version only
    /// ignores a few more attributes, so the index still holds.
    /// </summary>
    public static bool MatchingRulesChanged() => MatchingRulesChangedBy() is { Length: > 0 };

    static string[] MatchingRulesChangedBy() => OtherMods.InTheWay(nameof(MikeFixConfig.SpeedUpHandbookRecipes), getMatchingStack,
        harmless: patch => patch.DeclaringType?.Assembly.GetName().Name == "ACulinaryArtillery");

    public static void NoteMatchingRules() => StepAside.NotePatched(nameof(MikeFixConfig.SpeedUpHandbookRecipes), getMatchingStack, only: MatchingRulesChangedBy());

    /// <summary>For tests.</summary>
    internal static long Resolved;

    /// <summary>The game's IngredientWithMatchingStacks.Resolve, looping over candidates instead of all stacks.</summary>
    static bool FindPrefix(ICoreAPI api, CookingRecipe recipe, ItemStack[] handbookallstacks, string sourceForErrorLogging, ref IngredientWithMatchingStacks[] __result)
    {
        if (!MF.Config.SpeedUpHandbookRecipes || recipe.Ingredients == null || handbookallstacks == null) return true;
        System.Threading.Interlocked.Increment(ref Resolved);
        var index = indexes.GetValue(handbookallstacks, all => new StackIndex(all));
        __result = Array.ConvertAll(recipe.Ingredients, ingredient =>
        {
            var found = new IngredientWithMatchingStacks { Ingredint = ingredient.Clone() };
            var fitting = new List<ItemStack?>();
            resolve(ingredient, api.World, sourceForErrorLogging);
            foreach (var stack in index.Candidates(ingredient))
            {
                var match = ingredient.GetMatchingStack(stack);
                if (match == null) continue;
                var copy = stack.Clone();
                copy.StackSize = match.StackSize;
                var liquid = BlockLiquidContainerBase.GetContainableProps(copy);
                if (liquid != null) copy.StackSize = (int)Math.Ceiling(copy.StackSize * liquid.ItemsPerLitre * ingredient.PortionSizeLitres);
                fitting.Add(copy);
            }
            if (ingredient.MinQuantity <= 0) fitting.Add(null);
            found.Stacks = [.. fitting!];
            return found;
        });
        return false;
    }

    /// <summary>
    /// An item's page shows example meals with it. The game fails if the item isn't among those it found for the ingredient, for example because a mod leaves it
    /// out of the handbook. Show a meal without the item then.
    /// </summary>
    static Exception? RandomMealFinalizer(Exception? __exception, CookingRecipe __instance, ICoreAPI api, IngredientWithMatchingStacks[]? ingredientsWithMatchinStacks, ItemStack[]? allstacks,
        int slots, ItemStack? ingredientStack, ref ItemStack?[] __result)
    {
        if (!MF.Config.SpeedUpHandbookRecipes || ingredientStack == null || __exception is not (InvalidOperationException or ArgumentOutOfRangeException)) return __exception;
        __result = __instance.GenerateRandomMeal(api, ingredientsWithMatchinStacks, allstacks, slots);
        return null;
    }

    static void LoadPrefix(out (long Started, List<GuiHandbookItemStackPage>? Undescribed) __state) =>
        __state = (Stopwatch.GetTimestamp(), MF.Config.LoadHandbookLazily ? LazyDescriptions.Begin() : null);

    static void LoadFinalizer() => LazyDescriptions.End();

    static void LoadPostfix(HandbookDialog __instance, ICoreClientAPI ___capi, Dictionary<string, GuiHandbookPage> ___pageElementByPageCode,
        (long Started, List<GuiHandbookItemStackPage>? Undescribed) __state)
    {
        LazyDescriptions.End();
        if (___capi.IsShuttingDown) return;
        ___capi.Logger.Notification("[mikefix] Handbook ready: {0:N0} pages in {1:0.0} s", ___pageElementByPageCode.Count, Stopwatch.GetElapsedTime(__state.Started).TotalSeconds);
        ___capi.Event.EnqueueMainThreadTask(() => PageScans.Prepare(___capi), "mikefix-handbook-ready");

        if (__state.Undescribed is not { Count: > 0 } pages) return;
        // The pages are made anew for another language, for example.
        bool Outdated()
        {
            try { return ___capi.IsShuttingDown || !___pageElementByPageCode.TryGetValue(pages[^1].PageCode, out var page) || page != pages[^1]; }
            catch (InvalidOperationException) { return true; } // just being filled again
        }
        int asked = 0;
        bool outdated = false;
        LazyDescriptions.Fill(pages, ___capi, () => outdated = ___capi.IsShuttingDown || (asked++ % 1000 == 0 && Outdated()));
        if (outdated) return;
        ___capi.Logger.Notification("[mikefix] Handbook text search ready after {0:0.0} s", Stopwatch.GetElapsedTime(__state.Started).TotalSeconds);
        ___capi.Event.EnqueueMainThreadTask(() =>
        {
            if (__instance.IsOpened() && !string.IsNullOrEmpty(currentSearchText(__instance))) __instance.FilterItems();
        }, "mikefix-handbook-search-ready");
    }
}
