using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Xunit;

namespace MikeFix.Tests;

public class AssetsPacketTests
{
    static GridRecipe Recipe(int i)
    {
        var ingredient = new CraftingRecipeIngredient { Code = new AssetLocation("game", "ingot-" + i), Type = EnumItemClass.Item, Quantity = i };
        return new GridRecipe
        {
            Name = new AssetLocation("game", "recipe" + i), Width = 2, Height = 1, IngredientPattern = "A_", RecipeGroup = i,
            Ingredients = new Dictionary<string, CraftingRecipeIngredient> { ["A"] = ingredient },
            ResolvedIngredients = [ingredient, null],
            Output = new CraftingRecipeIngredient { Code = new AssetLocation("game", "plate-" + i), Type = EnumItemClass.Item },
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(40)]
    [InlineData(100)]
    public void Recipes_written_in_parts_give_the_same_bytes(int perPart)
    {
        var recipes = Enumerable.Range(0, 40).Select(Recipe).ToList();
        new RecipeRegistryGeneric<GridRecipe>(recipes).ToBytes(null!, out var whole, out int quantity);

        using var stream = new FastMemoryStream();
        var parts = Enumerable.Range(0, (recipes.Count + perPart - 1) / perPart)
            .Select(p => AssetsPacketPatch.Write(recipes, p * perPart, System.Math.Min(recipes.Count, (p + 1) * perPart), stream)).ToArray();

        Assert.Equal(40, quantity);
        Assert.NotEmpty(whole);
        Assert.Equal(whole, AssetsPacketPatch.Join(parts));
    }

    [Fact]
    public void The_game_still_builds_its_packet_the_way_the_patch_expects() => AssetsPacketPatch.Apply(new Harmony("mikefix-tests-packet"));
}
