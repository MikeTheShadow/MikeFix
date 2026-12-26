using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Xunit;

namespace MikeFix.Tests;

public class RecipeLoadingTests
{
    [Fact]
    public void Notes_each_recipe_once_in_the_games_order()
    {
        var recipes = Enumerable.Range(0, 60).Select(_ => (IRecipeBase)new GridRecipe()).ToArray();
        var random = new Random(5);
        List<IRecipeBase> game = [], ours = [];
        for (int i = 0; i < 3000; i++)
        {
            var recipe = recipes[random.Next(recipes.Length)];
            game.AddIfNotPresent(recipe);
            RecipeIndexPatch.AddIfNotPresent(ours, recipe);
            if (i % 500 == 250) { game.RemoveAt(3); ours.RemoveAt(3); } // someone else changes the list
            Assert.Equal(game, ours);
        }
    }
}
