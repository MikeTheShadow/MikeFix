using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class LiquidPictureTests
{
    static T Make<T>(System.Func<string, object?[]?, object?> answer) where T : class
    {
        var made = DispatchProxy.Create<T, CraftingSearchTests.Fake>();
        ((CraftingSearchTests.Fake)(object)made).Answer = answer;
        return made;
    }

    /// <summary>A bucket in a recipe that needs a liquid, in a game that only knows water.</summary>
    sealed class Picture
    {
        public readonly List<bool> Drawn = []; // with something in it, or empty
        public readonly List<string> Logged = [];
        public Exception? GraphicsFail;
        public System.Func<Item?>? OtherwiseFound; // what GetItem gives from the second time on
        int asked;
        readonly BlockLiquidContainerBase bucket = (BlockLiquidContainerBase)RuntimeHelpers.GetUninitializedObject(typeof(BlockLiquidContainerTopOpened));
        readonly ICoreClientAPI capi;
        readonly GridRecipe recipe;

        public Picture(string content, bool onIngredient = true, string container = "game:woodbucket", bool withoutIngredient = false)
        {
            var water = new Item(1) { Code = new AssetLocation("game:waterportion") };
            water.Attributes = new JsonObject(JToken.Parse("""{ "waterTightContainerProps": { "itemsPerLitre": 100 } }"""));
            var juice = new Item(2) { Code = new AssetLocation("othermod:juiceportion"), Attributes = water.Attributes };
            var world = Make<IClientWorldAccessor>((name, args) => name switch
            {
                "GetItem" when asked++ > 0 && OtherwiseFound != null => OtherwiseFound(),
                "GetItem" => args![0] is AssetLocation wanted ? wanted.Equals(water.Code) ? water : wanted.Equals(juice.Code) ? juice : null : null,
                "get_Collectibles" => new List<CollectibleObject> { water, juice },
                _ => null,
            });
            var render = Make<IRenderAPI>((name, args) =>
            {
                if (name != "RenderItemstackToGui") return null;
                if (GraphicsFail != null) throw GraphicsFail;
                Drawn.Add(((ItemSlot)args![0]!).Itemstack.Attributes.HasAttribute("contents"));
                return null;
            });
            var log = Make<ILogger>((name, args) => { Logged.Add(name + " " + string.Format((string)args![0]!, args.Length > 1 ? (object[])args[1]! : [])); return null; });
            capi = Make<ICoreClientAPI>((name, _) => name switch { "get_World" => world, "get_Render" => render, "get_Logger" => log, "get_ElapsedMilliseconds" => 5000L, _ => null });
            bucket.Code = new AssetLocation(container);
            AccessTools.Field(typeof(CollectibleObject), "api").SetValue(bucket, capi);
            AccessTools.Field(typeof(BlockLiquidContainerBase), "recipeLiquidContents").SetValue(bucket, new Dictionary<string, ItemStack[]>());
            var needs = new JsonObject(JToken.Parse(content));
            recipe = new GridRecipe { ResolvedIngredients = [new CraftingRecipeIngredient { RecipeAttributes = onIngredient ? needs : null }] };
            if (withoutIngredient) recipe.ResolvedIngredients[0] = null;
            if (!onIngredient) recipe.Attributes = new JsonObject(new JObject { ["liquidContainerProps"] = needs.Token });
        }

        public void Draw() => bucket.OnHandbookRecipeRender(capi, recipe, new DummySlot(new ItemStack(bucket)) { BackgroundIcon = "0" }, 0, 0, 0, 40);
    }

    static string Needs(string type, string code) => $$"""{ "requiresContent": { "type": "{{type}}", "code": "{{code}}" }, "requiresLitres": 1 }""";

    static void WithFix(bool on, System.Action test)
    {
        var harmony = new Harmony("mikefix-tests-liquids");
        bool before = MF.Config.PreventMissingLiquidCrash;
        try
        {
            LiquidPicturePatch.Apply(harmony);
            MF.Config.PreventMissingLiquidCrash = on;
            test();
        }
        finally
        {
            MF.Config.PreventMissingLiquidCrash = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    [Theory]
    [InlineData("item", "game:oilportion-olive", true)]
    [InlineData("item", "game:oilportion-olive", false)]
    [InlineData("block", "game:oil", true)]
    [InlineData("item", "game:oilportion-*", true)] // any of several, of which there are none
    [InlineData("block", "game:water*", true)] // there is an item of that name, but no block
    public void A_container_for_a_liquid_that_does_not_exist_is_drawn_empty(string type, string code, bool onIngredient) => WithFix(true, () =>
    {
        var picture = new Picture(Needs(type, code), onIngredient);
        for (int frame = 0; frame < 4; frame++) picture.Draw();
        Assert.Equal([false, false, false], picture.Drawn); // all but the first frame
        Assert.Contains(code, Assert.Single(picture.Logged));
    });

    /// <summary>Without a domain, the game looks for a * in that of the container, but for a whole name in its own.</summary>
    [Theory]
    [InlineData("water*", false)]
    [InlineData("juice*", true)]
    [InlineData("waterportion", true)]
    [InlineData("juiceportion", false)]
    public void A_liquid_without_a_domain_is_looked_for_where_the_game_does(string code, bool there) => WithFix(true, () =>
    {
        var picture = new Picture(Needs("item", code), container: "othermod:jug");
        for (int frame = 0; frame < 2; frame++) picture.Draw();
        Assert.Equal(there ? [true, true] : [false], picture.Drawn);
    });

    [Theory]
    [InlineData("game:waterportion")]
    [InlineData("game:water*")]
    public void A_container_for_a_liquid_that_exists_is_drawn_full(string code) => WithFix(true, () =>
    {
        var picture = new Picture(Needs("item", code));
        picture.Draw();
        picture.Draw();
        Assert.Equal([true, true], picture.Drawn);
        Assert.Empty(picture.Logged);
    });

    public static TheoryData<string, Exception> GraphicsErrors => new()
    {
        { "game:waterportion", new InvalidOperationException() },
        { "game:water*", new DivideByZeroException() }, // the error of a missing one, but it isn't missing
        { "game:waterportion", new Exception("plain") },
        { "game:oilportion-olive", new InvalidOperationException() },
        { "game:oilportion-olive", new Exception("plain") },
        { "game:oilportion-*", new DivideByZeroException() },
    };

    [Theory]
    [MemberData(nameof(GraphicsErrors))]
    public void Errors_that_have_nothing_to_do_with_a_missing_liquid_are_left_alone(string code, Exception error) => WithFix(true, () =>
    {
        var picture = new Picture(Needs("item", code));
        picture.Draw(); // for a missing one the game fails here, before drawing
        int logged = picture.Logged.Count;
        picture.GraphicsFail = error;
        for (int frame = 0; frame < 2; frame++) Assert.Same(error, Assert.Throws(error.GetType(), picture.Draw));
        Assert.Equal(logged, picture.Logged.Count);
    });

    /// <summary>The game wraps what goes wrong in RenderItemstackToGui like this. Here it had already failed at the liquid before, while the setting was off.</summary>
    [Fact]
    public void An_error_of_the_graphics_is_not_taken_for_the_missing_liquid() => WithFix(false, () =>
    {
        var picture = new Picture(Needs("item", "game:oilportion-olive"));
        Assert.Throws<Exception>(picture.Draw);
        MF.Config.PreventMissingLiquidCrash = true;
        picture.GraphicsFail = new Exception("Error while rendering item in slot", new NullReferenceException());
        Assert.Same(picture.GraphicsFail, Assert.Throws<Exception>(picture.Draw));
        Assert.Empty(picture.Logged);
    });

    [Theory]
    [InlineData("""{ "requiresContent": { "type": "item" }, "requiresLitres": 1 }""")]
    [InlineData("""{ "requiresContent": [ 1 ], "requiresLitres": 1 }""")]
    public void A_broken_recipe_fails_as_it_does_in_the_game(string content)
    {
        Exception? game = null;
        WithFix(false, () => game = Record.Exception(new Picture(content).Draw));
        WithFix(true, () => Assert.Equal((game?.GetType(), game?.Message), (Record.Exception(new Picture(content).Draw) is { } e ? (e.GetType(), e.Message) : (null, null))));
        Assert.NotNull(game);
    }

    [Fact]
    public void If_the_check_itself_fails_the_error_of_the_game_comes_through() => WithFix(true, () =>
    {
        var picture = new Picture(Needs("item", "game:oilportion-olive")) { OtherwiseFound = () => throw new InvalidOperationException("the check") };
        Assert.Contains("without item", Assert.Throws<Exception>(picture.Draw).Message);
        Assert.Empty(picture.Logged);
    });

    [Fact]
    public void A_recipe_without_the_ingredient_fails_as_it_does_in_the_game() => WithFix(true, () =>
    {
        var picture = new Picture(Needs("item", "game:oilportion-olive"), onIngredient: false, withoutIngredient: true);
        for (int frame = 0; frame < 2; frame++) Assert.Throws<NullReferenceException>(picture.Draw);
        Assert.Empty(picture.Logged);
    });

    /// <summary>Then the feature is off from the start and the log says so, instead of failing when it is needed.</summary>
    [Fact]
    public void What_it_needs_of_the_game_is_looked_up_when_it_is_applied() =>
        Assert.False(typeof(LiquidPicturePatch).Attributes.HasFlag(TypeAttributes.BeforeFieldInit));

    [Fact]
    public void Switched_off_the_game_does_what_it_always_did() => WithFix(false, () =>
    {
        Assert.Contains("without item", Assert.Throws<Exception>(new Picture(Needs("item", "game:oilportion-olive")).Draw).Message);
        Assert.Throws<DivideByZeroException>(new Picture(Needs("item", "game:oilportion-*")).Draw);
    });
}
