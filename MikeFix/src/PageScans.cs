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
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using FastSearch = System.Collections.Generic.OrderedDictionary<Vintagestory.API.Common.IRecipeIngredientBase, System.Collections.Generic.List<Vintagestory.API.Common.IRecipeBase>>;

namespace MikeFix;

/// <summary>
/// Building an item's handbook page goes through every stack in the game about five times, and through every
/// grid recipe and creature, to find the few that have to do with the item. This notes once per world what
/// each of them could be listed for. The game's loops then only get those entries, in the same order, and
/// still decide for themselves: an entry too many costs a little time, so in doubt it goes in.
/// </summary>
internal sealed class PageIndex
{
    /// <summary>Entries by the item they have to do with, and those that need checking for every item.</summary>
    internal sealed class ByItem
    {
        readonly Dictionary<(EnumItemClass, int), List<int>> byId = [];
        readonly List<int> always = [];

        public void Always(int entry)
        {
            if (always.Count == 0 || always[^1] != entry) always.Add(entry);
        }

        public void Add(int entry, ItemStack? about, System.Func<Type, bool> comparesIdFirst)
        {
            if (about == null) return;
            if (about.Collectible == null || !comparesIdFirst(about.Collectible.GetType()))
            {
                Always(entry);
                return;
            }
            if (!byId.TryGetValue((about.Class, about.Id), out var entries)) byId[(about.Class, about.Id)] = entries = [];
            if (entries.Count == 0 || entries[^1] != entry) entries.Add(entry);
        }

        /// <summary>Like Always, for an entry that isn't the latest. Ignores negative ones.</summary>
        public void AddLate(int entry)
        {
            int at = always.BinarySearch(entry);
            if (entry >= 0 && at < 0) always.Insert(~at, entry);
        }

        /// <summary>In the original order, each entry once.</summary>
        public IEnumerable<int> For(ItemStack target)
        {
            if (!byId.TryGetValue((target.Class, target.Id), out var own)) return always;
            var all = new List<int>(always.Count + own.Count);
            int a = 0, b = 0;
            while (a < always.Count || b < own.Count)
            {
                int next = b == own.Count || (a < always.Count && always[a] <= own[b]) ? always[a++] : own[b++];
                if (all.Count == 0 || all[^1] != next) all.Add(next);
            }
            return all;
        }
    }

    readonly ICoreClientAPI capi;
    readonly ItemStack[] stacks;
    readonly List<GridRecipe> gridRecipes;
    readonly FastSearch ingredients;
    readonly List<EntityProperties> entities;
    readonly int gridRecipeCount, ingredientCount, entityCount, gridRecipeChanges, ingredientChanges, entityChanges;
    static readonly AccessTools.FieldRef<FastSearch, int> changesOf = AccessTools.FieldRefAccess<FastSearch, int>("_version");
    readonly IEnumerator<bool> steps;

    readonly ByItem firstLoop = new(), harvested = new(), createdBy = new(), recipesFor = new(), usedAs = new(), droppedByEntity = new();
    readonly List<ItemStack> containers = [];
    readonly List<(CollectibleObject Collectible, List<int> Positions)> byPath = [];
    readonly Dictionary<IngredientKey, ItemStack[]> matching = [];
    ItemStack[] containerArray = [];

    public bool Ready { get; private set; }
    public TimeSpan Took { get; private set; }

    public PageIndex(ICoreClientAPI capi, ItemStack[] stacks)
    {
        this.capi = capi;
        this.stacks = stacks;
        gridRecipes = capi.World.GridRecipes;
        ingredients = capi.World.FastSearchRecipesByIngredient;
        entities = capi.World.EntityTypes;
        gridRecipeCount = gridRecipes.Count;
        ingredientCount = ingredients.Count;
        entityCount = entities.Count;
        gridRecipeChanges = KnownItems<GridRecipe>.ChangesOf(gridRecipes);
        ingredientChanges = changesOf(ingredients);
        entityChanges = KnownItems<EntityProperties>.ChangesOf(entities);
        steps = Build().GetEnumerator();
    }

    /// <summary>False if recipes or creatures were added or replaced since.</summary>
    public bool UpToDate =>
        ReferenceEquals(gridRecipes, capi.World.GridRecipes) && gridRecipeChanges == KnownItems<GridRecipe>.ChangesOf(gridRecipes)
        && ReferenceEquals(ingredients, capi.World.FastSearchRecipesByIngredient) && ingredientChanges == changesOf(ingredients)
        && ReferenceEquals(entities, capi.World.EntityTypes) && entityChanges == KnownItems<EntityProperties>.ChangesOf(entities);

    /// <summary>Does a small part of the work. True once there is none left.</summary>
    public bool Step()
    {
        if (Ready) return true;
        long started = Stopwatch.GetTimestamp();
        Ready = !steps.MoveNext();
        Took += Stopwatch.GetElapsedTime(started);
        return Ready;
    }

    readonly Dictionary<Type, bool> equalsById = [], satisfiesById = [];

    bool EqualsById(Type type)
    {
        if (!equalsById.TryGetValue(type, out bool simple)) equalsById[type] = simple = StackIndex.ComparesIdFirst(type, nameof(MikeFixConfig.NarrowHandbookPages));
        return simple;
    }

    bool SatisfiesById(Type type)
    {
        if (satisfiesById.TryGetValue(type, out bool simple)) return simple;
        var satisfies = type.GetMethod(nameof(CollectibleObject.Satisfies), [typeof(ItemStack), typeof(ItemStack)]);
        return satisfiesById[type] = satisfies?.DeclaringType == typeof(CollectibleObject) && !HandbookPatch.IsPatched(nameof(MikeFixConfig.NarrowHandbookPages), satisfies);
    }

    IEnumerable<bool> Build()
    {
        var workable = DistinctIngredients(capi.GetKnappingRecipes().Select(r => r.Ingredient).Concat(capi.GetClayformingRecipes().Select(r => r.Ingredient)));
        var positions = new Dictionary<CollectibleObject, List<int>>(ReferenceEqualityComparer.Instance);
        int hottest = -1, hottestOwn = -1, highest = int.MinValue, highestOwn = int.MinValue;
        for (int i = 0; i < stacks.Length; i++)
        {
            var stack = stacks[i];
            if (stack?.Collectible is not { } collectible) // leave whatever the game does with it to the game
            {
                firstLoop.Always(i);
                harvested.Always(i);
                createdBy.Always(i);
                containers.Add(stack!);
                continue;
            }
            int n = i;
            Try(firstLoop, i, () =>
            {
                if (collectible.GetCombustibleProperties(capi.World, stack, null) is { } fuel && fuel.BurnTemperature > highest) (hottest, highest) = (n, fuel.BurnTemperature);
                if (collectible.CombustibleProps is { } own && own.BurnTemperature > highestOwn) (hottestOwn, highestOwn) = (n, own.BurnTemperature);
                if (stack.ItemAttributes?.KeyExists("cookingContainerSlots") == true || collectible is BlockToolMold or BlockIngotMold or BlockAnvil) firstLoop.Always(n);
                AddDrops(n, stack);
            });
            Try(harvested, i, () => AddHarvest(n, stack));
            Try(createdBy, i, () => AddCreatedBy(n, stack, workable));
            if (IsContainer(stack)) containers.Add(stack);

            if (!positions.TryGetValue(collectible, out var same))
            {
                positions[collectible] = same = [];
                byPath.Add((collectible, same));
            }
            same.Add(i);
            if (i % 50 == 49) yield return false;
        }
        // The game only wants to know how hot the hottest fuel burns; A Culinary Artillery asks the same of
        // the fuel's own properties. Sorting all of them for every question took most of an ingot's page.
        firstLoop.AddLate(hottest);
        firstLoop.AddLate(hottestOwn);
        containerArray = [.. containers];
        byPath.Sort((a, b) => string.CompareOrdinal(a.Collectible.Code.Path, b.Collectible.Code.Path));
        yield return false;

        for (int i = 0; i < gridRecipeCount; i++)
        {
            var recipe = gridRecipes[i];
            int n = i;
            Try(recipesFor, i, () =>
            {
                recipesFor.Add(n, recipe.RecipeOutput.ResolvedItemStack, SatisfiesById);
                foreach (var ingredient in recipe.ResolvedIngredients!) recipesFor.Add(n, ingredient?.ReturnedStack?.ResolvedItemStack, SatisfiesById);
            });
            if (i % 1000 == 999) yield return false;
        }
        for (int i = 0; i < ingredientCount; i++)
        {
            var ingredient = ingredients.GetAt(i).Key;
            if (ingredient.GetType() == typeof(FastSearchCraftingRecipeIngredient) && ingredient.MatchingType == EnumRecipeMatchType.Exact && ingredient.ResolvedItemStack is { } exact)
                usedAs.Add(i, exact, SatisfiesById);
            else usedAs.Always(i);
            if (i % 2000 == 1999) yield return false;
        }
        for (int i = 0; i < entityCount; i++)
        {
            int n = i;
            Try(droppedByEntity, i, () => AddEntityDrops(n, entities[n]));
            if (i % 20 == 19) yield return false;
        }
    }

    /// <summary>If the game's code can't handle an entry, let it find that out where it always did.</summary>
    static void Try(ByItem list, int entry, Action add)
    {
        try { add(); }
        catch (Exception) { list.Always(entry); }
    }

    void AddDrops(int i, ItemStack stack)
    {
        if (stack.Block is not { } block) return;
        // Some blocks roll dice here, so count what they can drop as well as what they did drop this time.
        foreach (var drop in block.Drops ?? []) firstLoop.Add(i, drop?.ResolvedItemstack, EqualsById);
        foreach (var drop in block.GetDropsForHandbook(stack, capi.World.Player) ?? []) firstLoop.Add(i, drop.ResolvedItemstack, EqualsById);
    }

    void AddHarvest(int i, ItemStack stack)
    {
        if (stack.Block is not { } block) return;
        var harvest = block.GetBehavior<BlockBehaviorHarvestable>()?.harvestedStacks ?? block.GetBehavior<BlockBehaviorFruitingBush>()?.harvestedStacks;
        if (harvest == null && block is BlockFruitTreeBranch branch && branch.TypeProps.TryGetValue(stack.Attributes.GetString("type", "unknown"), out var props)) harvest = props.FruitStacks;
        foreach (var drop in harvest ?? []) harvested.Add(i, drop?.ResolvedItemstack, EqualsById);
    }

    void AddCreatedBy(int i, ItemStack stack, List<CraftingRecipeIngredient> workable)
    {
        var world = capi.World;
        var collectible = stack.Collectible;
        var attributes = stack.ItemAttributes;
        var info = collectible.GetBehavior<CollectibleBehaviorHandbookTextAndExtraInfo>();
        void Makes(ItemStack? made) => createdBy.Add(i, made, EqualsById);

        var smelted = collectible.GetCombustibleProperties(world, stack, null)?.SmeltedStack?.ResolvedItemstack;
        if (collectible is BlockFruitPress or BlockQuern || smelted?.Collectible is ItemIngot || collectible.GetCollectibleInterface<IAnvilWorkable>() != null
            || workable.Any(w => w.SatisfiesAsIngredient(stack, false))
            || attributes?.IsTrue("isFlux") == true || HasOwnTags(collectible) || collectible.GetTags(stack).Overlaps(in fluxTag())) createdBy.Always(i);

        Makes(smelted);
        foreach (var burnt in attributes?["beehivekiln"].AsObject<Dictionary<string, JsonItemStack>>()?.Values.AsEnumerable() ?? [])
        {
            if (burnt != null && burnt.Resolve(world, "beehivekiln-burn")) Makes(burnt.ResolvedItemstack);
        }
        var carburized = attributes?["carburizableProps"]?["carburizedOutput"]?.AsObject<JsonItemStack>(null, collectible.Code.Domain);
        if (carburized != null && carburized.Resolve(world, "carburizable handbook")) Makes(carburized.ResolvedItemstack);
        Makes(collectible.GetGrindingProperties(world, stack)?.GroundStack.ResolvedItemstack);
        Makes(collectible.GetCrushingProperties(world, stack)?.CrushedStack.ResolvedItemstack);
        if (collectible is ItemOre)
        {
            var nugget = world.GetItem(new AssetLocation("nugget-" + collectible.Variant["ore"].Replace("quartz_", "").Replace("galena_", "")));
            if (nugget != null) Makes(new ItemStack(nugget));
        }
        if (attributes?["juiceableProperties"].Exists == true)
        {
            if (info == null) createdBy.Always(i);
            else if (info.getjuiceableProps(stack) is { } juice)
            {
                Makes(juice.LiquidStack?.ResolvedItemstack);
                Makes(juice.PressedStack?.ResolvedItemstack);
                Makes(juice.ReturnStack?.ResolvedItemstack);
            }
        }
        if (collectible.GetCollectibleBehavior<CollectibleBehaviorSqueezable>(true) is { ReturnStacks: not null } squeezable)
        {
            foreach (var left in squeezable.ReturnStacks) Makes(left?.ResolvedItemstack);
            if (squeezable.SqueezedLiquid != null) Makes(new ItemStack(squeezable.SqueezedLiquid));
        }
        if (collectible.GetCollectibleBehavior<CollectibleBehaviorGroundStoredProcessable>(true) is { } processable)
        {
            foreach (var made in processable.ProcessedStacks ?? []) Makes(made?.ResolvedItemstack);
            Makes(processable.RemainingItem?.ResolvedItemstack);
        }
        if (attributes?["distillationProps"].Exists == true)
        {
            if (info == null) createdBy.Always(i);
            else Makes(info.getDistillationProps(stack)?.DistilledStack?.ResolvedItemstack);
        }
        foreach (var change in collectible.GetTransitionableProperties(world, stack, null) ?? []) Makes(change.TransitionedStack?.ResolvedItemstack);
    }

    static readonly AccessTools.FieldRef<TagSet> fluxTag = AccessTools.StaticFieldRefAccess<TagSet>(AccessTools.Field(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "fluxTag"));

    readonly Dictionary<Type, bool> ownTags = [];

    /// <summary>The game asks for these with the page's item instead of the block's own stack, so they may differ per page.</summary>
    bool HasOwnTags(CollectibleObject collectible)
    {
        var type = collectible.GetType();
        if (ownTags.TryGetValue(type, out bool own)) return own;
        return ownTags[type] = type.GetMethod(nameof(CollectibleObject.GetTags), [typeof(ItemStack)])?.DeclaringType != typeof(CollectibleObject);
    }

    void AddEntityDrops(int i, EntityProperties entity)
    {
        if (entity.Drops == null) return; // the game skips these altogether
        foreach (var drop in entity.Drops) droppedByEntity.Add(i, drop.ResolvedItemstack, EqualsById);
        foreach (var drop in entity.Attributes?["harvestableDrops"]?.AsArray<BlockDropItemStack>() ?? [])
        {
            drop.Resolve(capi.World, "handbook info", new AssetLocation());
            droppedByEntity.Add(i, drop.ResolvedItemstack, EqualsById);
        }
    }

    /// <summary>True for everything the game might list as a place to store something.</summary>
    static bool IsContainer(ItemStack stack) =>
        stack.Collectible is BlockShelf or BlockToolRack or BlockPlantContainer or BlockTroughBase or BlockAnimalTrap or BlockMoldRack or BlockBookshelf
            or BlockScrollRack or BlockDisplayCase or BlockAntlerMount or BlockOmokTable or BlockCrock
        || stack.Block?.GetBehavior<BlockBehaviorDisplay>()?.PlacementSurfaces is { Length: > 0 }
        || stack.Collectible.GetCollectibleInterface<ILiquidInterface>() != null
        || stack.ItemAttributes?["allowedDresstypes"].Exists == true;

    static List<CraftingRecipeIngredient> DistinctIngredients(IEnumerable<CraftingRecipeIngredient?> all) =>
        all.Where(i => i != null).DistinctBy(i => i!.MatchingType == EnumRecipeMatchType.Exact ? (object)i : IngredientKey.Of(i)).ToList()!;

    ItemStack[] Pick(ByItem list, ItemStack target) => list.For(target).Select(i => stacks[i]).ToArray();

    bool CanNarrow(ItemStack? target) => Ready && target?.Collectible != null && EqualsById(target.Collectible.GetType());

    public ItemStack[] FirstLoop(ItemStack? target) => CanNarrow(target) ? Pick(firstLoop, target!) : stacks;
    public ItemStack[] Harvested(ItemStack? target) => CanNarrow(target) ? Pick(harvested, target!) : stacks;
    public ItemStack[] CreatedBy(ItemStack? target) => CanNarrow(target) ? Pick(createdBy, target!) : stacks;
    public ItemStack[] StorableIn(ItemStack? target) => CanNarrow(target) ? containerArray : stacks;
    public ItemStack[] StoredIn(ItemStack? target) => CanNarrow(target) && !IsContainer(target!) ? [] : stacks;

    public List<GridRecipe> RecipesFor(ItemStack? target) =>
        CanNarrow(target) ? recipesFor.For(target!).Select(i => gridRecipes[i]).ToList() : gridRecipes;

    public List<EntityProperties> DroppedByEntity(ItemStack? target) =>
        CanNarrow(target) ? droppedByEntity.For(target!).Select(i => entities[i]).ToList() : entities;

    public FastSearch UsedAs(ItemStack? target)
    {
        if (!CanNarrow(target)) return ingredients;
        var some = new FastSearch(ReferenceEqualityComparer.Instance);
        foreach (int i in usedAs.For(target!))
        {
            var entry = ingredients.GetAt(i);
            if (CannotMatch(entry.Key, target!)) continue;
            some.Add(entry.Key, entry.Value);
        }
        return some;
    }

    /// <summary>A quick no for most wildcard ingredients: the item's code has to start like the wildcard does.</summary>
    static bool CannotMatch(IRecipeIngredientBase ingredient, ItemStack target)
    {
        if (ingredient.GetType() != typeof(FastSearchCraftingRecipeIngredient) || ingredient.MatchingType == EnumRecipeMatchType.Exact) return false;
        if (ingredient.Type != target.Class) return true;
        var path = ingredient.Code?.Path;
        int star = path?.IndexOf('*') ?? -1;
        return star > 0 && !path!.Contains('(') && !target.Collectible.Code.Path.AsSpan().StartsWith(path.AsSpan(0, star), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What decides which stacks a wildcard ingredient accepts.</summary>
    readonly record struct IngredientKey(EnumItemClass Type, string? Code, string? Allowed, string? Skipped, object Tags)
    {
        public static IngredientKey Of(CraftingRecipeIngredient i) => new(i.Type, i.Code?.ToString(),
            i.AllowedVariants == null ? null : string.Join('|', i.AllowedVariants), i.SkipVariants == null ? null : string.Join('|', i.SkipVariants), i.Tags);
    }

    /// <summary>The stacks a wildcard ingredient accepts. The recipe display asks again for every recipe it shows.</summary>
    public ItemStack[] Matching(IRecipeIngredient wanted)
    {
        if (!Ready || wanted is not CraftingRecipeIngredient ingredient || wanted.GetType() != typeof(CraftingRecipeIngredient)
            || ingredient.MatchingType == EnumRecipeMatchType.Exact) return stacks;
        var key = IngredientKey.Of(ingredient);
        if (matching.TryGetValue(key, out var known)) return known;
        return matching[key] = Beginning(ingredient.Code?.Path).Where(stack => ingredient.SatisfiesAsIngredient(stack, false)).ToArray();
    }

    /// <summary>The stacks whose code starts with the part before the first wildcard, in the original order.</summary>
    IEnumerable<ItemStack> Beginning(string? path)
    {
        int star = path?.IndexOf('*') ?? -1;
        if (star <= 0 || path!.Contains('(')) return stacks;
        var beginning = path[..star];
        int low = 0, high = byPath.Count;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (string.CompareOrdinal(byPath[middle].Collectible.Code.Path, beginning) < 0) low = middle + 1;
            else high = middle;
        }
        var found = new List<int>();
        for (; low < byPath.Count && byPath[low].Collectible.Code.Path.StartsWith(beginning, StringComparison.Ordinal); low++) found.AddRange(byPath[low].Positions);
        found.Sort();
        return found.Select(i => stacks[i]);
    }
}

/// <summary>Hands the game's page-building loops the entries from the PageIndex instead of everything there is.</summary>
internal static class PageScans
{
    public const string Name = "handbook page index";
    static readonly ConditionalWeakTable<ItemStack[], PageIndex> indexes = new();
    static readonly ConditionalWeakTable<List<EntityProperties>, List<EntityProperties>> withDiet = new();
    static bool gaveUp;

    public static void Apply(Harmony harmony)
    {
        var info = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
        var narrow = new HarmonyMethod(typeof(PageScans), nameof(Transpiler));
        foreach (var name in loops.Keys.Concat(lists.Keys).Distinct())
            harmony.Patch(AccessTools.Method(info, name) ?? throw new MissingMethodException(info.Name + "." + name), transpiler: narrow);
        harmony.Patch(AccessTools.Method(typeof(SlideshowGridRecipeTextComponent), "MatchIngredients") ?? throw new MissingMethodException("SlideshowGridRecipeTextComponent.MatchIngredients"),
            prefix: new HarmonyMethod(typeof(PageScans), nameof(MatchPrefix)));
    }

    /// <summary>Which method narrows the loop over all stacks in each section.</summary>
    static readonly Dictionary<string, string> loops = new()
    {
        ["GetHandbookInfo"] = nameof(FirstLoop), ["addObtainedThroughInfo"] = nameof(Harvested), ["addCreatedByInfo"] = nameof(CreatedBy),
        ["addStorableInfo"] = nameof(StorableIn), ["addStoredInInfo"] = nameof(StoredIn),
    };

    /// <summary>The same for other lists, by the property they come from.</summary>
    static readonly Dictionary<string, (string Property, string Narrow)> lists = new()
    {
        ["addObtainedThroughInfo"] = (nameof(IWorldAccessor.EntityTypes), nameof(DroppedByEntity)),
        ["addCreatedByInfo"] = (nameof(IWorldAccessor.GridRecipes), nameof(RecipesFor)),
        ["addIngredientForInfo"] = (nameof(IWorldAccessor.FastSearchRecipesByIngredient), nameof(UsedAs)),
        ["addEatenByInfo"] = (nameof(IWorldAccessor.EntityTypes), nameof(WithDiet)),
    };

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var args = original.GetParameters().Select((p, i) => (p.Name, Index: i + 1)).ToDictionary(p => p.Name!, p => p.Index);

        // Calls the method with what is on the stack, followed by the arguments it names.
        void Narrow(int after, string name)
        {
            var method = AccessTools.Method(typeof(PageScans), name);
            var added = method.GetParameters().Skip(1).Select(p => CodeInstruction.LoadArgument(args[p.Name!])).Append(new CodeInstruction(OpCodes.Call, method));
            code.InsertRange(after + 1, added);
        }

        if (loops.TryGetValue(original.Name, out var loop))
        {
            // "foreach (var x in allStacks)" begins by copying the array to a local. Everything else that is
            // given allStacks, such as the recipe display and other mods, still gets all of them.
            var starts = Enumerable.Range(0, code.Count - 1).Where(i => code[i].IsLdarg(args["allStacks"]) && code[i + 1].IsStloc()).ToList();
            if (starts.Count != 1) throw new InvalidOperationException($"expected one loop over all stacks in {original.Name}, found {starts.Count}");
            Narrow(starts[0], loop);
        }
        if (lists.TryGetValue(original.Name, out var list))
        {
            var getter = AccessTools.PropertyGetter(typeof(IWorldAccessor), list.Property);
            var uses = Enumerable.Range(0, code.Count).Where(i => code[i].Calls(getter)).ToList();
            if (uses.Count != 1) throw new InvalidOperationException($"expected one use of {list.Property} in {original.Name}, found {uses.Count}");
            Narrow(uses[0], list.Narrow);
        }
        return code;
    }

    /// <summary>The first loop of a page. If the index isn't finished yet, this finishes it.</summary>
    static ItemStack[] FirstLoop(ItemStack[] all, ItemSlot inSlot, ICoreClientAPI capi)
    {
        if (!MF.Config.NarrowHandbookPages || gaveUp || IndexFor(capi, all) is not { } index) return all;
        while (true)
        {
            if (Step(capi, index)) break;
            SlicedWork.Pause();
        }
        return gaveUp || !MayNarrow("GetHandbookInfo", inSlot.Itemstack) ? all : index.FirstLoop(inSlot.Itemstack);
    }

    static PageIndex? IndexFor(ICoreClientAPI capi, ItemStack[] all)
    {
        if (!ReferenceEquals(all, ObjectCacheUtil.TryGet<ItemStack[]>(capi, "handbookallstacks"))) return null;
        if (indexes.TryGetValue(all, out var index) && index.UpToDate) return index;
        index = new PageIndex(capi, all);
        indexes.AddOrUpdate(all, index);
        return index;
    }

    static bool Step(ICoreClientAPI capi, PageIndex index)
    {
        if (index.Ready) return true;
        try
        {
            if (!index.Step()) return false;
            capi.Logger.VerboseDebug("[mikefix] Handbook page index ready, took {0:0} ms", index.Took.TotalMilliseconds);
        }
        catch (Exception e)
        {
            gaveUp = true;
            capi.Logger.Warning("[mikefix] Could not index the handbook, so item pages go through everything until the game restarts: {0}", e);
        }
        return true;
    }

    internal static readonly Dictionary<string, Rewriters> rewriters = loops.Keys.Concat(lists.Keys).Distinct()
        .ToDictionary(name => name, name => new Rewriters(AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), name)));
    static readonly Rewriters matching = new(AccessTools.Method(typeof(SlideshowGridRecipeTextComponent), "MatchIngredients"));

    /// <summary>
    /// Whether a section of an item's page only looks for what the game looks for. If a mod has rewritten it to show more, it gets everything to choose from.
    /// </summary>
    internal static bool MayNarrow(string section, ItemStack? stack)
    {
        foreach (var t in rewriters[section].Now)
        {
            if (AddedCalls.AreAll(t, section)) continue;
            var reader = OwnAttributes.ReaderOf(t, section);
            bool groups = reader == null && GroupedPages.IsTheirs(t);
            if (stack != null && (reader != null ? !OwnAttributes.HoldsClothes(reader, section, stack) : groups && !GroupedPages.Has(stack))) continue;
            if (OtherMods.IsIgnored(nameof(MikeFixConfig.NarrowHandbookPages), rewriters[section].Method, t)) continue;
            StepAside.Note(nameof(MikeFixConfig.NarrowHandbookPages), rewriters[section].Method, [t], stack != null && (reader != null || groups) ? " on some handbook pages" : "");
            return false;
        }
        return true;
    }

    /// <summary>As an object or just its number. The short forms for the first four are never a mod's own.</summary>
    static int LocalOf(CodeInstruction i) => i.operand switch { LocalBuilder l => l.LocalIndex, IConvertible n => n.ToInt32(null), _ => -1 };

    /// <summary>
    /// GlassMaking only puts calls of its own between the game's code, to add to the page. They can't notice a shorter list: they are made once and not for each
    /// item, and get nothing but what the section itself was given (the whole list) and the page so far. Only the game itself has GlassMaking's change, not a server.
    /// </summary>
    static class AddedCalls
    {
        static readonly ConcurrentDictionary<(MethodInfo Transpiler, string Section), bool> known = new();

        /// <summary>Whether such calls are all that a mod changes.</summary>
        public static bool AreAll(MethodInfo transpiler, string section) => known.GetOrAdd((transpiler, section), k =>
        {
            try { return Find(k.Transpiler, AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), k.Section)); }
            catch (Exception) { return false; } // can't tell
        });

        static bool Find(MethodInfo transpiler, MethodInfo section)
        {
            var (before, after) = Rewriters.BeforeAndAfter(transpiler, section);
            var locals = section.GetMethodBody()!.LocalVariables;
            var games = before.Select(i => i.operand).OfType<MethodInfo>().ToHashSet();
            var places = before.SelectMany((i, at) => i.labels.Select(label => (label, at))).ToDictionary(x => x.label, x => x.at);
            var jumps = before.SelectMany((i, at) => (i.operand switch { Label one => [one], Label[] many => many, _ => System.Array.Empty<Label>() }).Select(to => (From: at, To: places[to]))).ToArray();

            bool Given(CodeInstruction i) => i.labels.Count == 0 && i.blocks.Count == 0 && (i.IsLdarg() || i.opcode == OpCodes.Ldstr || i.opcode == OpCodes.Ldnull || i.LoadsConstant()
                || (i.opcode == OpCodes.Ldloc || i.opcode == OpCodes.Ldloc_S) && LocalOf(i) is >= 0 and var n && n < locals.Count && locals[n].LocalType == typeof(List<RichTextComponentBase>));
            // How many instructions from here on are such a call, 0 if none.
            int Added(int from)
            {
                int call = from;
                while (call < after.Count && Given(after[call])) call++;
                // Some of what is loaded here may be for the game's next call instead, which then comes before this one's.
                return call < after.Count && after[call] is { labels.Count: 0, blocks.Count: 0 } i && i.opcode == OpCodes.Call && i.operand is MethodInfo { IsStatic: true } m
                    && m.ReturnType == typeof(void) && !games.Contains(m) && m.GetParameters().Length == call - from ? call - from + 1 : 0;
            }

            int b = 0;
            for (int a = 0; a < after.Count;)
            {
                if (Added(a) is > 0 and var length)
                {
                    if (jumps.Any(j => j.To < b && b <= j.From)) return false; // in a loop
                    a += length;
                }
                else if (b < before.Count && SafeToCreate.Same(before[b], after[a])) { a++; b++; }
                else return false;
            }
            return b == before.Count;
        }
    }

    /// <summary>
    /// Attribute Rendering Library lets each variant of an item have attributes of its own, so it reads one attribute of the page's item in its own way in three sections.
    /// None of them has a say in which other items are looked at, except whether the item holds clothes. If anything else is changed as well, this isn't it.
    /// </summary>
    static class OwnAttributes
    {
        static readonly Dictionary<string, string> attributes = new() { ["addCreatedByInfo"] = "handbook", ["addStoredInInfo"] = "allowedDresstypes", ["addIngredientForInfo"] = "isFlux" };
        static readonly ConcurrentDictionary<(MethodInfo Transpiler, string Section), MethodInfo?> readers = new();

        /// <summary>What such a mod reads the attribute with, or null if it does anything else.</summary>
        public static MethodInfo? ReaderOf(MethodInfo transpiler, string section) => readers.GetOrAdd((transpiler, section), k =>
        {
            try { return attributes.TryGetValue(k.Section, out var attribute) ? Find(k.Transpiler, AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), k.Section), attribute) : null; }
            catch (Exception) { return null; } // can't tell
        });

        static MethodInfo? Find(MethodInfo transpiler, MethodInfo section, string attribute)
        {
            var (before, after) = Rewriters.BeforeAndAfter(transpiler, section);
            int argument = section.GetParameters().Single(p => p.Name == "stack").Position + 1, locals = section.GetMethodBody()!.LocalVariables.Count;
            // Where a lambda uses the page's stack as well, the game keeps it in a field.
            var fields = Enumerable.Range(1, before.Count - 1).Where(i => before[i].opcode == OpCodes.Stfld && before[i - 1].IsLdarg(argument)).Select(i => (FieldInfo)before[i].operand)
                .Where(f => before.Count(i => i.opcode == OpCodes.Stfld && Equals(i.operand, f)) == 1).ToHashSet();
            var kept = new HashSet<int>();
            bool IsPageStack(CodeInstruction i) => i.IsLdarg(argument) || (i.opcode == OpCodes.Ldfld && i.operand is FieldInfo f && fields.Contains(f)) || (i.IsLdloc() && kept.Contains(LocalOf(i)));
            static bool Plain(CodeInstruction i) => i.labels.Count == 0 && i.blocks.Count == 0;

            MethodInfo? reader = null;
            int b = 0, a = 0;
            while (b < before.Count && a < after.Count)
            {
                if (SafeToCreate.Same(before[b], after[a])) { b++; a++; continue; }
                if (a == 0 || b == 0 || a + 1 == after.Count || !Plain(after[a]) || !Plain(after[a + 1])) return null;
                // The page's stack, kept in a local of the mod's own on the way.
                if (IsPageStack(after[a - 1]) && after[a].IsStloc() && LocalOf(after[a]) is var local && local >= locals && after[a + 1].IsLdloc() && LocalOf(after[a + 1]) == local)
                {
                    kept.Add(local);
                    a += 2;
                    continue;
                }
                // attributes[name] or attributes.IsTrue(name) becomes Read(attributes, name, stack).
                if (reader != null || !Plain(before[b]) || before[b].operand is not MethodInfo read || read.DeclaringType != typeof(JsonObject) || read.Name is not ("get_Item" or "IsTrue") || !Equals(before[b - 1].operand, attribute)
                    || !IsPageStack(after[a]) || after[a + 1].opcode != OpCodes.Call || after[a + 1].operand is not MethodInfo { IsStatic: true } theirs || theirs.ReturnType != read.ReturnType
                    || theirs.GetParameters().Select(p => p.ParameterType).ToArray() is not [var first, var second, var third]
                    || first != typeof(JsonObject) || second != typeof(string) || !third.IsAssignableFrom(typeof(ItemStack))) return null;
                reader = theirs;
                b++;
                a += 2;
            }
            return b == before.Count && a == after.Count ? reader : null;
        }

        /// <summary>IsContainer only knows of clothes that the item itself is for, not one of its variants.</summary>
        public static bool HoldsClothes(MethodInfo reader, string section, ItemStack stack)
        {
            if (section != "addStoredInInfo" || stack.ItemAttributes is not { } own) return false;
            try { return (reader.Invoke(null, [own, attributes[section], stack]) as JsonObject)?.Exists == true; }
            catch (Exception) { return true; } // the game's loop finds out
        }
    }

    /// <summary>
    /// Overhaullib Legacy Compat has one page for all variants of a weapon, which also shows the recipes of the others. For any other item it asks the game's question.
    /// </summary>
    static class GroupedPages
    {
        static readonly ConcurrentDictionary<MethodInfo, bool> theirs = new();
        static System.Func<ItemStack, bool>? has;

        public static bool IsTheirs(MethodInfo transpiler) => theirs.GetOrAdd(transpiler, t =>
        {
            var type = t.DeclaringType;
            if (type?.Name != "HandbookGroupedWeaponPatches" || AccessTools.Method(type, "SatisfiesForGroupedHandbookPage") is not { } rule) return false;
            if (!KnownCode.IsSame(t, "8F373C248B13BC73") || !KnownCode.IsSame(rule, "94A593F0AC322980")) return false;
            var grouped = AccessTools.Method(AccessTools.GetTypesFromAssembly(type.Assembly).FirstOrDefault(x => x.Name == "TextureAttributeHandbook"), "ShouldUseGroupedHandbookPage", [typeof(ItemStack)]);
            if (grouped == null) return false;
            has = grouped.CreateDelegate<System.Func<ItemStack, bool>>();
            return true;
        });

        public static bool Has(ItemStack stack) => has!(stack);
    }

    static PageIndex? Known(ItemStack[] all, string section, ItemStack stack) => MayNarrow(section, stack) ? Known(all) : null;

    static PageIndex? Known(ItemStack[] all) =>
        MF.Config.NarrowHandbookPages && !gaveUp && indexes.TryGetValue(all, out var index) && index.Ready ? index : null;

    static ItemStack[] Harvested(ItemStack[] all, ItemStack stack) => Known(all, "addObtainedThroughInfo", stack)?.Harvested(stack) ?? all;
    static ItemStack[] CreatedBy(ItemStack[] all, ItemStack stack) => Known(all, "addCreatedByInfo", stack)?.CreatedBy(stack) ?? all;
    static ItemStack[] StorableIn(ItemStack[] all, ItemStack stack) => Known(all, "addStorableInfo", stack)?.StorableIn(stack) ?? all;
    static ItemStack[] StoredIn(ItemStack[] all, ItemStack stack) => Known(all, "addStoredInInfo", stack)?.StoredIn(stack) ?? all;
    static List<GridRecipe> RecipesFor(List<GridRecipe> recipes, ItemStack[] allStacks, ItemStack stack) => Known(allStacks, "addCreatedByInfo", stack)?.RecipesFor(stack) ?? recipes;
    static List<EntityProperties> DroppedByEntity(List<EntityProperties> entities, ItemStack[] allStacks, ItemStack stack) => Known(allStacks, "addObtainedThroughInfo", stack)?.DroppedByEntity(stack) ?? entities;
    static FastSearch UsedAs(FastSearch ingredients, ItemStack[] allStacks, ItemStack stack) => Known(allStacks, "addIngredientForInfo", stack)?.UsedAs(stack) ?? ingredients;

    static List<EntityProperties> WithDiet(List<EntityProperties> entities) => !MF.Config.NarrowHandbookPages || !MayNarrow("addEatenByInfo", null) ? entities
        : withDiet.GetValue(entities, all => all.Where(e => e.Attributes?["creatureDiet"].Exists == true).ToList());

    static void MatchPrefix(IRecipeIngredient ingredient, ref ItemStack[]? allStacks)
    {
        if (allStacks != null && Known(allStacks) is { } index && !matching.Any(nameof(MikeFixConfig.NarrowHandbookPages))) allStacks = index.Matching(ingredient);
    }

    /// <summary>Builds the index a little at a time while the game runs, so the first page is as quick as the rest.</summary>
    public static void Prepare(ICoreClientAPI capi)
    {
        if (!MF.Config.NarrowHandbookPages || !Patches.IsOn(Name) || gaveUp || ObjectCacheUtil.TryGet<ItemStack[]>(capi, "handbookallstacks") is not { } all) return;
        long listener = 0;
        listener = capi.Event.RegisterGameTickListener(_ =>
        {
            long started = Stopwatch.GetTimestamp();
            // Not while a page is halfway through building it.
            while (!gaveUp && !LazyPages.Busy && IndexFor(capi, all) is { } index)
            {
                if (Step(capi, index)) break;
                if (Stopwatch.GetElapsedTime(started).TotalMilliseconds > 4) return;
            }
            if (LazyPages.Busy) return;
            capi.Event.UnregisterGameTickListener(listener);
        }, 20);
    }
}
