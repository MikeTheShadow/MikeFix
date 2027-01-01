using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class CraftingSearchTests
{
    /// <summary>Notes that it was asked, and how often it was compared with another.</summary>
    sealed class Asked(int number, List<int> order) : GridRecipe
    {
        public static int Comparisons;
        public bool Fits;
        public int Number => number;
        public override bool Matches(IPlayer forPlayer, IWorldAccessor world, ItemSlot[] ingredients, int gridWidth)
        {
            order.Add(number);
            return Fits;
        }
        public override void GenerateOutputStack(ItemSlot[] inputSlots, ItemSlot outputSlot) { }
        public override bool Equals(object? obj)
        {
            Comparisons++;
            return ReferenceEquals(this, obj);
        }
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }

    public class Fake : DispatchProxy
    {
        public System.Func<string, object?[]?, object?> Answer = (_, _) => null;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Answer(method!.Name, args);
    }

    static T Make<T>(System.Func<string, object?[]?, object?> answer) where T : class
    {
        var made = DispatchProxy.Create<T, Fake>();
        ((Fake)(object)made).Answer = answer;
        return made;
    }

    /// <summary>For a grid made without its constructor: where the game notes the recipes that may match.</summary>
    static void Lists(InventoryCraftingGrid grid)
    {
        AccessTools.Field(typeof(InventoryCraftingGrid), "recipes").SetValue(grid, new List<GridRecipe>());
        AccessTools.Field(typeof(InventoryCraftingGrid), "recipeslookup").SetValue(grid, new HashSet<GridRecipe>());
    }

    /// <returns>The recipes in the order they were asked, the one that was found, and the number of comparisons.</returns>
    static (List<int> Order, int? Found, int Comparisons) Search(int seed, int recipes, int? fits)
    {
        var random = new Random(seed);
        var order = new List<int>();
        var all = Enumerable.Range(0, recipes).Select(i => new Asked(i, order) { Shapeless = i % 5 == 0, Enabled = i % 17 != 0, Fits = i == fits }).ToList();
        var known = new System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>>();
        for (int i = 0; i < 12; i++)
        {
            int item = i % 3;
            var ingredient = Make<IRecipeIngredientBase>((name, args) => name switch
            {
                "SatisfiesAsIngredient" => ((ItemStack)args![0]!).Id == item + 1,
                "GetHashCode" => i,
                _ => null,
            });
            known.Add(ingredient, [.. all.Where(_ => random.Next(3) == 0)]);
        }
        var world = Make<IWorldAccessor>((name, _) => name == "get_FastSearchRecipesByIngredient" ? known : null);
        var api = Make<ICoreAPI>((name, _) => name == "get_World" ? world : null);
        var grid = (InventoryCraftingGrid)RuntimeHelpers.GetUninitializedObject(typeof(InventoryCraftingGrid));
        ItemSlot Slot(int id) => new DummySlot(id == 0 ? null : new ItemStack(new Item(id), 1));
        AccessTools.Field(typeof(InventoryCraftingGrid), "slots").SetValue(grid, new[] { 1, 0, 2, 1, 3, 0, 0, 0, 2 }.Select(Slot).ToArray());
        AccessTools.Field(typeof(InventoryCraftingGrid), "outputSlot").SetValue(grid, RuntimeHelpers.GetUninitializedObject(AccessTools.Field(typeof(InventoryCraftingGrid), "outputSlot").FieldType));
        AccessTools.Field(typeof(InventoryBase), "dirtySlots").SetValue(grid, new HashSet<int>());
        AccessTools.Field(typeof(InventoryBase), "Api").SetValue(grid, api);
        Lists(grid);
        Asked.Comparisons = 0;
        AccessTools.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe").Invoke(grid, null);
        return (order, (grid.MatchingRecipe as Asked)?.Number, Asked.Comparisons);
    }

    [Fact]
    public void Recipes_of_mods_are_asked_in_the_same_order()
    {
        var before = MF.Config;
        var harmony = new Harmony("mikefix-tests-crafting");
        try
        {
            var cases = Enumerable.Range(0, 20).Select(i => (Seed: i, Recipes: i * 40, Fits: i % 4 == 0 ? (int?)null : i * 7)).ToList();
            List<(List<int> Order, int? Found, int Comparisons)> Run() => [.. cases.Select(c => Search(c.Seed, c.Recipes, c.Fits))];
            MF.Config = new MikeFixConfig();
            var game = Run();
            CraftingSearchPatch.Apply(harmony);
            var ours = Run();
            for (int i = 0; i < cases.Count; i++)
            {
                Assert.Equal(game[i].Order, ours[i].Order);
                Assert.Equal(game[i].Found, ours[i].Found);
            }
            Assert.Contains(ours, o => o.Found != null);
            MF.Config = new MikeFixConfig { SpeedUpCrafting = false };
            Assert.Equal(game[^2].Comparisons, Run()[^2].Comparisons);
        }
        finally
        {
            MF.Config = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    /// <summary>A mod's recipe that counts as equal to others, but forgot the hash that belongs to that.</summary>
    sealed class Alike(int kind) : GridRecipe
    {
        public int Kind => kind;
#pragma warning disable CS0659
        public override bool Equals(object? obj) => obj is Alike other && other.Kind == kind;
#pragma warning restore CS0659
    }

    [Fact]
    public void The_set_notices_replaced_recipes_and_mods_own_equality()
    {
        List<GridRecipe> game = [], ours = [];
        void Add(GridRecipe recipe)
        {
            Vintagestory.API.Util.ListExtensions.AddIfNotPresent(game, recipe);
            KnownItems<GridRecipe>.AddIfNotPresent(ours, recipe);
            Assert.True(game.Count == ours.Count && game.Zip(ours).All(p => ReferenceEquals(p.First, p.Second)), $"{game.Count} and {ours.Count}");
        }
        var recipes = Enumerable.Range(0, 40).Select(_ => new GridRecipe()).ToArray();
        foreach (var recipe in recipes[..30]) Add(recipe);
        game[3] = ours[3] = recipes[35]; // the same number as before
        Add(recipes[3]);
        Add(recipes[35]);
        for (int i = 0; i < 40; i++) Add(new Alike(i % 7));
        Add(recipes[36]);
    }

    /// <summary>Real recipes of the game's own class, in every shape, with items that are often the same.</summary>
    sealed class Kitchen
    {
        public int AskedRecipes, LookedThrough;
        public readonly List<GridRecipe> Asked = [];
        readonly Random random;
        readonly Item[] items;
        readonly List<GridRecipe> recipes = [];
        readonly ICoreAPI api;
        readonly System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> known = new();

        /// <param name="withOdd">Whether some recipes aren't listed the way the game does it. Those always have to be asked.</param>
        public Kitchen(int seed, bool withOdd = true)
        {
            random = new Random(seed);
            var events = Make<IEventAPI>((name, args) => { if (args!.Length == 4)
                {
                    AskedRecipes++;
                    Asked.Add((GridRecipe)args[1]!);
                    if (WhenAsked != null && !asking) { asking = true; WhenAsked(); asking = false; }
                }
                return name == "TriggerMatchesRecipe" ? true : null; });
            var player = (Vintagestory.Server.ServerPlayer)RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.Server.ServerPlayer));
            var log = Make<ILogger>((name, args) => { if (name == "Notification" && ((string)args![0]!).Contains("looked through")) LookedThrough++; return null; });
            var world = Make<IWorldAccessor>((name, _) => name switch { "get_FastSearchRecipesByIngredient" => known, "PlayerByUid" => player, "get_Logger" => log, _ => null });
            api = Make<ICoreAPI>((name, _) => name switch { "get_World" => world, "get_Event" => events, _ => null });
            var entity = (EntityPlayer)RuntimeHelpers.GetUninitializedObject(typeof(EntityPlayer));
            entity.Api = api;
            var data = (Vintagestory.Server.ServerWorldPlayerData)RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.Server.ServerWorldPlayerData));
            data.EntityPlayer = entity;
            AccessTools.Field(typeof(Vintagestory.Server.ServerPlayer), "worlddata").SetValue(player, data);
            items = [.. Enumerable.Range(1, Items).Select(i =>
            {
                var item = new Item(i) { Code = new AssetLocation("game", "thing-" + (i % 2 == 0 ? "even" : "odd") + "-" + i), CollectibleBehaviors = [] };
                AccessTools.Field(typeof(CollectibleObject), "api").SetValue(item, api);
                return item;
            })];
            // One ingredient for each item, one for each item with an attribute, three with a wildcard, and one with a wildcard that wants an attribute as well.
            var ingredients = items.Select(Exact).Concat(items.Take(4).Select(Dyed))
                .Concat(new[] { "thing-even-*", "thing-odd-*", "thing-*" }.Select(code => new CraftingRecipeIngredient { Type = EnumItemClass.Item, Code = new AssetLocation("game", code), MatchingType = EnumRecipeMatchType.Wildcard }))
                .Append(new CraftingRecipeIngredient { Type = EnumItemClass.Item, Code = new AssetLocation("game", "thing-odd-*"), MatchingType = EnumRecipeMatchType.Wildcard, Attributes = Vintagestory.API.Datastructures.JsonObject.FromJson("{\"color\":\"red\"}") }).ToArray();
            var lists = ingredients.Select(_ => new List<IRecipeBase>()).ToArray();
            for (int i = 0; i < ingredients.Length; i++)
                known.Add(new FastSearchCraftingRecipeIngredient(ingredients[i], world) { MatchingType = ingredients[i].MatchingType, ResolvedItemStack = ingredients[i].ResolvedItemStack?.Clone() }, lists[i]);
            for (int i = 0; i < 6000; i++)
            {
                int width = random.Next(1, 5), height = random.Next(1, 4); // some are too wide for the grid
                var recipe = new GridRecipe { Width = width, Height = height, Shapeless = i % 10 == 0, Enabled = i % 13 != 0 };
                var used = new HashSet<int>();
                recipe.ResolvedIngredients = [.. Enumerable.Range(0, width * height).Select(_ =>
                {
                    // Low numbers often, as with the game's sticks and planks.
                    int which = Math.Min(random.Next(ingredients.Length), random.Next(ingredients.Length));
                    if (random.Next(5) == 0) return null;
                    used.Add(which);
                    var made = ingredients[which].Clone();
                    made.Quantity = random.Next(4) == 0 ? 2 : 1;
                    // Some were not listed the way the game does it, as if a mod had made them.
                    AccessTools.Field(typeof(CraftingRecipeIngredient), "deduplicationIndex").SetValue(made, withOdd && i % 97 == 0 ? -1 : which);
                    AccessTools.Field(typeof(CraftingRecipeIngredient), "world").SetValue(made, world);
                    return made;
                })];
                recipe.Output = Exact(items[0]);
                int left = 0;
                foreach (int which in used) if (!withOdd || i % 89 != 0 || left++ == 0) lists[which].Add(recipe);
                recipes.Add(recipe);
                if (i % 40 == 0) // the same again: the one listed first has to win
                {
                    var twin = recipe.Clone();
                    foreach (int which in used) lists[which].Insert(random.Next(lists[which].Count + 1), twin);
                }
            }
        }

        const int Items = 12;
        static CraftingRecipeIngredient Exact(Item item) => new() { Type = EnumItemClass.Item, Code = item.Code, MatchingType = EnumRecipeMatchType.Exact, ResolvedItemStack = new ItemStack(item, 1) };
        static CraftingRecipeIngredient Dyed(Item item)
        {
            var made = Exact(item);
            made.AllowedVariants = ["dyed"]; // only to give it an entry of its own
            made.ResolvedItemStack!.Attributes.SetString("color", "red");
            return made;
        }

        public System.Func<object?>? WhenAsked;
        bool asking;

        public GridRecipe ReplaceFirst()
        {
            var made = AddRecipe();
            known.GetAt(7).Value.RemoveAt(1);
            return made;
        }

        public GridRecipe ReplaceList()
        {
            var made = ReplaceFirst();
            var old = known.GetAt(7).Value;
            var list = new List<IRecipeBase>(old);
            var other = AddRecipe();
            old.RemoveAt(0);
            list[0] = other;
            known.SetAt(7, list);
            Assert.NotSame(made, other);
            return other;
        }

        /// <summary>Without a pattern, as only those are remembered separately.</summary>
        public GridRecipe AddRecipe() => AddRecipe(7, 7);

        /// <summary>A recipe for one item. Listed under another one than it uses, it is one that always has to be asked if that other one is there.</summary>
        public GridRecipe AddRecipe(int item, int listedUnder, bool shapeless = true)
        {
            var made = new GridRecipe { Width = 1, Height = 1, Shapeless = shapeless, Output = Exact(items[0]), ResolvedIngredients = [Exact(items[item])] };
            AccessTools.Field(typeof(CraftingRecipeIngredient), "deduplicationIndex").SetValue(made.ResolvedIngredients[0], item);
            known.GetAt(listedUnder).Value.Insert(0, made);
            return made;
        }

        public ItemSlot[] GridWith(int item, int at = 4)
        {
            var slots = Enumerable.Range(0, 9).Select(_ => (ItemSlot)new DummySlot()).ToArray();
            slots[at].Itemstack = new ItemStack(items[item], 1);
            return slots;
        }

        /// <summary>Two items that count as different for the game's search, although they are the same one: only one has an attribute.</summary>
        public ItemSlot[] GridWithDyed(int item)
        {
            var slots = GridWith(item, 0);
            slots[5].Itemstack = new ItemStack(items[item], 1);
            slots[5].Itemstack!.Attributes.SetString("color", "red");
            return slots;
        }

        public ItemSlot[] FullGrid() => [.. Enumerable.Range(0, 9).Select(_ => (ItemSlot)new DummySlot(new ItemStack(items[7], 1)))];

        public ItemSlot[] NewGrid(bool fromRecipe)
        {
            var slots = Enumerable.Range(0, 9).Select(_ => (ItemSlot)new DummySlot()).ToArray();
            var recipe = recipes[random.Next(recipes.Count)];
            if (fromRecipe && recipe.Width <= 3 && recipe.ResolvedIngredients!.All(r => r?.AllowedVariants == null))
            {
                int right = random.Next(4 - recipe.Width), down = random.Next(4 - recipe.Height);
                for (int i = 0; i < recipe.ResolvedIngredients!.Length; i++)
                {
                    if (recipe.ResolvedIngredients[i] is not { } wanted) continue;
                    var stack = wanted.ResolvedItemStack?.Clone();
                    for (int j = 0; stack == null; j = random.Next(Items)) if (wanted.SatisfiesAsIngredient(Some(items[j], 9))) stack = Some(items[j], 1);
                    ItemStack Some(Item item, int size)
                    {
                        var made = new ItemStack(item, size);
                        if (wanted.Attributes != null) made.Attributes.SetString("color", "red");
                        return made;
                    }
                    stack.StackSize = wanted.Quantity + random.Next(2);
                    slots[(down + i / recipe.Width) * 3 + right + i % recipe.Width].Itemstack = stack;
                }
            }
            else foreach (var slot in slots) if (random.Next(2) == 0) slot.Itemstack = new ItemStack(items[random.Next(Items)], random.Next(60) == 0 ? 0 : random.Next(1, 3));
            foreach (var slot in slots) if (random.Next(8) == 0) slot.Itemstack?.Attributes.SetString("color", random.Next(3) == 0 ? "blue" : "red");
            return slots;
        }

        public IWorldAccessor World => api.World;

        public GridRecipe? Search(ItemSlot[] slots)
        {
            var grid = (InventoryCraftingGrid)RuntimeHelpers.GetUninitializedObject(typeof(InventoryCraftingGrid));
            AccessTools.Field(typeof(InventoryCraftingGrid), "GridSize").SetValue(grid, 3);
            AccessTools.Field(typeof(InventoryCraftingGrid), "slots").SetValue(grid, slots);
            AccessTools.Field(typeof(InventoryCraftingGrid), "outputSlot").SetValue(grid, new ItemSlotCraftingOutput(grid));
            AccessTools.Field(typeof(InventoryBase), "dirtySlots").SetValue(grid, new HashSet<int>());
            AccessTools.Field(typeof(InventoryBase), "Api").SetValue(grid, api);
            Lists(grid);
            AccessTools.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe").Invoke(grid, null);
            return grid.MatchingRecipe;
        }

        /// <summary>With several changes at once: what is found while they are made, and after the last.</summary>
        public (GridRecipe? During, GridRecipe? After, bool LeftOvers) SearchAfterSeveral(ItemSlot[] slots)
        {
            var grid = (InventoryCraftingGrid)RuntimeHelpers.GetUninitializedObject(typeof(InventoryCraftingGrid));
            AccessTools.Field(typeof(InventoryCraftingGrid), "GridSize").SetValue(grid, 3);
            AccessTools.Field(typeof(InventoryCraftingGrid), "slots").SetValue(grid, slots);
            var output = new ItemSlotCraftingOutput(grid) { hasLeftOvers = true };
            AccessTools.Field(typeof(InventoryCraftingGrid), "outputSlot").SetValue(grid, output);
            AccessTools.Field(typeof(InventoryBase), "dirtySlots").SetValue(grid, new HashSet<int>());
            AccessTools.Field(typeof(InventoryBase), "Api").SetValue(grid, api);
            Lists(grid);
            grid.BeginMultiUpdate();
            AccessTools.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe").Invoke(grid, null);
            var during = grid.MatchingRecipe;
            grid.EndMultiUpdate();
            Assert.Equal(false, AccessTools.Field(typeof(InventoryCraftingGrid), "recipeCheckPending").GetValue(grid));
            return (during, grid.MatchingRecipe, output.hasLeftOvers);
        }
    }

    [Fact]
    public void Several_changes_at_once_are_searched_for_once_at_the_end() => InKitchen(5, kitchen =>
    {
        int found = 0;
        for (int i = 0; i < 60; i++)
        {
            var slots = kitchen.NewGrid(true);
            MF.Config.SpeedUpCrafting = false;
            var game = kitchen.SearchAfterSeveral(slots);
            MF.Config.SpeedUpCrafting = true;
            Assert.Equal(game, kitchen.SearchAfterSeveral(slots));
            Assert.Null(game.During);
            if (game.After != null) found++;
        }
        Assert.True(found > 10, $"{found}");
    });

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 5)]
    [InlineData(true, 6)]
    [InlineData(true, 7)]
    public void Searching_by_the_rarest_item_finds_the_same_recipe(bool index, int seed)
    {
        var before = MF.Config;
        var harmony = new Harmony("mikefix-tests-crafting-rarest");
        try
        {
            CraftingSearchPatch.Apply(harmony);
            var kitchen = new Kitchen(seed);
            var grids = Enumerable.Range(0, 1500).Select(i => kitchen.NewGrid(i % 3 != 0)).ToList();
            List<GridRecipe?> Run(bool byRarest)
            {
                MF.Config = new MikeFixConfig { SearchByRarestItem = byRarest, IndexCraftingRecipes = index };
                kitchen.AskedRecipes = 0;
                return [.. grids.Select(kitchen.Search)];
            }
            var game = Run(false);
            int asked = kitchen.AskedRecipes;
            var ours = Run(true);
            for (int i = 0; i < grids.Count; i++) Assert.True(ReferenceEquals(game[i], ours[i]), $"grid {i}");
            Assert.InRange(game.Count(r => r != null), 500, 1450);
            Assert.True(game.Distinct().Count() > 200);
            Assert.Contains(game, r => r?.Shapeless == true);
            Assert.True(kitchen.AskedRecipes * 4 < asked, $"asked {kitchen.AskedRecipes} instead of {asked}");

            // A recipe added while playing counts at once.
            var added = kitchen.AddRecipe();
            Assert.Same(added, kitchen.Search(kitchen.FullGrid()));

            // So does one that takes the place of another, and a list or an ingredient that is replaced as a whole.
            var instead = kitchen.ReplaceFirst();
            Assert.Same(instead, kitchen.Search(kitchen.FullGrid()));
            var other = kitchen.ReplaceList();
            Assert.Same(other, kitchen.Search(kitchen.FullGrid()));

            // A mod that searches again while it is asked whether a recipe matches.
            var alone = grids.Take(40).Select(kitchen.Search).ToList();
            kitchen.WhenAsked = () => kitchen.Search(kitchen.FullGrid());
            var nested = grids.Take(40).Select(kitchen.Search).ToList();
            for (int i = 0; i < alone.Count; i++) Assert.True(ReferenceEquals(alone[i], nested[i]), $"grid {i} with another search inside");
        }
        finally
        {
            MF.Config = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    static void InKitchen(int seed, Action<Kitchen> work, bool withOdd = true)
    {
        var before = MF.Config;
        var harmony = new Harmony("mikefix-tests-crafting-index");
        try
        {
            CraftingSearchPatch.Apply(harmony);
            MF.Config = new MikeFixConfig();
            work(new Kitchen(seed, withOdd));
        }
        finally
        {
            MF.Config = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    static GridRecipe? AsTheGame(Kitchen kitchen, ItemSlot[] grid)
    {
        var ours = MF.Config;
        MF.Config = new MikeFixConfig { SpeedUpCrafting = false };
        try { return kitchen.Search(grid); }
        finally { MF.Config = ours; }
    }

    [Fact]
    public void The_index_asks_far_fewer_recipes() => InKitchen(5, kitchen =>
    {
        var grids = Enumerable.Range(0, 600).Select(i => kitchen.NewGrid(i % 3 != 0)).ToList();
        int Asked(bool index)
        {
            MF.Config = new MikeFixConfig { IndexCraftingRecipes = index };
            kitchen.AskedRecipes = 0;
            foreach (var grid in grids) kitchen.Search(grid);
            return kitchen.AskedRecipes;
        }
        int without = Asked(false), with = Asked(true);
        Assert.True(with * 2 < without, $"asked {with} instead of {without}");
    }, withOdd: false);

    /// <summary>Changes in lists that the grid's items are in count at once, others wait until one of their items is there.</summary>
    [Fact]
    public void Only_changes_that_matter_to_the_grid_make_the_index_anew() => InKitchen(5, kitchen =>
    {
        kitchen.Search(kitchen.GridWith(7));
        Assert.Equal(1, kitchen.LookedThrough);

        var other = kitchen.AddRecipe(2, 2);
        Assert.Same(AsTheGame(kitchen, kitchen.GridWith(7)), kitchen.Search(kitchen.GridWith(7)));
        Assert.Equal(1, kitchen.LookedThrough);
        // The game takes one with a pattern first, if there is any.
        Assert.Same(AsTheGame(kitchen, kitchen.GridWith(2)), kitchen.Search(kitchen.GridWith(2)));
        Assert.Equal(2, kitchen.LookedThrough);

        var first = kitchen.AddRecipe(2, 2, shapeless: false);
        Assert.Same(first, kitchen.Search(kitchen.GridWith(2)));
        Assert.NotSame(other, first);
        Assert.Equal(3, kitchen.LookedThrough);
    });

    [Fact]
    public void Switching_a_recipe_off_while_playing_counts_at_once() => InKitchen(5, kitchen =>
    {
        var first = kitchen.AddRecipe(7, 7, shapeless: false);
        Assert.Same(first, kitchen.Search(kitchen.GridWith(7)));
        first.Enabled = false;
        var next = kitchen.Search(kitchen.GridWith(7));
        Assert.NotSame(first, next);
        Assert.Same(AsTheGame(kitchen, kitchen.GridWith(7)), next);
        first.Enabled = true;
        Assert.Same(first, kitchen.Search(kitchen.GridWith(7)));
        Assert.Equal(1, kitchen.LookedThrough);
    });

    /// <summary>Prepared while the world loads, so that the first search has nothing left to look through.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void The_index_is_ready_before_the_first_search(bool on, int before) => InKitchen(5, kitchen =>
    {
        MF.Config = new MikeFixConfig { PrepareCraftingIndex = on };
        CraftingSearchPatch.Prepare(kitchen.World, a => a(), a => a());
        Assert.Equal(before, kitchen.LookedThrough);
        var grid = kitchen.GridWith(7);
        Assert.Same(AsTheGame(kitchen, grid), kitchen.Search(grid));
        Assert.Equal(1, kitchen.LookedThrough);
        CraftingSearchPatch.Prepare(kitchen.World, a => a(), a => a()); // nothing has changed since
        Assert.Equal(1, kitchen.LookedThrough);
    });

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Nothing_is_prepared_for_a_search_that_is_off(bool search, bool index) => InKitchen(5, kitchen =>
    {
        MF.Config = new MikeFixConfig { SearchByRarestItem = search, IndexCraftingRecipes = index };
        CraftingSearchPatch.Prepare(kitchen.World, a => a(), a => a());
        Assert.Equal(0, kitchen.LookedThrough);
    });

    /// <summary>One that is listed oddly stands in several lists, and several items may lead to it.</summary>
    [Fact]
    public void No_recipe_is_asked_twice_for_nothing() => InKitchen(5, kitchen =>
    {
        foreach (var grid in Enumerable.Range(0, 300).Select(i => kitchen.NewGrid(i % 3 != 0)).ToList())
        {
            kitchen.Asked.Clear();
            kitchen.Search(grid);
            var again = kitchen.Asked.GroupBy(r => r, ReferenceEqualityComparer.Instance).Where(g => g.Count() > 1).ToList();
            Assert.True(again.Count == 0, $"{again.Count} of {kitchen.Asked.Count} asked again, one {again.FirstOrDefault()?.Count()} times");
        }
    });

    /// <summary>An item that stands in for others, or counts as equal to them: what mods may do.</summary>
    sealed class Cousin(int id, bool satisfies, bool equals) : Item(id)
    {
        public override bool Satisfies(ItemStack thisStack, ItemStack otherStack) => satisfies ? otherStack.Collectible is Item { Id: <= 3 } : base.Satisfies(thisStack, otherStack);
        public override bool Equals(ItemStack thisStack, ItemStack otherStack, params string[] ignoreAttributeSubTrees) => equals ? otherStack.Collectible is Item { Id: <= 3 } : base.Equals(thisStack, otherStack, ignoreAttributeSubTrees);
    }

    /// <summary>A small book of recipes in which everything is said: which recipes there are, and under which ingredients each is listed.</summary>
    sealed class Book
    {
        public readonly System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> Known = new();
        public readonly List<GridRecipe> Asked = [];
        public readonly IWorldAccessor World;
        public int LookedThrough;
        public System.Func<GridRecipe, bool>? Allowed;
        readonly ICoreAPI api;
        readonly Item[] items;
        readonly List<CraftingRecipeIngredient> ingredients = [];

        /// <summary>Ingredients 0 to 5 are items, 6 is every other item, 7 every item, 8 item 1 in red.</summary>
        public Book(bool satisfies = false, bool equals = false)
        {
            var events = Make<IEventAPI>((name, args) =>
            {
                if (name != "TriggerMatchesRecipe") return null;
                if (args!.Length == 4) { Asked.Add((GridRecipe)args[1]!); return Allowed?.Invoke((GridRecipe)args[1]!) ?? true; }
                return true;
            });
            var player = (Vintagestory.Server.ServerPlayer)RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.Server.ServerPlayer));
            var log = Make<ILogger>((name, args) => { if (name == "Notification" && ((string)args![0]!).Contains("looked through")) LookedThrough++; return null; });
            World = Make<IWorldAccessor>((name, _) => name switch { "get_FastSearchRecipesByIngredient" => Known, "PlayerByUid" => player, "get_Logger" => log, _ => null });
            api = Make<ICoreAPI>((name, _) => name switch { "get_World" => World, "get_Event" => events, _ => null });
            var entity = (EntityPlayer)RuntimeHelpers.GetUninitializedObject(typeof(EntityPlayer));
            entity.Api = api;
            var data = (Vintagestory.Server.ServerWorldPlayerData)RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.Server.ServerWorldPlayerData));
            data.EntityPlayer = entity;
            AccessTools.Field(typeof(Vintagestory.Server.ServerPlayer), "worlddata").SetValue(player, data);
            items = [.. Enumerable.Range(1, 6).Select(i =>
            {
                var item = i == 1 && (satisfies || equals) ? new Cousin(i, satisfies, equals) : new Item(i);
                item.Code = new AssetLocation("game", "thing-" + (i % 2 == 0 ? "even" : "odd") + "-" + i);
                item.CollectibleBehaviors = [];
                AccessTools.Field(typeof(CollectibleObject), "api").SetValue(item, api);
                return item;
            })];
            foreach (var item in items) AddIngredient(Exact(item));
            foreach (string code in new[] { "thing-even-*", "thing-*" }) AddIngredient(new() { Type = EnumItemClass.Item, Code = new AssetLocation("game", code), MatchingType = EnumRecipeMatchType.Wildcard });
            var red = Exact(items[1]);
            red.AllowedVariants = ["red"]; // only to give it an entry of its own
            red.ResolvedItemStack!.Attributes.SetString("color", "red");
            AddIngredient(red);
        }

        static CraftingRecipeIngredient Exact(Item item) => new() { Type = EnumItemClass.Item, Code = item.Code, MatchingType = EnumRecipeMatchType.Exact, ResolvedItemStack = new ItemStack(item, 1) };

        public void AddIngredient(CraftingRecipeIngredient ingredient)
        {
            ingredients.Add(ingredient);
            Known.Add(new FastSearchCraftingRecipeIngredient(ingredient, null!) { MatchingType = ingredient.MatchingType, ResolvedItemStack = ingredient.ResolvedItemStack?.Clone() }, []);
        }

        /// <param name="wanted">Row by row, -1 for nothing.</param>
        /// <param name="listed">Null for all it wants, as the game does it.</param>
        public GridRecipe Add(int width, int[] wanted, bool shapeless = false, int[]? listed = null, System.Func<int, int>? at = null, int quantity = 1)
        {
            var recipe = new GridRecipe { Width = width, Height = wanted.Length / width, Shapeless = shapeless, Output = Exact(items[0]) };
            recipe.ResolvedIngredients = [.. wanted.Select(which =>
            {
                if (which < 0) return null;
                var made = ingredients[which].Clone();
                made.Quantity = quantity;
                AccessTools.Field(typeof(CraftingRecipeIngredient), "deduplicationIndex").SetValue(made, which);
                AccessTools.Field(typeof(CraftingRecipeIngredient), "world").SetValue(made, World);
                return made;
            })];
            foreach (int place in listed ?? [.. wanted.Where(w => w >= 0).Distinct()])
            {
                var list = Known.GetAt(place).Value;
                list.Insert(at?.Invoke(list.Count) ?? list.Count, recipe);
            }
            return recipe;
        }

        /// <param name="filled">-1 for nothing, 8 for item 1 in red.</param>
        public ItemSlot[] Grid(IEnumerable<int> filled, int each = 1) => [.. filled.Select(which =>
        {
            if (which < 0) return (ItemSlot)new DummySlot();
            var stack = new ItemStack(items[which == 8 ? 1 : which], each);
            if (which == 8) stack.Attributes.SetString("color", "red");
            return new DummySlot(stack);
        })];

        public GridRecipe? Search(ItemSlot[] slots, int size = 3)
        {
            var grid = (InventoryCraftingGrid)RuntimeHelpers.GetUninitializedObject(typeof(InventoryCraftingGrid));
            AccessTools.Field(typeof(InventoryCraftingGrid), "GridSize").SetValue(grid, size);
            AccessTools.Field(typeof(InventoryCraftingGrid), "slots").SetValue(grid, slots);
            AccessTools.Field(typeof(InventoryCraftingGrid), "outputSlot").SetValue(grid, new ItemSlotCraftingOutput(grid));
            AccessTools.Field(typeof(InventoryBase), "dirtySlots").SetValue(grid, new HashSet<int>());
            AccessTools.Field(typeof(InventoryBase), "Api").SetValue(grid, api);
            Lists(grid);
            AccessTools.Method(typeof(InventoryCraftingGrid), "FindMatchingRecipe").Invoke(grid, null);
            return grid.MatchingRecipe;
        }

        public GridRecipe? AsTheGame(ItemSlot[] slots, int size = 3)
        {
            var ours = MF.Config;
            MF.Config = new MikeFixConfig { SpeedUpCrafting = false };
            try { return Search(slots, size); }
            finally { MF.Config = ours; }
        }
    }

    static void WithIndex(Action work) => InKitchen(1, _ => work(), withOdd: false);

    /// <summary>Whatever mods do to the lists, and whatever their items count as: what the game finds is what counts.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Any_book_of_recipes_gives_the_games_recipe(bool satisfies, bool equals) => WithIndex(() =>
    {
        int found = 0;
        for (int seed = 0; seed < 150; seed++)
        {
            var random = new Random(seed);
            var book = new Book(satisfies, equals);
            for (int i = 0; i < 40; i++)
            {
                int width = random.Next(1, 4), height = random.Next(1, 3);
                var wanted = Enumerable.Range(0, width * height).Select(_ => random.Next(3) == 0 ? -1 : random.Next(9)).ToArray();
                var own = wanted.Where(w => w >= 0).Distinct().ToList();
                if (own.Count == 0) continue;
                int kind = random.Next(8);
                if (kind == 0) own.RemoveAt(0); // missing from a list
                if (kind <= 1) own.Add(random.Next(9)); // in one more, or twice in the same
                book.Add(width, wanted, random.Next(3) == 0, [.. own], count => random.Next(count + 1), random.Next(4) == 0 ? 2 : 1);
            }
            for (int i = 0; i < 40; i++)
            {
                var grid = book.Grid(Enumerable.Range(0, 9).Select(_ => random.Next(3) != 0 ? -1 : random.Next(4) == 0 ? 8 : random.Next(6)).ToArray(), random.Next(1, 3));
                var game = book.AsTheGame(grid);
                book.Asked.Clear();
                Assert.True(ReferenceEquals(game, book.Search(grid)), $"seed {seed}, grid {i}: {string.Join(' ', grid.Select(g => g.Itemstack?.Collectible.Code.Path ?? "-"))}");
                Assert.Equal(book.Asked.Count, book.Asked.Distinct().Count());
                if (game != null) found++;
            }
        }
        Assert.True(found > 1000, $"{found}");
    });

    [Fact]
    public void A_recipe_in_the_list_of_an_ingredient_it_does_not_want_counts_there() => WithIndex(() =>
    {
        // Item 3 fits both 6 and 7, and the game looks at the list of 6 first. There the one that wants 7 stands before the one that wants 6.
        var book = new Book();
        book.Add(1, [6]);
        var first = book.Add(1, [7], listed: [6, 7], at: _ => 0);
        var grid = book.Grid([3, -1, -1, -1]);
        Assert.Same(first, book.AsTheGame(grid, 2));
        book.Asked.Clear();
        Assert.Same(first, book.Search(grid, 2));
        Assert.Equal(2, book.Asked.Count); // each once
    });

    [Fact]
    public void A_recipe_that_is_not_listed_under_what_it_wants_is_found_when_the_game_finds_it() => WithIndex(() =>
    {
        foreach (var (listed, found) in new[] { (6, true), (4, false) })
        {
            var book = new Book();
            var recipe = book.Add(1, [3], listed: [listed]);
            var grid = book.Grid([3, -1, -1, -1]);
            Assert.Same(found ? recipe : null, book.AsTheGame(grid, 2));
            Assert.Same(found ? recipe : null, book.Search(grid, 2));
        }
    });

    /// <summary>Without a pattern the game puts equal ingredients together, so one item may do for two that count as equal.</summary>
    [Fact]
    public void An_item_that_counts_as_equal_to_another_does_for_both() => WithIndex(() =>
    {
        var book = new Book(equals: true);
        var recipe = book.Add(2, [0, 1], shapeless: true);
        var grid = book.Grid([0, -1, -1, -1], each: 2);
        Assert.Same(recipe, book.AsTheGame(grid, 2));
        Assert.Same(recipe, book.Search(grid, 2));
    });

    [Theory]
    [InlineData(8, 64)]
    [InlineData(8, 63)]
    [InlineData(4, 16)]
    [InlineData(9, 81)]
    public void Larger_grids_than_the_games_work_as_well(int size, int filled) => WithIndex(() =>
    {
        var book = new Book();
        var full = Enumerable.Range(0, size * size).Select(i => i < filled ? i % 3 : -1).ToArray();
        var recipe = book.Add(size, full);
        var grid = book.Grid(full);
        Assert.Same(recipe, book.AsTheGame(grid, size));
        Assert.Same(recipe, book.Search(grid, size));
    });

    [Fact]
    public void A_new_ingredient_counts_at_once() => WithIndex(() =>
    {
        var book = new Book();
        book.Add(1, [3]);
        Assert.Null(book.Search(book.Grid([5, -1, -1, -1]), 2));
        book.AddIngredient(new() { Type = EnumItemClass.Item, Code = new AssetLocation("game", "thing-*-6"), MatchingType = EnumRecipeMatchType.Wildcard });
        var made = book.Add(1, [9]);
        Assert.Same(made, book.Search(book.Grid([5, -1, -1, -1]), 2));
        Assert.Equal(2, book.LookedThrough);
    });

    [Fact]
    public void Odd_recipes_are_ruled_out_by_pattern_and_by_ingredient() => WithIndex(() =>
    {
        var book = new Book();
        var pair = book.Add(2, [3, 3], listed: [3, 5]);
        foreach (var grid in new[] { book.Grid([3, -1, 3, -1]), book.Grid([3, 5, -1, -1]), book.Grid([5, 5, -1, -1]) }) Assert.Null(book.Search(grid, 2));
        Assert.Empty(book.Asked);
        Assert.Same(pair, book.Search(book.Grid([3, 3, -1, -1]), 2));
    });

    /// <summary>The table is made while the game goes on. Whatever a mod changes in the meantime must not be lost.</summary>
    [Fact]
    public void What_changes_while_the_index_is_prepared_is_noticed() => WithIndex(() =>
    {
        foreach (bool searchFirst in new[] { false, true })
        {
            var book = new Book();
            book.Add(1, [3]);
            Action? aside = null;
            CraftingSearchPatch.Prepare(book.World, a => a(), a => aside = a);
            // Never seen by the thread: it reads the lists when the game has gone on already.
            var better = book.Add(1, [3], at: _ => 0);
            var grid = book.Grid([3, -1, -1, -1]);
            if (searchFirst) Assert.Same(better, book.Search(grid, 2));
            aside!();
            Assert.Equal(searchFirst ? 1 : 0, book.LookedThrough); // what it made is thrown away
            Assert.Same(better, book.Search(grid, 2));
            Assert.Equal(1, book.LookedThrough);
        }
    });

    [Fact]
    public void An_index_that_a_search_made_in_the_meantime_is_kept() => WithIndex(() =>
    {
        var book = new Book();
        var recipe = book.Add(1, [3]);
        Action? aside = null;
        CraftingSearchPatch.Prepare(book.World, a => a(), a => aside = a);
        Assert.Same(recipe, book.Search(book.Grid([3, -1, -1, -1]), 2));
        Assert.Equal(1, book.LookedThrough);
        aside!();
        Assert.Equal(1, book.LookedThrough); // nothing changed, so both are good, and the first one stays
    });

    /// <summary>The game puts a recipe into the lists before all of its ingredients are there. So the lists are only noted in between two tasks of the game's thread.</summary>
    [Fact]
    public void The_lists_are_noted_and_the_index_handed_over_on_the_games_thread() => WithIndex(() =>
    {
        var book = new Book();
        var recipe = book.Add(1, [3]);
        var tasks = new List<string>();
        CraftingSearchPatch.Prepare(book.World, a => { tasks.Add("game"); a(); }, a => { tasks.Add("aside"); a(); });
        Assert.Equal(["game", "aside", "game"], tasks);
        Assert.Equal(1, book.LookedThrough);
        Assert.Same(recipe, book.Search(book.Grid([3, -1, -1, -1]), 2));
        Assert.Equal(1, book.LookedThrough);
    });

    /// <summary>It runs on threads where anything that isn't caught may end the game.</summary>
    [Fact]
    public void Preparing_never_throws() => WithIndex(() =>
    {
        var broken = Make<IWorldAccessor>((name, _) => throw new InvalidOperationException(name));
        CraftingSearchPatch.Prepare(broken, a => a(), a => a());
        CraftingSearchPatch.Prepare(new Book().World, a => a(), _ => throw new InvalidOperationException("no thread"));
        // The world is gone when the index is handed over.
        var book = new Book();
        book.Add(1, [3]);
        bool gone = false, ran = false;
        var world = Make<IWorldAccessor>((name, _) => name == "get_FastSearchRecipesByIngredient" && !gone ? book.Known : throw new InvalidOperationException(name));
        CraftingSearchPatch.Prepare(world, a => { ran = gone; a(); }, a => { gone = true; a(); });
        Assert.True(ran);
    });
}
