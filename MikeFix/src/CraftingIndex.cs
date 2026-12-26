using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;

namespace MikeFix;

/// <summary>
/// The search of <see cref="RecipeLookup"/> with less to read. The recipes of an ingredient are kept by pattern, each only as the numbers of its ingredients in a
/// row, so nearly all of them are ruled out without touching the recipe itself. After a second without crafting those are no longer in the processor's
/// cache, and fetching hundreds of them took longer than everything else.
/// The same rule as there: what is remembered only decides which recipes are asked, and rather too many than too few.
/// Only the lists that something in the grid belongs to are checked for changes: the game looks at no others.
/// </summary>
internal sealed class RecipeIndex
{
    static readonly AccessTools.FieldRef<System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>>, int> versionOf =
        AccessTools.FieldRefAccess<System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>>, int>("_version");
    static readonly ConditionalWeakTable<object, RecipeIndex> indexes = new();

    /// <summary>
    /// The game's lists as they are at one moment, to tell later whether that still holds. Only to be noted between two tasks of the game's thread: the game
    /// puts a recipe into the lists before all of its ingredients are there.
    /// </summary>
    internal sealed class Lists(System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> known)
    {
        readonly int version = versionOf(known);
        readonly int[] changes = [.. known.Values.Select(KnownItems<IRecipeBase>.ChangesOf)];
        public readonly System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> Known = known;
        public readonly IRecipeIngredientBase[] Keys = [.. known.Keys];
        public readonly List<IRecipeBase>[] All = [.. known.Values];

        /// <summary>No ingredient was added or taken away. A list that was replaced doesn't show here.</summary>
        public bool SameIngredients => version == versionOf(Known) && All.Length == Known.Count;

        public bool IsCurrent(int place)
        {
            var (key, list) = Known.GetAt(place);
            return ReferenceEquals(key, Keys[place]) && ReferenceEquals(list, All[place]) && KnownItems<IRecipeBase>.ChangesOf(list) == changes[place];
        }

        public bool IsCurrent()
        {
            if (!SameIngredients) return false;
            for (int place = 0; place < All.Length; place++) if (!IsCurrent(place)) return false;
            return true;
        }
    }

    readonly Lists noted;
    readonly IRecipeIngredientBase[] keys;
    readonly List<IRecipeBase>[] lists;
    /// <summary>
    /// "Odd" recipes, by the ingredients that list them: those that aren't once in the list of each of their ingredients and in no other, and those of a mod's own kind.
    /// </summary>
    readonly Dictionary<int, int[]> oddAt = [];
    /// <summary>The pattern of each of them, or <see cref="Unknown"/> if only the recipe itself can tell.</summary>
    readonly Dictionary<int, int> oddShape = [];
    const int Unknown = -2, NoIngredients = -1;
    /// <summary>Which ingredients want exactly this item.</summary>
    readonly Dictionary<(EnumItemClass, int), List<int>> exact = [];
    /// <summary>All other ingredients: with a wildcard, by tags, or with a rule of their own.</summary>
    readonly List<int> open = [];

    // All recipes in one row of numbers, for each: which one it is, how many ingredients it has, and the ingredients.
    // Then for each ingredient its recipes, as places in that row, in groups of the same pattern, and within a group in the order of the game's list.
    readonly GridRecipe[] recipes;
    readonly int[] row, listed, groupShape, groupEnd, firstGroup;
    readonly Dictionary<Shape, int> shapes = [];
    const int Shapeless = 0;

    readonly Dictionary<CollectibleObject, Contents> items = new(ReferenceEqualityComparer.Instance);

    /// <summary>What is known about an item: which ingredients it may be, in the game's order, and as one bit for each ingredient there is.</summary>
    sealed class Contents(int[] places, ulong[] bits, long recipes, bool ownRule, int[] odd)
    {
        public readonly int[] Places = places;
        public readonly long Recipes = recipes;
        public readonly bool OwnRule = ownRule;
        /// <summary>The odd recipes that are listed for it, as places in the row.</summary>
        public readonly int[] Odd = odd;
        public bool MayBe(int place) => (bits[place >> 6] & 1ul << place) != 0;
    }

    /// <summary>A pattern without the empty rows and columns around it.</summary>
    readonly record struct Shape(int Width, ulong Filled)
    {
        public static Shape Of(ulong filled, int width)
        {
            if (filled == 0) return default;
            ulong row = width == 64 ? ulong.MaxValue : (1ul << width) - 1, columns = 0;
            filled >>= BitOperations.TrailingZeroCount(filled) / width * width;
            for (ulong rest = filled; rest != 0; rest = width == 64 ? 0 : rest >> width) columns |= rest & row;
            int left = BitOperations.TrailingZeroCount(columns), wide = 64 - BitOperations.LeadingZeroCount(columns) - left;
            ulong trimmed = 0;
            for (ulong rest = filled; rest != 0; rest &= rest - 1)
            {
                int at = BitOperations.TrailingZeroCount(rest);
                trimmed |= 1ul << (at / width * wide + at % width - left);
            }
            return new(wide, trimmed);
        }
    }

    internal RecipeIndex(Lists noted)
    {
        this.noted = noted;
        keys = noted.Keys;
        lists = noted.All;
        for (int place = 0; place < keys.Length; place++)
        {
            if (keys[place].GetType() == typeof(FastSearchCraftingRecipeIngredient) && keys[place] is FastSearchCraftingRecipeIngredient { MatchingType: EnumRecipeMatchType.Exact, ResolvedItemStack.Collectible: { } item }
                && !RecipeLookup.HasOwnRule(item))
            {
                ref var same = ref CollectionsMarshal.GetValueRefOrAddDefault(exact, (item.ItemClass, item.Id), out _);
                (same ??= []).Add(place);
            }
            else open.Add(place);
        }

        // Each recipe once, and in which of the lists of its own ingredients it is missing, one bit each.
        var starts = new Dictionary<GridRecipe, int>(ReferenceEqualityComparer.Instance);
        List<GridRecipe> all = [];
        List<int> numbers = [], shapeOf = [];
        List<ulong> missing = [];
        List<bool> strange = [];
        List<int> lastAt = [];
        int entries = 0;
        for (int place = 0; place < lists.Length; place++)
        {
            foreach (var one in lists[place])
            {
                if (one is not GridRecipe recipe) continue;
                entries++;
                ref int start = ref CollectionsMarshal.GetValueRefOrAddDefault(starts, recipe, out bool seen);
                if (!seen)
                {
                    start = numbers.Count;
                    Add(recipe);
                }
                int number = numbers[start];
                bool wantsIt = false;
                var wanted = CollectionsMarshal.AsSpan(numbers).Slice(start + 2, numbers[start + 1]);
                for (int i = 0; i < wanted.Length; i++)
                {
                    if (wanted[i] != place) continue;
                    wantsIt = true;
                    missing[number] &= ~(1ul << i);
                }
                if (!wantsIt || lastAt[number] == place) strange[number] = true;
                lastAt[number] = place;
            }
        }
        recipes = [.. all];
        row = [.. numbers];
        for (int number = 0; number < strange.Count; number++) strange[number] |= missing[number] != 0;

        // The recipes of each ingredient, by pattern.
        listed = new int[entries];
        firstGroup = new int[lists.Length + 1];
        List<int> groups = [], ends = [], used = [];
        var next = new int[shapes.Count + 1];
        int end = 0;
        for (int place = 0; place < lists.Length; place++)
        {
            firstGroup[place] = groups.Count;
            HashSet<int>? odd = null;
            var here = CollectionsMarshal.AsSpan(lists[place]);
            foreach (var one in here)
            {
                if (one is not GridRecipe recipe) continue;
                int start = starts[recipe], number = row[start];
                if (strange[number])
                {
                    (odd ??= []).Add(start);
                    oddShape[start] = shapeOf[number];
                }
                else if (shapeOf[number] >= 0 && next[shapeOf[number]]++ == 0) used.Add(shapeOf[number]);
            }
            if (odd != null) oddAt[place] = [.. odd];
            foreach (int shape in used)
            {
                int count = next[shape];
                next[shape] = end;
                groups.Add(shape);
                ends.Add(end += count);
            }
            foreach (var one in here)
            {
                if (one is not GridRecipe recipe) continue;
                int start = starts[recipe], number = row[start];
                if (!strange[number] && shapeOf[number] >= 0) listed[next[shapeOf[number]]++] = start;
            }
            foreach (int shape in used) next[shape] = 0;
            used.Clear();
        }
        firstGroup[^1] = groups.Count;
        groupShape = [.. groups];
        groupEnd = [.. ends];

        void Add(GridRecipe recipe)
        {
            numbers.Add(all.Count);
            all.Add(recipe);
            int count = numbers.Count, shape = NoIngredients; // then it never matches
            numbers.Add(0);
            ulong lacks = 0, filled = 0;
            if (recipe.GetType() != typeof(GridRecipe)) shape = Unknown;
            else if (recipe.ResolvedIngredients is { } wanted)
            {
                if (wanted.Length > 64 || !recipe.Shapeless && (recipe.Width is <= 0 or > 64 || recipe.Height <= 0 || wanted.Length != recipe.Width * recipe.Height)) shape = Unknown;
                else for (int i = 0; i < wanted.Length; i++)
                {
                    if (wanted[i] is not { } ingredient) continue;
                    filled |= 1ul << i;
                    int place = RecipeLookup.PlaceOf(ingredient);
                    // The bits count the ingredients there are. One that isn't what it is listed under stays missing.
                    lacks |= 1ul << numbers[count];
                    numbers.Add(place >= 0 && place < keys.Length && RecipeLookup.IsSame(ingredient, keys[place]) ? place : -1);
                    numbers[count]++;
                }
                if (shape != Unknown) shape = !recipe.Shapeless ? ShapeNumber(Shape.Of(filled, recipe.Width))
                    // Without a pattern the game puts equal ingredients together, and a mod's item may count as equal to another one.
                    : wanted.Any(i => i is { MatchingType: EnumRecipeMatchType.Exact } && (StackOf(i)?.Collectible is not { } item || RecipeLookup.HasOwnEquality(item))) ? Unknown : Shapeless;
            }
            missing.Add(lacks);
            strange.Add(shape == Unknown);
            lastAt.Add(-1);
            shapeOf.Add(shape);
        }

        // Not through ingredient.ResolvedItemStack: asking for that can change the attributes of the listed one.
        ItemStack? StackOf(CraftingRecipeIngredient ingredient) =>
            RecipeLookup.OwnStackOf(ingredient) ?? (RecipeLookup.PlaceOf(ingredient) is >= 0 and int place && place < keys.Length ? keys[place].ResolvedItemStack : null);

        int ShapeNumber(Shape shape)
        {
            ref int number = ref CollectionsMarshal.GetValueRefOrAddDefault(shapes, shape, out bool seen);
            return seen ? number : number = shapes.Count;
        }
    }

    /// <summary>The recipes of an ingredient that have this pattern, as places in the row.</summary>
    ReadOnlySpan<int> Listed(int place, int shape)
    {
        for (int group = firstGroup[place]; group < firstGroup[place + 1]; group++)
            if (groupShape[group] == shape)
            {
                int start = group == 0 ? 0 : groupEnd[group - 1];
                return listed.AsSpan(start, groupEnd[group] - start);
            }
        return default;
    }

    static IEnumerable<MethodBase> OwnMethods => new[] { typeof(RecipeIndex), typeof(Lists), typeof(Contents), typeof(Shape) }.SelectMany(t => t.GetMethods(AccessTools.allDeclared));

    /// <summary>Has .NET compile what a search needs. Generic methods would need their types as well.</summary>
    public static void Compile()
    {
        foreach (var method in OwnMethods.Concat(RecipeLookup.Rules)) if (!method.IsGenericMethod) RuntimeHelpers.PrepareMethod(method.MethodHandle);
    }

    /// <summary>What to make an index from, or null if there is a good one already. Only on the game's thread.</summary>
    public static Lists? Note(IWorldAccessor world) => HasGoodOne(world) ? null : new Lists(world.FastSearchRecipesByIngredient);

    static bool HasGoodOne(IWorldAccessor world) => indexes.TryGetValue(world.FastSearchRecipesByIngredient, out var index) && index.noted.IsCurrent();

    /// <summary>Uses an index that was made aside, unless something has changed since or a search has made one. Only on the game's thread.</summary>
    public static void HandOver(IWorldAccessor world, RecipeIndex index, double ms)
    {
        if (index.noted.IsCurrent() && !HasGoodOne(world)) index.Use(world, ms);
    }

    void Use(IWorldAccessor world, double ms)
    {
        indexes.AddOrUpdate(noted.Known, this);
        world.Logger?.Notification("[MikeFix] Crafting: looked through the recipes of {0} ingredients in {1:0} ms, {2} recipes always have to be asked{3}", keys.Length, ms, oddShape.Count,
            TooManyOdd ? ", too many, so the game's own search is used" : "");
    }

    static RecipeIndex Make(IWorldAccessor world)
    {
        long start = Stopwatch.GetTimestamp();
        var index = new RecipeIndex(new Lists(world.FastSearchRecipesByIngredient));
        index.Use(world, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return index;
    }

    bool TooManyOdd => oddShape.Count > RecipeLookup.MostOdd;

    /// <returns>False if the game's own search has to decide.</returns>
    public static bool TryFind(IPlayer player, IWorldAccessor world, ItemSlot[] slots, int width, out GridRecipe? found)
    {
        found = null;
        if (width <= 0 || slots.Length > 64 || slots.Length % width != 0) return false;
        ulong filled = 0;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].Itemstack is not { } stack) continue;
            if (stack.StackSize <= 0 || stack.Collectible == null) return false;
            filled |= 1ul << i;
        }
        if (filled == 0) return true;
        if (!indexes.TryGetValue(world.FastSearchRecipesByIngredient, out var index) || !index.noted.SameIngredients || index.TooManyOdd && !index.noted.IsCurrent()) index = Make(world);
        if (index.TooManyOdd) return false;
        var contents = index.ContentsOf(slots, filled);
        if (!index.IsCurrent(contents))
        {
            index = Make(world);
            if (index.TooManyOdd) return false;
            contents = index.ContentsOf(slots, filled);
        }
        found = index.Find(player, world, slots, width, contents, Shape.Of(filled, width));
        return true;
    }

    /// <summary>What is in each filled slot.</summary>
    Contents[] ContentsOf(ItemSlot[] slots, ulong filled)
    {
        var all = new Contents[BitOperations.PopCount(filled)];
        int i = 0;
        lock (items)
            for (ulong rest = filled; rest != 0; rest &= rest - 1)
            {
                var item = slots[BitOperations.TrailingZeroCount(rest)].Itemstack.Collectible;
                all[i++] = items.TryGetValue(item, out var contents) ? contents : items[item] = LookUp(item);
            }
        return all;
    }

    /// <summary>The ingredients that an item could be, going by its code alone.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    Contents LookUp(CollectibleObject item)
    {
        var found = new List<int>(exact.GetValueOrDefault((item.ItemClass, item.Id)) ?? []);
        foreach (int place in open) if (RecipeLookup.MayBe(keys[place], item)) found.Add(place);
        found.Sort(); // the game goes through them in this order
        var bits = new ulong[(keys.Length + 63) / 64];
        long recipes = 0;
        HashSet<int>? oddHere = null;
        foreach (int place in found)
        {
            bits[place >> 6] |= 1ul << place;
            recipes += lists[place].Count;
            if (oddAt.TryGetValue(place, out var some)) (oddHere ??= []).UnionWith(some);
        }
        return new([.. found], bits, recipes, RecipeLookup.HasOwnRule(item), oddHere?.ToArray() ?? []);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    bool IsCurrent(Contents[] contents)
    {
        for (int i = 0; i < contents.Length; i++)
        {
            if (Array.IndexOf(contents, contents[i], 0, i) >= 0) continue;
            foreach (int place in contents[i].Places) if (!noted.IsCurrent(place)) return false;
        }
        return true;
    }

    /// <summary>
    /// Compiled completely the first time. Otherwise .NET compiles it again in the middle of a long loop, which was the longest search of all, 6 ms.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    GridRecipe? Find(IPlayer player, IWorldAccessor world, ItemSlot[] slots, int width, Contents[] contents, Shape shape)
    {
        // A recipe that matches uses every item, so it is among those of the one with the fewest.
        var rarest = contents[0];
        bool ownRules = false;
        foreach (var one in contents)
        {
            if (one.Recipes < rarest.Recipes) rarest = one;
            ownRules |= one.OwnRule;
        }
        var matches = new List<Match>(); // not kept: a mod may search again while it is asked about a recipe
        if (shapes.TryGetValue(shape, out int pattern)) foreach (int place in rarest.Places)
            foreach (int start in Listed(place, pattern))
                if (Fits(start) && !WasBefore(start, place, rarest)) Ask(start, false);
        if (Decide(false) is { } shaped) return shaped;

        // Without a pattern the game puts equal stacks together first. Every item still counts at least once, unless one has a rule of its own for what equals it.
        // Then only the first slot is certain to.
        matches.Clear();
        var certain = ownRules ? contents[0] : rarest;
        foreach (int place in certain.Places)
            foreach (int start in Listed(place, Shapeless))
                if (MayMatch(start) && !WasBefore(start, place, certain)) Ask(start, true);
        return Decide(true);

        // The same pattern, so the first filled slot meets the first ingredient, and so on. -1 is one that can't be told by its number.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        bool Fits(int start)
        {
            for (int i = 0; i < contents.Length; i++) if (row[start + 2 + i] is >= 0 and int place && !contents[i].MayBe(place)) return false;
            return true;
        }

        // Without a pattern: something for every ingredient, and an ingredient for every item.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        bool MayMatch(int start)
        {
            var wanted = row.AsSpan(start + 2, row[start + 1]);
            bool all = !ownRules;
            foreach (int place in wanted)
            {
                bool any = place < 0;
                all &= !any;
                for (int i = 0; !any && i < contents.Length; i++) any = contents[i].MayBe(place);
                if (!any) return false;
            }
            for (int i = 0; all && i < contents.Length; i++)
            {
                bool any = false;
                foreach (int place in wanted) if (contents[i].MayBe(place)) { any = true; break; }
                if (!any) return false;
            }
            return true;
        }

        // An item that fits two ingredients of a recipe finds it twice.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        bool WasBefore(int start, int place, Contents item)
        {
            foreach (int other in row.AsSpan(start + 2, row[start + 1])) if (other >= 0 && other < place && item.MayBe(other)) return true;
            return false;
        }

        void Ask(int start, bool shapeless, bool odd = false)
        {
            var recipe = recipes[row[start]];
            if (recipe.Enabled && recipe.Shapeless == shapeless && recipe.Matches(player, world, slots, width)) matches.Add(new(recipe, odd ? -1 : start));
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        GridRecipe? Decide(bool shapeless)
        {
            int usual = matches.Count;
            for (int i = 0; i < contents.Length; i++)
            {
                foreach (int start in contents[i].Odd)
                {
                    int its = oddShape[start];
                    if (its != Unknown && !(shapeless ? its == Shapeless && MayMatch(start) : its != Shapeless && its == pattern && Fits(start))) continue;
                    bool before = false;
                    for (int j = 0; !before && j < i; j++) before = contents[j].Odd.AsSpan().Contains(start);
                    if (!before) Ask(start, shapeless, odd: true);
                }
            }
            return matches.Count == 0 ? null : FirstListed(matches, matches.Count > usual, slots, contents, shapeless ? Shapeless : pattern);
        }
    }

    /// <summary>A recipe that matches, and where it stands in the row: -1 for one that always has to be asked.</summary>
    readonly record struct Match(GridRecipe Recipe, int Start);

    static bool Contains(List<Match> matches, GridRecipe recipe)
    {
        foreach (var one in matches) if (ReferenceEquals(one.Recipe, recipe)) return true;
        return false;
    }

    /// <summary>
    /// Of those that match the game takes the one it lists first: slot by slot, ingredient by ingredient, recipe by recipe. It lists a recipe only if one of the
    /// items fits an ingredient, this time with tags and attributes. So there may be none.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    GridRecipe? FirstListed(List<Match> matches, bool anyOdd, ItemSlot[] slots, Contents[] contents, int shape)
    {
        int filled = 0;
        foreach (var slot in slots)
        {
            if (slot.Itemstack is not { } stack) continue;
            foreach (int place in contents[filled++].Places)
            {
                if (anyOdd)
                {
                    if (!keys[place].SatisfiesAsIngredient(stack, false)) continue;
                    foreach (var one in lists[place]) if (one is GridRecipe recipe && Contains(matches, recipe)) return recipe;
                    continue;
                }
                // The others are listed under their own ingredients and nowhere else, so most lists needn't be read.
                GridRecipe? only = null;
                bool several = false;
                foreach (var match in matches)
                    if (row.AsSpan(match.Start + 2, row[match.Start + 1]).Contains(place)) (several, only) = (only != null, match.Recipe);
                if (only == null || !keys[place].SatisfiesAsIngredient(stack, false)) continue;
                if (!several) return only;
                foreach (int start in Listed(place, shape))
                    foreach (var match in matches) if (match.Start == start) return match.Recipe;
            }
        }
        return null;
    }
}
