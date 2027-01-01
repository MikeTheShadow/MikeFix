using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Xunit;

namespace MikeFix.Tests;

public class JsonSharingTests
{
    static JsonObject Json(string s) => new(JToken.Parse(s));

    [Fact]
    public void Identical_content_becomes_one_object()
    {
        var pool = new JsonPool();
        var first = pool.Share(Json("{a:1,b:[true,null]}"));
        Assert.Same(first, pool.Share(Json("{ a: 1, b: [ true, null ] }")));
        Assert.Equal(1, pool.Replaced);
    }

    [Theory]
    [InlineData("{a:1}", "{a:2}")]
    [InlineData("{a:1}", "{a:1.0}")]
    [InlineData("{a:1}", "{a:'1'}")]
    [InlineData("{a:null}", "{}")]
    [InlineData("{a:1,b:2}", "{b:2,a:1}")]
    public void Different_content_stays_separate(string x, string y)
    {
        var pool = new JsonPool();
        Assert.NotSame(pool.Share(Json(x)), pool.Share(Json(y)));
        Assert.Equal(0, pool.Replaced);
    }

    [Fact]
    public void Missing_json_stays_missing() => Assert.Null(new JsonPool().Share(null));

    [Fact]
    public void Recipes_share_output_and_ingredient_attributes_but_not_the_outputs()
    {
        GridRecipe Recipe() => new()
        {
            Attributes = Json("{r:1}"),
            Output = new CraftingRecipeIngredient { Attributes = Json("{o:1}"), RecipeAttributes = Json("{x:1}") },
            ResolvedIngredients = [new CraftingRecipeIngredient { Attributes = Json("{i:1}") }, null],
        };
        GridRecipe a = Recipe(), b = Recipe();

        StackAttributeSharing.ShareRecipes([a, b], new JsonPool());

        Assert.Same(a.Attributes, b.Attributes);
        Assert.Same(a.Output!.Attributes, b.Output!.Attributes);
        Assert.Same(a.Output.RecipeAttributes, b.Output.RecipeAttributes);
        Assert.Same(a.ResolvedIngredients![0]!.Attributes, b.ResolvedIngredients![0]!.Attributes);
        Assert.NotSame(a.Output, b.Output);
    }

    [Fact]
    public void Creative_inventory_stacks_share_attributes()
    {
        Item WithStack() => new()
        {
            CreativeInventoryStacks = [new CreativeTabAndStackList { Tabs = ["general"], Stacks = [new JsonItemStack { Code = null!, Attributes = Json("{m:'oak'}") }] }],
        };
        Item a = WithStack(), b = WithStack();

        StackAttributeSharing.ShareCreativeStacks([a, new Item(), b], new JsonPool());

        Assert.Same(a.CreativeInventoryStacks[0].Stacks[0].Attributes, b.CreativeInventoryStacks[0].Stacks[0].Attributes);
    }

    [Fact]
    public void Entity_types_share_identical_behavior_configs_on_both_sides()
    {
        EntityProperties Type(string health) => new()
        {
            Server = new EntityServerProperties([Json("{code:'health',max:" + health + "}"), Json("{code:'taskai'}")], null),
            Client = new EntityClientProperties([Json("{code:'nametag'}")], null),
        };
        EntityProperties wolf = Type("10"), bear = Type("50");

        EntityBehaviorSharing.Share([wolf, bear, new EntityProperties()], new JsonPool());

        Assert.NotSame(wolf.Server.BehaviorsAsJsonObj[0], bear.Server.BehaviorsAsJsonObj[0]);
        Assert.Equal(50, bear.Server.BehaviorsAsJsonObj[0]["max"].AsInt());
        Assert.Same(wolf.Server.BehaviorsAsJsonObj[1], bear.Server.BehaviorsAsJsonObj[1]);
        Assert.Same(wolf.Client.BehaviorsAsJsonObj[0], bear.Client.BehaviorsAsJsonObj[0]);
    }
}
