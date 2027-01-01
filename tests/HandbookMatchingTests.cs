using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class HandbookMatchingTests
{
    static HandbookMatchingTests() => HandbookPatch.Apply(new HarmonyLib.Harmony("mikefix-tests"));

    /// <summary>An api whose members all return null/default; the comparison code only passes it along.</summary>
    public class NullApi : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? m, object?[]? args) =>
            m!.ReturnType.IsValueType && m.ReturnType != typeof(void) ? System.Activator.CreateInstance(m.ReturnType) : null;
    }

    static readonly FieldInfo Api = typeof(CollectibleObject).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!;

    static T Make<T>(int id, string code) where T : Item, new()
    {
        var item = new T { Code = new AssetLocation(code) };
        item.ItemId = id;
        Api.SetValue(item, DispatchProxy.Create<ICoreAPI, NullApi>());
        return item;
    }

    /// <summary>Like some modded items: equal to stacks of a different item.</summary>
    class LooseItem : Item
    {
        public override bool Equals(ItemStack a, ItemStack b, params string[] ignore) => b.Id == 1;
    }

    static ItemStack Stack(Item item, string? flavour = null)
    {
        var stack = new ItemStack(item);
        if (flavour != null) stack.Attributes.SetString("flavour", flavour);
        return stack;
    }

    static CookingRecipeStack Valid(string code, ItemStack? resolved = null, ItemStack? cooked = null) => new()
    {
        Code = new AssetLocation(code),
        ResolvedItemstack = resolved,
        CookedStack = cooked == null ? null : new JsonItemStack { Code = cooked.Collectible.Code, ResolvedItemstack = cooked },
    };

    static CookingRecipeIngredient Ingredient(params CookingRecipeStack[] valid) => new() { Code = "x", ValidStacks = valid };

    static readonly Item Apple = Make<Item>(1, "game:fruit-apple"), Pear = Make<Item>(2, "game:fruit-pear"),
        Stick = Make<Item>(3, "game:stick"), ModApple = Make<Item>(4, "other:fruit-apple");

    static readonly ItemStack[] All = [Stack(Stick), Stack(Pear), Stack(Apple), Stack(Apple, "sour"), Stack(ModApple), Stack(Apple, "sweet")];

    static void SameAsCheckingEverything(ItemStack[] all, CookingRecipeIngredient ingredient, int expected)
    {
        var slow = all.Where(s => ingredient.GetMatchingStack(s) != null).ToArray();
        var fast = new StackIndex(all).Candidates(ingredient).Where(s => ingredient.GetMatchingStack(s) != null).ToArray();
        Assert.Equal(expected, slow.Length);
        Assert.True(slow.SequenceEqual(fast, ReferenceEqualityComparer.Instance), $"expected {slow.Length} stacks, got {fast.Length}");
    }

    [Fact]
    public void Finds_the_exact_item_with_the_right_attributes() =>
        SameAsCheckingEverything(All, Ingredient(Valid("fruit-apple", Stack(Apple, "sour"))), 1);

    [Fact]
    public void Finds_wildcards_in_the_original_order_and_only_in_their_domain() =>
        SameAsCheckingEverything(All, Ingredient(Valid("fruit-*")), 4);

    [Fact]
    public void Finds_wildcards_for_any_domain() =>
        SameAsCheckingEverything(All, Ingredient(Valid("*:fruit-*")), 5);

    [Fact]
    public void Finds_the_cooked_form() =>
        SameAsCheckingEverything(All, Ingredient(Valid("stick", Stack(Stick), Stack(Pear))), 2);

    [Fact]
    public void Several_options_that_overlap_list_each_stack_once() =>
        SameAsCheckingEverything(All, Ingredient(Valid("fruit-apple", Stack(Apple)), Valid("fruit-*")), 4);

    [Fact]
    public void Still_asks_items_that_bring_their_own_comparison()
    {
        var loose = Make<LooseItem>(9, "mod:loose");
        SameAsCheckingEverything([Stack(loose), .. All], Ingredient(Valid("fruit-apple", Stack(Apple))), 2);
    }

    [Fact]
    public void Leaves_out_items_that_cannot_match() =>
        Assert.Equal(3, new StackIndex(All).Candidates(Ingredient(Valid("fruit-apple", Stack(Apple)))).Count());

    /// <summary>Enough of a client api for the handbook's recipe code: a cache, a world and a random source.</summary>
    public class FakeApi : DispatchProxy
    {
        readonly Dictionary<string, object> cache = [];
        static readonly System.Random rand = new(1);

        protected override object? Invoke(MethodInfo? m, object?[]? args) => m!.Name switch
        {
            "get_ObjectCache" => cache,
            "get_World" => Create(m.ReturnType, typeof(FakeApi)),
            "get_Rand" => rand,
            "get_Logger" or "get_ClassRegistry" => Create(m.ReturnType, typeof(NullApi)),
            _ => m.ReturnType.IsValueType && m.ReturnType != typeof(void) ? System.Activator.CreateInstance(m.ReturnType) : null,
        };
    }

    static CookingRecipe Recipe(params CookingRecipeIngredient[] ingredients) => new() { Code = "compote", Ingredients = ingredients };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void The_stacks_for_each_ingredient_are_the_same_as_the_games(int least)
    {
        var api = DispatchProxy.Create<ICoreClientAPI, FakeApi>();
        var fruit = Ingredient(Valid("game:fruit-*"));
        fruit.MinQuantity = least;
        fruit.MaxQuantity = 2;
        var recipe = Recipe(fruit, Ingredient(Valid("fruit-apple", Stack(Apple, "sour"))));
        foreach (var valid in recipe.Ingredients!.SelectMany(i => i.ValidStacks)) valid.StackSize = 3;

        IngredientWithMatchingStacks[] Resolve(bool ours)
        {
            bool before = MF.Config.SpeedUpHandbookRecipes;
            MF.Config.SpeedUpHandbookRecipes = ours;
            try { return IngredientWithMatchingStacks.Resolve(api, recipe, All, "test"); }
            finally { MF.Config.SpeedUpHandbookRecipes = before; }
        }
        string[] Describe(IngredientWithMatchingStacks found) =>
            [found.Ingredint.Code + found.Ingredint.MinQuantity, .. found.Stacks.Select(s => s == null ? "nothing" : $"{s.StackSize} {s.Collectible.Code} {s.Attributes.GetString("flavour")}")];

        var game = Resolve(false);
        long asked = HandbookPatch.Resolved;
        var mine = Resolve(true);

        Assert.Equal(asked + 1, HandbookPatch.Resolved);
        Assert.Equal(least == 0 ? 5 : 4, game[0].Stacks.Length);
        Assert.Equal(game.Select(Describe), mine.Select(Describe));
        Assert.NotSame(recipe.Ingredients[0], mine[0].Ingredint);
        Assert.DoesNotContain(mine[0].Stacks, s => All.Contains(s, ReferenceEqualityComparer.Instance));
    }

    [Fact]
    public void An_item_the_game_did_not_find_for_its_ingredient_gives_a_meal_without_it_instead_of_a_crash()
    {
        var api = DispatchProxy.Create<ICoreClientAPI, FakeApi>();
        var fruit = Ingredient(Valid("game:fruit-*"));
        fruit.MinQuantity = fruit.MaxQuantity = 1;
        IngredientWithMatchingStacks[] found = [new() { Ingredint = fruit.Clone(), Stacks = [Stack(Pear)] }];

        var meal = Recipe(fruit).GenerateRandomMeal(api, found, null, 1, Stack(Apple));

        Assert.Equal(Pear.Code, Assert.Single(meal)!.Collectible.Code);
    }

    /// <summary>A mod item with its own idea of equality.</summary>
    class EqualsAnything : Item
    {
        public override bool Equals(ItemStack thisStack, ItemStack otherStack, params string[] ignoreAttributeSubTrees) => true;
    }

    [Fact]
    public void Only_stacks_that_could_equal_a_recipe_output_are_left_to_compare()
    {
        var odd = new ItemStack(new EqualsAnything { Code = new AssetLocation("game:odd") });
        ItemStack[] all = [Stack(Apple), Stack(Pear), Stack(Apple, "sour"), Stack(Stick), odd];

        var left = HandbookPatch.StacksThatCouldEqual(all, [Stack(Apple), null]);

        Assert.Equal([all[0], all[2], odd], left);
    }
}
