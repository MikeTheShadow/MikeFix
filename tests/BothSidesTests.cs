using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Xunit;

namespace MikeFix.Tests;

public class BothSidesTests
{
    static JsonObject Json(string s) => new(JToken.Parse(s));

    [Fact]
    public void Server_and_client_blocks_share_attributes()
    {
        Block server = new() { Attributes = Json("{a:1}") }, client = new() { Attributes = Json("{a:1}") }, other = new() { Attributes = Json("{a:2}") };
        var pool = new JsonPool();
        BothSides.ShareAttributes([server, null, new Block()], pool);
        BothSides.ShareAttributes([client, other], pool);
        Assert.Same(server.Attributes, client.Attributes);
        Assert.NotSame(server.Attributes, other.Attributes);
    }

    [Fact]
    public void One_that_is_used_often_is_replaced_everywhere()
    {
        JsonObject first = Json("{a:1}"), again = Json("{a:1}");
        var pool = new JsonPool();
        pool.Share(first);
        Assert.Same(first, pool.Share(again));
        Assert.Same(first, pool.Share(again));
        Assert.Equal(2, pool.Replaced);
    }

    sealed class OtherJson(JToken token) : JsonObject(token);

    [Fact]
    public void Another_kind_of_JsonObject_stays_separate()
    {
        var pool = new JsonPool();
        Assert.NotSame(pool.Share(Json("{a:1}")), pool.Share(new OtherJson(JToken.Parse("{a:1}"))));
    }

    /// <summary>Found by the review of the parity test: writing to a read-only one throws.</summary>
    [Fact]
    public void Blocks_and_items_keep_the_kind_of_their_attributes()
    {
        Block a = new() { Attributes = Json("{a:1}") }, b = new() { Attributes = new OtherJson(JToken.Parse("{a:1}")) }, c = new() { Attributes = Json("{a:1}") };
        AttributeSharing.Share([a, b, null, c], new JsonPool());
        Assert.IsType<OtherJson>(b.Attributes);
        Assert.Same(a.Attributes, c.Attributes);
    }

    /// <summary>A mod's own kind may carry fields that its JSON doesn't show.</summary>
    [Fact]
    public void Attributes_of_a_mods_own_kind_are_left_alone()
    {
        JsonObject a = new OtherJson(JToken.Parse("{a:1}")), b = new OtherJson(JToken.Parse("{a:1}"));
        var pool = new JsonPool();
        Assert.Same(a, pool.Share(a));
        Assert.Same(b, pool.Share(b));
    }

    static CraftingRecipeIngredient Ingredient(JsonObject? attributes = null, IAttribute? resolved = null)
    {
        var ingredient = new CraftingRecipeIngredient { Code = new AssetLocation("game", "stick"), Type = EnumItemClass.Item, Attributes = attributes };
        if (resolved != null) { var tree = new TreeAttribute(); tree["a"] = resolved; ingredient.ResolvedAttributes = tree; }
        return ingredient;
    }

    static string? KeyOf(CraftingRecipeIngredient ingredient)
    {
        using var stream = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(stream);
        return RecipeIngredientSharing.Key(ingredient, stream, writer);
    }

    [Fact]
    public void Ingredients_are_only_the_same_with_the_same_kind_of_attributes()
    {
        Assert.NotNull(KeyOf(Ingredient(Json("{a:1}"))));
        Assert.Equal(KeyOf(Ingredient(Json("{a:1}"))), KeyOf(Ingredient(Json("{a:1}"))));
        Assert.NotEqual(KeyOf(Ingredient(Json("{a:1}"))), KeyOf(Ingredient(new OtherJson(JToken.Parse("{a:1}")))));
    }

    [Fact]
    public void Ingredients_are_only_the_same_with_the_same_kind_of_numbers()
    {
        Assert.NotNull(KeyOf(Ingredient(resolved: new IntAttribute(1))));
        Assert.Equal(KeyOf(Ingredient(resolved: new IntAttribute(1))), KeyOf(Ingredient(resolved: new IntAttribute(1))));
        Assert.NotEqual(KeyOf(Ingredient(resolved: new IntAttribute(1))), KeyOf(Ingredient(resolved: new LongAttribute(1))));
    }

    /// <summary>What the game leaves out when it writes an ingredient down for sending.</summary>
    [Fact]
    public void Ingredients_differ_by_what_the_game_does_not_send()
    {
        CraftingRecipeIngredient With(System.Action<CraftingRecipeIngredient> change) { var ingredient = Ingredient(); change(ingredient); return ingredient; }
        string plain = KeyOf(Ingredient())!;
        Assert.NotEqual(KeyOf(With(i => i.RecipeAttributes = Json("{a:1}"))), KeyOf(With(i => i.RecipeAttributes = new OtherJson(JToken.Parse("{a:1}")))));
        Assert.NotEqual(plain, KeyOf(With(i => i.ReturnedStack = new JsonItemStack { Code = new AssetLocation("game", "bowl") })));
        Assert.NotEqual(KeyOf(With(i => i.ReturnedStack = new JsonItemStack { Code = new AssetLocation("game", "bowl"), Attributes = Json("{a:1}") })),
            KeyOf(With(i => i.ReturnedStack = new JsonItemStack { Code = new AssetLocation("game", "bowl"), Attributes = Json("{a:2}") })));
        var stack = HarmonyLib.AccessTools.Field(typeof(CraftingRecipeIngredient), "resolvedItemStack");
        Assert.NotEqual(KeyOf(With(i => i.MatchingType = EnumRecipeMatchType.Wildcard)),
            KeyOf(With(i => { i.MatchingType = EnumRecipeMatchType.Wildcard; stack.SetValue(i, new ItemStack()); })));
    }

    [Fact]
    public void Boxes_with_minus_zero_are_not_the_same_as_with_zero()
    {
        CuboidfWithId[] Boxes(float x) => [new CuboidfWithId { X1 = x, X2 = 1, Y2 = 1, Z2 = 1, Id = "a" }];
        Assert.True(DisplayBoxSharing.SameBoxes(Boxes(0f), Boxes(0f)));
        Assert.True(DisplayBoxSharing.SameBoxes(Boxes(-0f), Boxes(-0f)));
        Assert.False(DisplayBoxSharing.SameBoxes(Boxes(0f), Boxes(-0f)));
    }

    static BlockSounds Sounds(string walk = "walk/grass", float range = 12, string? axe = null) => new()
    {
        Ambient = new AssetLocation("sounds/creek"),
        Walk = new SoundAttributes { Location = new AssetLocation(walk), Range = range, Pitch = NatFloat.createUniform(1, 0.25f), Volume = NatFloat.One },
        ByTool = axe == null ? null : new() { [EnumTool.Axe] = Sounds(axe) },
    };

    sealed class OtherSounds : BlockSounds;

    [Fact]
    public void Blocks_with_equal_sounds_share_them()
    {
        var blocks = new[] { Sounds(), Sounds(), Sounds(axe: "chop"), Sounds(axe: "chop") }.Select(s => new Block { Sounds = s }).ToArray();
        Assert.Equal(2, BlockSoundSharing.Share([.. blocks, null], []));
        Assert.Same(blocks[0].Sounds, blocks[1].Sounds);
        Assert.Same(blocks[2].Sounds, blocks[3].Sounds);
        Assert.NotSame(blocks[0].Sounds, blocks[2].Sounds);
    }

    [Fact]
    public void Any_difference_keeps_sounds_separate()
    {
        var pitch = Sounds();
        pitch.Walk = pitch.Walk with { Pitch = NatFloat.createGauss(1, 0.25f) };
        var ambient = Sounds();
        ambient.AmbientBlockCount = 3;
        var sets = new[] { Sounds(), Sounds("walk/stone"), Sounds(range: 13), Sounds(axe: "chop"), Sounds(axe: "saw"), pitch, ambient, new OtherSounds(), new OtherSounds() };
        Assert.Equal(0, BlockSoundSharing.Share(sets.Select(s => new Block { Sounds = s }), []));
    }

    static Shape Creature(double rotation = 30, int frame = 5) => new()
    {
        Elements = [Part("head"), Part("leg")],
        Animations =
        [
            new Animation
            {
                Code = "walk", Name = "walk", QuantityFrames = 20,
                KeyFrames =
                [
                    new AnimationKeyFrame { Frame = 0, Elements = new() { ["head"] = Pose(0), ["leg"] = Pose(10) } },
                    new AnimationKeyFrame { Frame = frame, Elements = new() { ["head"] = Pose(rotation) } },
                ],
            },
        ],
    };

    static ShapeElement Part(string name) => new() { Name = name, From = [0, 0, 0], To = [1, 1, 1] };

    static AnimationKeyFrameElement Pose(double x) => new() { RotationX = (float)x, RotationY = 0, RotationZ = 0 };

    static void Resolve(Shape shape)
    {
        var parts = shape.Elements.ToDictionary(e => e.Name!);
        foreach (var keyframe in shape.Animations[0].KeyFrames) keyframe.Resolve(parts);
    }

    static AnimationKeyFrameElement Head(Shape shape) => shape.Animations[0].KeyFrames[1].Elements["head"];

    [Fact]
    public void Creatures_share_positions_but_not_the_keyframes_gear_is_added_to()
    {
        Shape a = Creature(), b = Creature();
        var pool = new KeyframeSharing.Pool();
        pool.Share(a);
        pool.Share(b);
        pool.Share(b);
        Assert.Same(Head(a), Head(b));
        Assert.Equal((6, 3, 3), (pool.Total, pool.Replaced, pool.Distinct));

        b.Animations[0].KeyFrames[1].Elements["hat"] = Pose(1);
        Assert.False(a.Animations[0].KeyFrames[1].Elements.ContainsKey("hat"));
    }

    [Theory]
    [InlineData(31, 5)]
    [InlineData(30, 6)] // an entry knows its own frame, so the same position in another frame is not the same
    public void Different_positions_and_frames_stay_separate(double rotation, int frame)
    {
        Shape a = Creature(), b = Creature(rotation, frame);
        var pool = new KeyframeSharing.Pool();
        pool.Share(a);
        pool.Share(b);
        Assert.NotSame(Head(a), Head(b));
    }

    /// <summary>Found by tools/parity: 0 equals -0, so some poses got the one for the other. Every value has to stay exactly what it was.</summary>
    [Fact]
    public void Minus_zero_stays_minus_zero()
    {
        Shape a = Creature(rotation: 0.0), b = Creature(rotation: -0.0);
        var pool = new KeyframeSharing.Pool();
        pool.Share(a);
        pool.Share(b);
        Assert.False(double.IsNegative(Head(a).RotationX!.Value));
        Assert.True(double.IsNegative(Head(b).RotationX!.Value));
    }

    /// <summary>The game fills in what it animates with when a creature is first seen, which may be before or after.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Animations_move_the_same_as_before(bool firstSeenBefore, bool secondSeenBefore)
    {
        Shape a = Creature(), b = Creature(), untouched = Creature();
        if (firstSeenBefore) Resolve(a);
        if (secondSeenBefore) Resolve(b);
        var pool = new KeyframeSharing.Pool();
        pool.Share(a);
        pool.Share(b);
        if (!firstSeenBefore) Resolve(a);
        if (!secondSeenBefore) Resolve(b);
        Resolve(untouched);
        Assert.Equal(Movement(untouched), Movement(a));
        Assert.Equal(Movement(untouched), Movement(b));
    }

    static List<float> Movement(Shape shape)
    {
        var animation = shape.Animations[0];
        animation.GenerateAllFrames(shape.Elements, []);
        return animation.PrevNextKeyFrameByFrame.SelectMany(f => f).SelectMany(f => f.RootElementTransforms).SelectMany(p => new[] { p.degX, p.degY, p.degZ, p.translateX }).ToList();
    }

    /// <summary>Creatures come into view, and their animations are prepared, while the background thread shares the poses.</summary>
    [Fact]
    public void Poses_can_be_shared_while_the_game_prepares_the_same_animations()
    {
        var resolved = AccessTools.FieldRefAccess<AnimationKeyFrame, IDictionary<ShapeElement, AnimationKeyFrameElement>>("ElementsByShapeElement");
        var parts = Enumerable.Range(0, 12).ToDictionary(i => "part" + i, i => new ShapeElement { Name = "part" + i });
        for (int round = 0; round < 1500; round++)
        {
            var shapes = Enumerable.Range(0, 6).Select(_ => new Shape
            {
                Animations = [new Animation { KeyFrames = [.. Enumerable.Range(0, 4).Select(f => new AnimationKeyFrame { Frame = f, Elements = parts.Keys.ToDictionary(p => p, p => new AnimationKeyFrameElement { RotationX = p.Length + p[^1] }) })] }],
            }).ToArray();
            var frames = shapes.SelectMany(s => s.Animations[0].KeyFrames).ToArray();
            foreach (var frame in frames) frame.Resolve(parts);
            using var start = new System.Threading.Barrier(2);
            Exception? failed = null;
            var game = new System.Threading.Thread(() =>
            {
                start.SignalAndWait();
                try { for (int i = 0; i < 5; i++) foreach (var frame in frames) frame.Resolve(parts); }
                catch (Exception e) { failed = e; }
            });
            game.Start();
            start.SignalAndWait();
            var pool = new KeyframeSharing.Pool();
            foreach (var shape in shapes) pool.Share(shape);
            game.Join();
            Assert.Null(failed);
            Assert.True(pool.Replaced > 0);
            foreach (var frame in frames)
            {
                Assert.Equal(parts.Count, resolved(frame).Count);
                Assert.All(parts, p => Assert.Equal((float)(p.Key.Length + p.Key[^1]), resolved(frame)[p.Value].RotationX));
            }
        }
    }
}
