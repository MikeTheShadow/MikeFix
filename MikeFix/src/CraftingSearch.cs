using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// Whenever the crafting grid changes, the game lists every recipe that uses one of the items in it, and to avoid listing one twice compares it with all
/// that are already there. With a hundred thousand recipes and a common ingredient that took seconds, for each item crafted.
/// <see cref="RecipeLookup"/> finds the recipe without that list. Where it can't tell for sure the game's own search runs, with a set to look up what is
/// already listed. The list stays the same, in the same order: the first recipe that matches is the one that is made.
/// </summary>
internal static class CraftingSearchPatch
{
    public const string Name = "crafting search";
    static readonly MethodInfo find = AccessTools.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe") ?? throw new MissingMethodException("InventoryCraftingGrid.FindMatchingRecipe");
    static readonly MethodInfo foundMatch = AccessTools.Method(typeof(InventoryCraftingGrid), "FoundMatch") ?? throw new MissingMethodException("InventoryCraftingGrid.FoundMatch");
    static readonly GameMethod search = new(nameof(MikeFixConfig.SpeedUpCrafting), find, foundMatch);
    static readonly Action<InventoryCraftingGrid, GridRecipe> use = foundMatch.CreateDelegate<Action<InventoryCraftingGrid, GridRecipe>>();

    public static void Apply(Harmony harmony)
    {
        RuntimeHelpers.RunClassConstructor(typeof(RecipeLookup).TypeHandle); // so that a missing field or method shows now and not while crafting
        try { RuntimeHelpers.RunClassConstructor(typeof(RecipeIndex).TypeHandle); indexFits = true; }
        catch (TypeInitializationException) { } // another .NET: then without it
        harmony.Patch(find, prefix: new HarmonyMethod(typeof(CraftingSearchPatch), nameof(Prefix)), transpiler: new HarmonyMethod(typeof(CraftingSearchPatch), nameof(Transpiler)));
    }

    /// <summary>
    /// For a world that has loaded: makes the index on another thread. The lists are noted on the game's own thread, and it is only used if they are still the same
    /// when it is handed over there. Otherwise, or if anything goes wrong, the first search makes it.
    /// </summary>
    public static void Prepare(IWorldAccessor world, Action<Action> onGameThread, Action<Action> onAnother)
    {
        onGameThread(() => Try(() =>
        {
            if (!MF.Config.PrepareCraftingIndex || !UsesIndex || !search.IsUnchanged || !RecipeLookup.RulesAreUnchanged || RecipeIndex.Note(world) is not { } lists) return;
            onAnother(() => Try(() =>
            {
                RecipeIndex.Compile();
                long start = Stopwatch.GetTimestamp();
                var index = new RecipeIndex(lists);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                onGameThread(() => Try(() => RecipeIndex.HandOver(world, index, ms)));
            }));
        }));

        static void Try(Action part)
        {
            try { part(); }
            catch (Exception) { }
        }
    }

    static bool indexFits;
    static bool UsesIndex => indexFits && MF.Config.SpeedUpCrafting && MF.Config.SearchByRarestItem && MF.Config.IndexCraftingRecipes;

    static bool Prefix(InventoryCraftingGrid __instance, ItemSlot[] ___slots, ItemSlotCraftingOutput ___outputSlot, HashSet<int> ___dirtySlots, string ___playerUID, int ___GridSize, int ___GridSizeSq)
    {
        if (!MF.Config.SpeedUpCrafting || !MF.Config.SearchByRarestItem || !search.IsUnchanged || !RecipeLookup.RulesAreUnchanged) return true;
        __instance.MatchingRecipe = null;
        ___outputSlot.Itemstack = null;
        var world = __instance.Api.World;
        GridRecipe? found;
        try
        {
            var player = world.PlayerByUid(___playerUID);
            bool sure = UsesIndex ? RecipeIndex.TryFind(player, world, ___slots, ___GridSize, out found) : RecipeLookup.For(world).TryFind(player, world, ___slots, ___GridSize, out found);
            if (!sure) return true;
        }
        catch (Exception) { return true; } // whatever a mod's recipe or item threw, it does so again in the game's own search
        if (found != null) use(__instance, found);
        else ___dirtySlots.Add(___GridSizeSq);
        return false;
    }

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (ins.operand is MethodInfo { Name: nameof(ListExtensions.AddIfNotPresent) } m && m.DeclaringType == typeof(ListExtensions))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CraftingSearchPatch), nameof(AddIfNotPresent))).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 AddIfNotPresent call, found {replaced}");
    }

    public static void AddIfNotPresent(List<GridRecipe> found, GridRecipe recipe)
    {
        if (MF.Config.SpeedUpCrafting) KnownItems<GridRecipe>.AddIfNotPresent(found, recipe);
        else found.AddIfNotPresent(recipe);
    }
}

/// <summary>
/// Finds the recipe for a crafting grid by the item that the fewest recipes use. One that matches uses every item in the grid, so it is among those.
/// Each is still asked itself whether it matches, so attributes, tags, traits and quantities are the game's business. What is remembered only decides which
/// recipes are asked, and rather too many than too few:
/// * An item may be an ingredient if the code fits (or for an exact one, if it is the same item), whatever its tags and attributes.
/// * Recipes that the game's list of ingredients doesn't hold under each of their own ingredients are always asked.
/// If several match, the order in the game's list decides. Anything out of the ordinary is left to the game.
/// </summary>
internal sealed class RecipeLookup
{
    /// <summary>More of them than this and the shortcut isn't one.</summary>
    internal const int MostOdd = 3000;

    /// <summary>What makes sure that a recipe which matches uses every item in the grid, and that an item only fits an ingredient with its code.</summary>
    static readonly GameMethod rules = new(nameof(MikeFixConfig.SpeedUpCrafting), [.. new[]
    {
        AccessTools.Method(typeof(GridRecipe), nameof(GridRecipe.Matches), [typeof(IPlayer), typeof(IWorldAccessor), typeof(ItemSlot[]), typeof(int)]),
        AccessTools.Method(typeof(RecipeBase), "MatchesAtPosition", [typeof(int), typeof(int), typeof(ItemSlot[]), typeof(int), typeof(int), typeof(IRecipeIngredient[])]),
        AccessTools.Method(typeof(RecipeBase), "MatchStackToIngredient"),
        // The two forms the game uses. Harmony can't read a generic method without its type.
        AccessTools.Method(typeof(RecipeBase), nameof(RecipeBase.GetElementInGrid))?.MakeGenericMethod(typeof(ItemSlot)),
        AccessTools.Method(typeof(RecipeBase), nameof(RecipeBase.GetElementInGrid))?.MakeGenericMethod(typeof(IRecipeIngredient)),
        AccessTools.Method(typeof(RecipeBase), "MatchesShapeLess"),
        AccessTools.Method(typeof(RecipeBase), "MergeStacks"),
        AccessTools.Method(typeof(RecipeBase), "MergeIngredientStacks"),
        AccessTools.Method(typeof(RecipeBase), "MatchWildcardIngredients"),
        AccessTools.Method(typeof(RecipeBase), "MatchIngredientStacks"),
        AccessTools.Method(typeof(CraftingRecipeIngredient), nameof(CraftingRecipeIngredient.SatisfiesAsIngredient)),
        AccessTools.PropertyGetter(typeof(CraftingRecipeIngredient), nameof(CraftingRecipeIngredient.ResolvedItemStack)),
        AccessTools.Method(typeof(FastSearchCraftingRecipeIngredient), nameof(FastSearchCraftingRecipeIngredient.SatisfiesAsIngredient)),
        AccessTools.Method(typeof(ItemStack), nameof(ItemStack.Satisfies)),
        AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.Satisfies)),
        AccessTools.Method(typeof(ItemStack), nameof(ItemStack.Equals), [typeof(IWorldAccessor), typeof(ItemStack), typeof(string[])]),
        AccessTools.Method(typeof(CollectibleObject), nameof(CollectibleObject.Equals), [typeof(ItemStack), typeof(ItemStack), typeof(string[])]),
        AccessTools.DeclaredMethod(typeof(Vintagestory.GameContent.BlockContainer), nameof(CollectibleObject.Equals), [typeof(ItemStack), typeof(ItemStack), typeof(string[])]),
        AccessTools.DeclaredMethod(typeof(Vintagestory.GameContent.BlockMicroBlock), nameof(CollectibleObject.Equals), [typeof(ItemStack), typeof(ItemStack), typeof(string[])]),
        AccessTools.Method(typeof(WildcardUtil), nameof(WildcardUtil.Match), [typeof(AssetLocation), typeof(AssetLocation), typeof(string[])]),
        AccessTools.Method(typeof(WildcardUtil), nameof(WildcardUtil.MatchesVariants), [typeof(AssetLocation), typeof(AssetLocation), typeof(string[])]),
    }.Select(m => m ?? throw new MissingMethodException("a method that decides whether a recipe matches"))]);

    static readonly AccessTools.FieldRef<CraftingRecipeIngredient, int> placeOf = AccessTools.FieldRefAccess<CraftingRecipeIngredient, int>("deduplicationIndex");
    static readonly AccessTools.FieldRef<CraftingRecipeIngredient, ItemStack?> ownStackOf = AccessTools.FieldRefAccess<CraftingRecipeIngredient, ItemStack?>("resolvedItemStack");
    static readonly ConditionalWeakTable<object, RecipeLookup> lookups = new();

    readonly IRecipeIngredientBase[] keys;
    readonly List<IRecipeBase>[] lists;
    readonly long state;
    /// <summary>For each ingredient, those of its recipes that have no pattern.</summary>
    readonly GridRecipe[]?[] shapeless;
    readonly HashSet<GridRecipe> odd = new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<CollectibleObject, int[]> mayBe = new(ReferenceEqualityComparer.Instance);

    public static bool RulesAreUnchanged => rules.IsUnchanged;
    internal static MethodBase[] Rules => rules.Methods;

    /// <summary>The one for a world's recipes as they are now: made anew if any was added or taken away.</summary>
    public static RecipeLookup For(IWorldAccessor world)
    {
        var known = world.FastSearchRecipesByIngredient;
        if (lookups.TryGetValue(known, out var lookup) && lookup.State(known) == lookup.state) return lookup;
        long start = Stopwatch.GetTimestamp();
        lookup = new(known);
        lookups.AddOrUpdate(known, lookup);
        world.Logger?.Notification("[MikeFix] Crafting: looked through the recipes of {0} ingredients in {1:0} ms, {2} recipes always have to be asked{3}", lookup.keys.Length,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds, lookup.odd.Count, lookup.odd.Count > MostOdd ? ", too many, so the game's own search is used" : "");
        return lookup;
    }

    /// <summary>
    /// A number that is another one after any change: a list counts how often it was changed, also when a recipe takes the place of another.
    /// -1 if an ingredient or a whole list isn't the one it was.
    /// </summary>
    long State(System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> known)
    {
        if (known.Count != lists.Length) return -1;
        long sum = 0;
        for (int i = 0; i < lists.Length; i++)
        {
            var (key, list) = known.GetAt(i);
            if (!ReferenceEquals(key, keys[i]) || !ReferenceEquals(list, lists[i])) return -1;
            sum += (uint)KnownItems<IRecipeBase>.ChangesOf(list);
        }
        return sum;
    }

    RecipeLookup(System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> known)
    {
        keys = [.. known.Keys];
        lists = [.. known.Values];
        state = State(known);
        shapeless = new GridRecipe[]?[keys.Length];
        // For each recipe, which of its ingredients it is listed under, one bit each.
        var listed = new Dictionary<GridRecipe, ulong>(ReferenceEqualityComparer.Instance);
        var without = new List<GridRecipe>();
        for (int place = 0; place < keys.Length; place++)
        {
            without.Clear();
            foreach (var one in lists[place])
            {
                if (one is not GridRecipe recipe) continue;
                if (recipe.Shapeless) without.Add(recipe);
                ulong here = 0;
                if (recipe.ResolvedIngredients is { Length: <= 64 } wanted)
                    for (int i = 0; i < wanted.Length; i++)
                        if (wanted[i] is { } ingredient && placeOf(ingredient) == place && IsSame(ingredient, keys[place])) here |= 1ul << i;
                CollectionsMarshal.GetValueRefOrAddDefault(listed, recipe, out _) |= here;
            }
            if (without.Count > 0) shapeless[place] = [.. without];
        }
        foreach (var (recipe, places) in listed)
            if (recipe.GetType() != typeof(GridRecipe) || recipe.ResolvedIngredients is { } wanted && places != All(wanted)) odd.Add(recipe);
    }

    internal static int PlaceOf(CraftingRecipeIngredient ingredient) => placeOf(ingredient);
    internal static ItemStack? OwnStackOf(CraftingRecipeIngredient ingredient) => ownStackOf(ingredient);

    static ulong All(CraftingRecipeIngredient?[] wanted)
    {
        if (wanted.Length > 64) return ulong.MaxValue;
        ulong all = 0;
        for (int i = 0; i < wanted.Length; i++) if (wanted[i] != null) all |= 1ul << i;
        return all;
    }

    /// <summary>Whether everything that fits the ingredient may also be what it is listed under, by <see cref="MayBe"/>.</summary>
    internal static bool IsSame(CraftingRecipeIngredient ingredient, IRecipeIngredientBase key)
    {
        if (ingredient.GetType() != typeof(CraftingRecipeIngredient) || key.GetType() != typeof(FastSearchCraftingRecipeIngredient)) return false;
        var listed = (FastSearchCraftingRecipeIngredient)key;
        if (ingredient.MatchingType != listed.MatchingType) return false;
        // Not through ingredient.ResolvedItemStack: asking for that can change the attributes of the listed one.
        if (ingredient.MatchingType == EnumRecipeMatchType.Exact) return ownStackOf(ingredient) is not { } own || ReferenceEquals(own.Collectible, listed.ResolvedItemStack?.Collectible);
        return ingredient.Type == listed.Type && Equals(ingredient.Code, listed.Code)
            && (ReferenceEquals(ingredient.AllowedVariants, listed.AllowedVariants) || ingredient.AllowedVariants != null && listed.AllowedVariants != null && ingredient.AllowedVariants.SequenceEqual(listed.AllowedVariants));
    }

    /// <summary>The ingredients that an item could be, going by its code alone.</summary>
    int[] MayBe(ItemStack stack)
    {
        var item = stack.Collectible;
        if (mayBe.TryGetValue(item, out var places)) return places;
        var found = new List<int>();
        for (int place = 0; place < keys.Length; place++) if (MayBe(keys[place], item)) found.Add(place);
        return mayBe[item] = [.. found];
    }

    internal static bool MayBe(IRecipeIngredientBase ingredient, CollectibleObject item)
    {
        if (ingredient.GetType() != typeof(FastSearchCraftingRecipeIngredient)) return true;
        var key = (FastSearchCraftingRecipeIngredient)ingredient;
        if (key.MatchingType != EnumRecipeMatchType.Exact) return key.Type == item.ItemClass && (key.Code == null || WildcardUtil.Match(key.Code, item.Code, key.AllowedVariants));
        return key.ResolvedItemStack?.Collectible is not { } exact || exact.Id == item.Id && exact.ItemClass == item.ItemClass || HasOwnRule(exact);
    }

    static readonly ConditionalWeakTable<Type, StrongBox<bool>> ownRules = new();

    /// <summary>Some mods' items decide themselves what may stand in for them.</summary>
    internal static bool HasOwnRule(CollectibleObject item) => ownRules.GetValue(item.GetType(), type =>
        new(AccessTools.Method(type, nameof(CollectibleObject.Satisfies), [typeof(ItemStack), typeof(ItemStack)])?.DeclaringType != typeof(CollectibleObject))).Value;

    static readonly ConditionalWeakTable<Type, StrongBox<bool>> ownEquality = new();

    /// <summary>Some may count as equal to another item. The two of the game that decide themselves only do so for the same item.</summary>
    internal static bool HasOwnEquality(CollectibleObject item) => ownEquality.GetValue(item.GetType(), type =>
        new(!equalities.Contains(AccessTools.Method(type, nameof(CollectibleObject.Equals), equalityOf)?.DeclaringType))).Value;

    static readonly Type[] equalityOf = [typeof(ItemStack), typeof(ItemStack), typeof(string[])];
    static readonly Type?[] equalities = [typeof(CollectibleObject), typeof(Vintagestory.GameContent.BlockContainer), typeof(Vintagestory.GameContent.BlockMicroBlock)];

    /// <returns>False if the game's own search has to decide.</returns>
    public bool TryFind(IPlayer player, IWorldAccessor world, ItemSlot[] slots, int width, out GridRecipe? found)
    {
        found = null;
        if (odd.Count > MostOdd || Pattern.Of(slots, width) is not { } filled) return false;
        lock (mayBe)
        {
            int[]? first = null, rarest = null;
            long fewest = long.MaxValue;
            foreach (var slot in slots)
            {
                if (slot.Itemstack is not { } stack) continue;
                if (stack.StackSize <= 0 || stack.Collectible == null) return false;
                var places = MayBe(stack);
                first ??= places;
                long recipes = 0;
                foreach (int place in places) recipes += lists[place].Count;
                if (recipes < fewest) (fewest, rarest) = (recipes, places);
            }
            if (first == null || rarest == null) return true;

            var matches = new HashSet<GridRecipe>(ReferenceEqualityComparer.Instance); // not kept: a mod may search again while it is asked about a recipe
            foreach (int place in rarest)
                foreach (var one in lists[place])
                    if (one is GridRecipe { Enabled: true, Shapeless: false } recipe && filled.MayMatch(recipe) && recipe.Matches(player, world, slots, width) && !matches.Contains(recipe)) matches.Add(recipe);
            if ((found = FirstMatch(matches, false)) != null) return true;

            // Without a pattern, equal stacks are put together first. The first filled slot is always one that counts for itself.
            matches.Clear();
            foreach (int place in first)
                foreach (var recipe in shapeless[place] ?? [])
                    if (recipe.Enabled && recipe.Shapeless && recipe.Matches(player, world, slots, width) && !matches.Contains(recipe)) matches.Add(recipe);
            found = FirstMatch(matches, true);
            return true;
        }

        GridRecipe? FirstMatch(HashSet<GridRecipe> matches, bool shapeless)
        {
            bool usual = matches.Count == 1;
            foreach (var recipe in odd)
                if (recipe.Enabled && recipe.Shapeless == shapeless && !matches.Contains(recipe) && recipe.Matches(player, world, slots, width)) (usual, _) = (false, matches.Add(recipe));
            return matches.Count == 0 ? null : usual && matches.First() is var only && !odd.Contains(only) && IsListed(only, slots) ? only : FirstListed(matches, slots);
        }
    }

    /// <summary>The game only asks a recipe if one of the items fits an ingredient it is listed under, this time with tags and attributes.</summary>
    bool IsListed(GridRecipe recipe, ItemSlot[] slots)
    {
        foreach (var ingredient in recipe.ResolvedIngredients!)
        {
            if (ingredient == null || placeOf(ingredient) is not (>= 0 and int place) || place >= keys.Length) continue;
            foreach (var slot in slots) if (slot.Itemstack is { } stack && keys[place].SatisfiesAsIngredient(stack, false)) return true;
        }
        return false;
    }

    /// <summary>Of several that match the game takes the one it lists first: slot by slot, ingredient by ingredient, recipe by recipe.</summary>
    GridRecipe? FirstListed(HashSet<GridRecipe> matches, ItemSlot[] slots)
    {
        foreach (var slot in slots)
        {
            if (slot.Itemstack is not { } stack) continue;
            foreach (int place in MayBe(stack))
            {
                if (!keys[place].SatisfiesAsIngredient(stack, false)) continue;
                foreach (var one in lists[place]) if (one is GridRecipe recipe && matches.Contains(recipe)) return recipe;
            }
        }
        return null;
    }

    /// <summary>Which slots of a grid hold something, one bit each, row by row.</summary>
    readonly record struct Pattern(ulong Filled, int Width, int Height)
    {
        public static Pattern? Of(ItemSlot[] slots, int width)
        {
            if (width <= 0 || slots.Length > 64 || slots.Length % width != 0) return null;
            ulong filled = 0;
            for (int i = 0; i < slots.Length; i++) if (slots[i].Itemstack != null) filled |= 1ul << i;
            return new(filled, width, slots.Length / width);
        }

        /// <summary>False only if the recipe's own check would say no: wherever its pattern is put in the grid, a filled slot meets an empty one.</summary>
        public bool MayMatch(GridRecipe recipe)
        {
            if (recipe.ResolvedIngredients is not { } wanted) return true;
            int width = recipe.Width, height = recipe.Height;
            if (recipe.GetType() != typeof(GridRecipe) || width <= 0 || height <= 0 || wanted.Length != width * height) return true;
            if (width > Width || height > Height) return false;
            ulong pattern = 0;
            for (int row = 0, i = 0; row < height; row++)
                for (int column = 0; column < width; column++, i++)
                    if (wanted[i] != null) pattern |= 1ul << (row * Width + column);
            for (int down = 0; down <= Height - height; down++)
                for (int right = 0; right <= Width - width; right++)
                    if (pattern << (down * Width + right) == Filled) return true;
            return false;
        }
    }
}

/// <summary>The same as the game's AddIfNotPresent, but keeps a set of what is in a list once that is worth it.</summary>
internal static class KnownItems<T> where T : class
{
    const int WorthASet = 16;
    static readonly ConditionalWeakTable<List<T>, Known> known = new();
    static readonly ConcurrentDictionary<Type, bool> usable = new();
    static readonly AccessTools.FieldRef<List<T>, int> changes = AccessTools.FieldRefAccess<List<T>, int>("_version");

    sealed class Known
    {
        public readonly HashSet<T> Items = [];
        public int Changes = -1; // of the list, to notice when someone else has changed it
    }

    /// <summary>How often a list was changed: .NET counts that to stop loops over a list that changes.</summary>
    public static int ChangesOf(List<T> list) => changes(list);

    /// <summary>The game only asks Equals. A set also needs the hash that belongs to it, which a mod may have forgotten.</summary>
    static bool HasHash(T item) => usable.GetOrAdd(item.GetType(), type =>
        AccessTools.Method(type, nameof(Equals), [typeof(object)]).DeclaringType == typeof(object) || AccessTools.Method(type, nameof(GetHashCode), []).DeclaringType != typeof(object));

    public static void AddIfNotPresent(List<T> list, T item)
    {
        if (item == null || list.Count < WorthASet || !HasHash(item))
        {
            list.AddIfNotPresent(item);
            return;
        }
        var seen = known.GetOrCreateValue(list);
        if (seen.Changes != ChangesOf(list))
        {
            seen.Items.Clear();
            seen.Items.UnionWith(list);
        }
        if (seen.Items.Add(item)) list.Add(item);
        seen.Changes = ChangesOf(list);
    }
}
