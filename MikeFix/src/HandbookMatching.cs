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
    static readonly ConditionalWeakTable<CookingRecipe, Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>> byRecipe = new();
    static readonly ConditionalWeakTable<Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>, CookingRecipe> owners = new();
    static readonly MethodInfo getMatchingStack = AccessTools.Method(typeof(CookingRecipeIngredient), nameof(CookingRecipeIngredient.GetMatchingStack));
    static readonly Action<CookingRecipeIngredient, IWorldAccessor, string> resolve =
        AccessTools.MethodDelegate<Action<CookingRecipeIngredient, IWorldAccessor, string>>(AccessTools.Method(typeof(CookingRecipeIngredient), "Resolve"));

    static readonly AccessTools.FieldRef<GuiDialogHandbook, string?> currentSearchText =
        AccessTools.FieldRefAccess<GuiDialogHandbook, string?>("currentSearchText");

    public static void Apply(Harmony harmony)
    {
        var recipes = AccessTools.Method(typeof(ModSystemSurvivalHandbook), "CreateCachedMealRecipeStacks")
            ?? throw new MissingMethodException("ModSystemSurvivalHandbook.CreateCachedMealRecipeStacks");
        var load = AccessTools.Method(typeof(GuiDialogHandbook), "LoadPages_Async")
            ?? throw new MissingMethodException("GuiDialogHandbook.LoadPages_Async");
        var randomMeal = AccessTools.Method(typeof(CookingRecipe), nameof(CookingRecipe.GenerateRandomMeal))
            ?? throw new MissingMethodException("CookingRecipe.GenerateRandomMeal");
        // Last, because A Culinary Artillery's prefix looks the stacks up by recipe code too.
        harmony.Patch(randomMeal, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(RandomMealPrefix)) { priority = Priority.Last },
            transpiler: new HarmonyMethod(typeof(HandbookPatch), nameof(RandomMealTranspiler)),
            finalizer: new HarmonyMethod(typeof(HandbookPatch), nameof(RandomMealFinalizer)));
        harmony.Patch(recipes, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(VanillaPrefix)));
        harmony.Patch(load, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(LoadPrefix)),
            postfix: new HarmonyMethod(typeof(HandbookPatch), nameof(LoadPostfix)),
            finalizer: new HarmonyMethod(typeof(HandbookPatch), nameof(LoadFinalizer)));
    }

    /// <summary>A Culinary Artillery has its own copy of the method. Safe to call every session.</summary>
    public static void ApplyToCulinaryArtillery(Harmony harmony, ICoreAPI api, ILogger log)
    {
        if (!Patches.IsOn(Name)) return; // its pages go through the same code of the game
        try
        {
            var assembly = api.ModLoader.GetMod("aculinaryartillery")?.Systems.FirstOrDefault()?.GetType().Assembly;
            if (assembly == null) return;
            var target = AccessTools.Method(assembly.GetType("ACulinaryArtillery.Util.HandbookInfoExtensions"), "CreateCachedMealRecipeStacks",
                [typeof(ICoreClientAPI), typeof(CookingRecipe)]);
            if (target == null || target.ReturnType != typeof(Dictionary<CookingRecipeIngredient, HashSet<ItemStack>>) || !KnownCode.IsSame(target, "5A64E613274C1453"))
            {
                log.Notification("A Culinary Artillery's handbook code has changed, leaving it as it is");
                return;
            }
            if (Harmony.GetPatchInfo(target)?.Owners.Contains(harmony.Id) == true) return;
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(CulinaryArtilleryPrefix)));
            log.Notification("Patched: A Culinary Artillery handbook recipes");

            var page = AccessTools.Method(target.DeclaringType, "ACAHandbookIngredientForComponents");
            var additions = assembly.GetTypes().FirstOrDefault(t => t.Name == "ApiAdditions");
            kneadingRecipes = AccessTools.Method(additions, "GetKneadingRecipes", [typeof(ICoreAPI)]);
            simmerRecipes = AccessTools.Method(additions, "GetSimmerRecipes", [typeof(ICoreAPI)]);
            if (page?.GetParameters().Any(p => p.Name == "allStacks" && p.ParameterType == typeof(ItemStack[])) != true || kneadingRecipes == null || simmerRecipes == null
                || !KnownCode.IsSame(page, "ADC67F7928034BFB"))
                log.Notification("A Culinary Artillery's item page code has changed, leaving it as it is");
            else harmony.Patch(page, prefix: new HarmonyMethod(typeof(HandbookPatch), nameof(IngredientForPrefix)));
        }
        catch (Exception e)
        {
            log.Error("Could not patch A Culinary Artillery's handbook recipes, that part stays slow: {0}", e);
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

    static bool VanillaPrefix(CookingRecipe recipe, ICoreClientAPI ___capi) => !TryCache(___capi, recipe, out _);

    static bool CulinaryArtilleryPrefix(ICoreClientAPI capi, CookingRecipe recipe, ref Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? __result)
    {
        if (!TryCache(capi, recipe, out var stacks)) return true;
        __result = stacks;
        return false;
    }

    internal static bool TryCache(ICoreAPI api, CookingRecipe? recipe, out Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? stacks)
    {
        stacks = null;
        if (!MF.Config.SpeedUpHandbookRecipes || recipe?.Ingredients == null) return false;
        var all = ObjectCacheUtil.TryGet<ItemStack[]>(api, "handbookallstacks");
        if (all == null || all.Length == 0) return false;
        lock (api.ObjectCache) // as A Culinary Artillery does: its recipe display calls this from the main thread
        {
            stacks = ObjectCacheUtil.GetOrCreate(api, "valstacksbying-" + recipe.Code, () => OwnStacks(api.World, recipe, all));
        }
        return true;
    }

    static Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>> OwnStacks(IWorldAccessor world, CookingRecipe recipe, ItemStack[] all) =>
        byRecipe.GetValue(recipe, r =>
        {
            var stacks = StacksByIngredient(world, r, all);
            owners.Add(stacks, r);
            return stacks;
        });

    /// <summary>
    /// The game stores the stacks under the recipe's code, so when two mods add a recipe with the same code
    /// (both Wildcraft Fruit and Expanded Foods have a "compote") the second is handed the first one's stacks.
    /// It then draws random meals until one fits, which never happens, and the game freezes.
    /// </summary>
    static void RandomMealPrefix(CookingRecipe __instance, ICoreAPI api, ItemStack[]? allstacks,
        ref Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? cachedValidStacksByIngredient, ref ItemStack? ingredientStack)
    {
        attempts = 0;
        if (ingredientStack != null && neverFits.TryGetValue(__instance, out var items) && items.ContainsKey(ingredientStack.Collectible.Code)) ingredientStack = null;
        if (!MF.Config.SpeedUpHandbookRecipes || __instance.Ingredients == null || cachedValidStacksByIngredient == null || allstacks == null) return;
        if (!owners.TryGetValue(cachedValidStacksByIngredient, out var owner) || ReferenceEquals(owner, __instance)) return;
        cachedValidStacksByIngredient = OwnStacks(api.World, __instance, allstacks);
    }

    sealed class NoSuchMealException : Exception;

    /// <summary>In the measured pack every meal that exists was found within 4 attempts.</summary>
    const int MaxAttempts = 200;

    [ThreadStatic] static int attempts;
    static readonly ConditionalWeakTable<CookingRecipe, ConcurrentDictionary<AssetLocation, bool>> neverFits = new();

    static bool FitsOrGiveUp(CookingRecipe recipe, ItemStack?[] meal)
    {
        if (MF.Config.SpeedUpHandbookRecipes && ++attempts > MaxAttempts) throw new NoSuchMealException();
        return recipe.Matches(meal);
    }

    static IEnumerable<CodeInstruction> RandomMealTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var matches = AccessTools.Method(typeof(CookingRecipe), nameof(CookingRecipe.Matches), [typeof(ItemStack[])]);
        var calls = code.Where(c => c.Calls(matches)).ToList();
        if (calls.Count == 0) throw new InvalidOperationException("CookingRecipe.GenerateRandomMeal no longer checks its meal with Matches()");
        foreach (var call in calls)
        {
            call.opcode = OpCodes.Call;
            call.operand = AccessTools.Method(typeof(HandbookPatch), nameof(FitsOrGiveUp));
        }
        return code;
    }

    /// <summary>
    /// An item's page shows example meals that contain it, drawn at random until one is valid. Some mod items
    /// are listed for a meal they never form (egg yolks in a vegetable stew), so that went on forever.
    /// Show a meal without the item instead, or an empty one if there is none at all.
    /// </summary>
    static Exception? RandomMealFinalizer(Exception? __exception, CookingRecipe __instance, ICoreAPI api, ItemStack[] allstacks, int slots,
        ItemStack? ingredientStack, ref Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>? cachedValidStacksByIngredient, ref ItemStack?[] __result)
    {
        bool gaveUp = __exception is NoSuchMealException;
        // The game also throws this if the item isn't among the stacks it found for the ingredient.
        if (!gaveUp && !(MF.Config.SpeedUpHandbookRecipes && __exception is InvalidOperationException && ingredientStack != null)) return __exception;
        if (ingredientStack != null)
        {
            neverFits.GetOrCreateValue(__instance)[ingredientStack.Collectible.Code] = true;
            __result = __instance.GenerateRandomMeal(api, ref cachedValidStacksByIngredient, allstacks, slots);
        }
        else __result = new ItemStack?[slots];
        return null;
    }

    /// <summary>The game's CreateCachedMealRecipeStacks, looping over candidates instead of all stacks.</summary>
    public static Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>> StacksByIngredient(IWorldAccessor world, CookingRecipe recipe, ItemStack[] all)
    {
        var index = indexes.GetValue(all, a => new StackIndex(a));
        var result = new Dictionary<CookingRecipeIngredient, HashSet<ItemStack?>>();
        foreach (var ingredient in recipe.Ingredients!)
        {
            var fitting = new HashSet<ItemStack?>();
            resolve(ingredient, world, "handbook meal recipes");
            foreach (var stack in index.Candidates(ingredient))
            {
                var match = ingredient.GetMatchingStack(stack);
                if (match == null) continue;
                var copy = stack.Clone();
                copy.StackSize = match.StackSize;
                var liquid = BlockLiquidContainerBase.GetContainableProps(copy);
                if (liquid != null) copy.StackSize *= (int)(liquid.ItemsPerLitre * ingredient.PortionSizeLitres);
                fitting.Add(copy);
            }
            if (ingredient.MinQuantity <= 0) fitting.Add(null);
            result.Add(ingredient.Clone(), fitting);
        }
        return result;
    }

    static void LoadPrefix(out (long Started, List<GuiHandbookItemStackPage>? Undescribed) __state) =>
        __state = (Stopwatch.GetTimestamp(), MF.Config.LoadHandbookLazily ? LazyDescriptions.Begin() : null);

    static void LoadFinalizer() => LazyDescriptions.End();

    /// <summary>The game only fills the list when the handbook is opened, so one opened early stayed empty.</summary>
    static void LoadPostfix(GuiDialogHandbook __instance, ICoreClientAPI ___capi, List<GuiHandbookPage> ___allHandbookPages,
        (long Started, List<GuiHandbookItemStackPage>? Undescribed) __state)
    {
        LazyDescriptions.End();
        if (___capi.IsShuttingDown) return;
        ___capi.Logger.Notification("[mikefix] Handbook ready: {0:N0} pages in {1:0.0} s", ___allHandbookPages.Count, Stopwatch.GetElapsedTime(__state.Started).TotalSeconds);
        ___capi.Event.EnqueueMainThreadTask(() =>
        {
            if (__instance.IsOpened()) __instance.FilterItems();
            PageScans.Prepare(___capi);
        }, "mikefix-handbook-ready");

        if (__state.Undescribed is not { Count: > 0 } pages) return;
        bool Outdated() => ___capi.IsShuttingDown || !___allHandbookPages.Contains(pages[^1]);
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
