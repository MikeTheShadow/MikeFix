using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class PageListTests
{
    static PageListTests()
    {
        // The game's own loader asks for the Windows name, and only the game's launcher maps it.
        NativeLibrary.SetDllImportResolver(typeof(Cairo.Context).Assembly, (name, assembly, path) =>
            name.StartsWith("libcairo") && NativeLibrary.TryLoad("libcairo.so.2", out var cairo) ? cairo : 0);
        PageLists.Apply(new Harmony("mikefix-tests-lists"));
    }

    static readonly FieldInfo Api = typeof(CollectibleObject).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!;
    static readonly ICoreClientAPI capi = DispatchProxy.Create<ICoreClientAPI, HandbookMatchingTests.FakeApi>();
    static readonly CollectibleBehaviorHandbookTextAndExtraInfo info = new(new Item());
    static readonly MethodInfo add = AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addToListUniquely");

    /// <summary>Like some modded items: equal to stacks of a different item.</summary>
    class LooseItem : Item
    {
        public override bool Equals(ItemStack a, ItemStack b, params string[] ignore) => b.Id == 1;
    }

    static T Make<T>(int id, string code, string? attributes = null) where T : Item, new()
    {
        var item = new T { Code = new AssetLocation(code), ItemId = id };
        if (attributes != null) item.Attributes = new JsonObject(JToken.Parse(attributes));
        Api.SetValue(item, DispatchProxy.Create<ICoreAPI, HandbookMatchingTests.NullApi>());
        return item;
    }

    static ItemStack Stack(Item item, string? flavour = null)
    {
        var stack = new ItemStack(item);
        if (flavour != null) stack.Attributes.SetString("flavour", flavour);
        return stack;
    }

    static T Both<T>(System.Func<T> run)
    {
        try
        {
            MF.Config.NarrowHandbookPages = false;
            var game = run();
            MF.Config.NarrowHandbookPages = true;
            Assert.Equal(game, run());
            return game;
        }
        finally { MF.Config.NarrowHandbookPages = true; }
    }

    [Fact]
    public void Only_new_stacks_are_added_to_a_list()
    {
        Item apple = Make<Item>(1, "game:apple"), pear = Make<Item>(2, "game:pear"), loose = Make<LooseItem>(3, "game:loose");
        ItemStack[] some = [Stack(apple), Stack(apple, "sour"), Stack(pear), Stack(loose)];
        var random = new Random(3);

        for (int round = 0; round < 200; round++)
        {
            var entries = Enumerable.Range(0, 12).Select(_ => some[random.Next(some.Length)].Clone()).ToList();
            Both(() =>
            {
                var list = new List<ItemStack>();
                foreach (var entry in entries) add.Invoke(info, [capi, list, entry]);
                return string.Join(",", list.Select(s => entries.IndexOf(s)));
            });
        }
    }

    [Fact]
    public void Stacks_added_and_removed_by_others_count_too()
    {
        Item apple = Make<Item>(1, "game:apple"), pear = Make<Item>(2, "game:pear");
        Both(() =>
        {
            var list = new List<ItemStack>();
            void Add(ItemStack stack) => add.Invoke(info, [capi, list, stack]);
            Add(Stack(apple));
            list.Add(Stack(pear));
            Add(Stack(pear));
            list.RemoveAt(0);
            Add(Stack(apple));
            list.Clear();
            Add(Stack(pear));
            Add(Stack(apple));
            return string.Join(",", list.Select(s => s.Collectible.Code));
        });
    }

    /// <summary>Notes how often the game's own comparison looked at it.</summary>
    class CountingAttribute() : IntAttribute(1)
    {
        public static int Compared;
        public override bool Equals(IWorldAccessor world, IAttribute other)
        {
            Compared++;
            return base.Equals(world, other);
        }
    }

    static int ComparisonsToList(IEnumerable<ItemStack> entries)
    {
        CountingAttribute.Compared = 0;
        var list = new List<ItemStack>();
        foreach (var entry in entries) add.Invoke(info, [capi, list, entry]);
        return CountingAttribute.Compared;
    }

    static ItemStack Counted(CollectibleObject collectible, string key, IAttribute value)
    {
        var stack = collectible is Block block ? new ItemStack(block) : new ItemStack((Item)collectible);
        stack.Attributes["count"] = new CountingAttribute();
        stack.Attributes[key] = value;
        return stack;
    }

    static TreeAttribute Tree(string key, IAttribute value) => new() { [key] = value };

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // furniture mods keep wood and cloth in a tree of their own
    public void Variants_with_different_text_are_not_compared(bool nested)
    {
        var bed = Make<Item>(1, "game:bed");
        IAttribute Wood(int i) => nested ? Tree("wood", new StringAttribute("wood" + i)) : new StringAttribute("wood" + i);

        Assert.Equal(0, ComparisonsToList(Enumerable.Range(0, 50).Select(i => Counted(bed, "types", Wood(i)))));
        Assert.Equal(50, ComparisonsToList(Enumerable.Range(0, 100).Select(i => Counted(bed, "types", Wood(i % 50)))));
    }

    /// <summary>Comparing a container unpacks its contents, so leaving a comparison out would change what a page shows.</summary>
    [Fact]
    public void Containers_and_stacks_holding_stacks_are_compared_as_often_as_in_the_game()
    {
        var crock = new BlockContainer { Code = new AssetLocation("game:crock"), BlockId = 1 };
        Api.SetValue(crock, DispatchProxy.Create<ICoreAPI, HandbookMatchingTests.NullApi>());
        Item bag = Make<Item>(2, "game:bag"), apple = Make<Item>(3, "game:apple");

        Assert.True(Both(() => ComparisonsToList(Enumerable.Range(0, 9).Select(i => Counted(crock, "label", new StringAttribute("text" + i))))) > 0);
        Assert.True(Both(() => ComparisonsToList(Enumerable.Range(0, 9).Select(i =>
        {
            var stack = Counted(bag, "inside", Tree("slot", new ItemstackAttribute(Stack(apple))));
            stack.Attributes.SetString("label", "text" + i);
            return stack;
        }))) > 0);
    }

    [Fact]
    public void Whatever_the_attributes_the_same_stacks_are_listed_as_by_the_game()
    {
        Item thing = Make<Item>(1, "game:thing"), apple = Make<Item>(2, "game:apple"), pear = Make<Item>(3, "game:pear");
        System.Func<IAttribute?>[] values =
        [
            () => null, () => new StringAttribute("1"), () => new StringAttribute("a"), () => new StringAttribute("A"), () => new StringAttribute(""),
            () => new IntAttribute(1), () => new LongAttribute(1), () => new IntAttribute(2), () => new BoolAttribute(true),
            () => new FloatAttribute(1), () => new DoubleAttribute(1.000001), () => new DoubleAttribute(1.1),
            () => new IntArrayAttribute(new int[] { 1, 2 }), () => new LongArrayAttribute(new long[] { 1, 2 }), () => new StringArrayAttribute(["a"]),
            () => new IntArrayAttribute(new int[0]), () => new StringArrayAttribute([]), () => new TreeArrayAttribute([]), () => new TreeArrayAttribute([Tree("x", new IntAttribute(1))]),
            () => new TreeAttribute(), () => Tree("wood", new StringAttribute("oak")), () => Tree("wood", new StringAttribute("elm")),
            () => Tree("wood", Tree("wood", new StringAttribute("oak"))), () => Tree("temperature", new StringAttribute("hot")),
            () => new TreeAttribute { ["wood"] = new StringAttribute("oak"), ["toolMode"] = new IntAttribute(3) },
            () => new TreeAttribute { ["cloth"] = new StringAttribute("red"), ["wood"] = new StringAttribute("oak") },
            () => new TreeAttribute { ["wood"] = new StringAttribute("oak"), ["cloth"] = new StringAttribute("red") },
            () => new TreeAttribute { ["wood"] = new StringAttribute("red"), ["cloth"] = new StringAttribute("oak") },
            () => new ItemstackAttribute(Stack(apple)), () => new ItemstackAttribute(Stack(apple, "sour")), () => new ItemstackAttribute(Stack(pear)),
        ];
        string[] keys = ["wood", "cloth", "temperature"]; // the game ignores the last one
        var random = new Random(7);
        ItemStack Any()
        {
            var stack = new ItemStack(thing);
            foreach (var key in keys.OrderBy(_ => random.Next()))
            {
                if (random.Next(2) == 0 && values[random.Next(values.Length)]() is { } value) stack.Attributes[key] = value;
            }
            return stack;
        }

        int dropped = 0;
        for (int round = 0; round < 60; round++)
        {
            var entries = Enumerable.Range(0, 150).Select(_ => Any()).ToList();
            var listed = Both(() =>
            {
                var list = new List<ItemStack>();
                foreach (var entry in entries) add.Invoke(info, [capi, list, entry]);
                return string.Join(",", list.Select(s => entries.FindIndex(e => ReferenceEquals(e, s))));
            });
            dropped += entries.Count - listed.Split(',').Length;
        }
        Assert.True(dropped > 1000, "too few equal stacks to tell: " + dropped);

        // Each kind of value against each other, both ways round.
        foreach (var one in values) foreach (var other in values)
        {
            Both(() =>
            {
                var list = new List<ItemStack>();
                foreach (var value in new[] { one, other })
                {
                    var stack = new ItemStack(thing);
                    if (value() is { } set) stack.Attributes["wood"] = set;
                    add.Invoke(info, [capi, list, stack]);
                }
                return list.Count;
            });
        }
    }

    /// <summary>Like furniture mods: one item whose stacks are grouped by an attribute.</summary>
    class Furniture : Item, IHandbookGrouping
    {
        public AssetLocation GetCodeForHandbookGrouping(ItemStack stack) => new("game:chair-" + stack.Attributes.GetString("flavour"));
        public string GetWildcardForHandbookGrouping(string wildcard, ItemStack stack) => wildcard.Replace("{flavour}", stack.Attributes.GetString("flavour"));
    }

    [Theory]
    [InlineData("""["chair-{flavour}"]""")]
    [InlineData("""["chair-*"]""")]
    [InlineData("""["*-oak", "ingot-*"]""")]
    public void Items_that_choose_their_own_group_are_asked(string groupBy)
    {
        var chair = Make<Furniture>(1, "game:furniture", $$"""{ "handbook": { "groupBy": {{groupBy}} } }""");
        var all = new[] { "oak", "pine", "oak", "birch", "pine", "oak", "elm", "ash" }.Select(wood => Stack(chair, wood))
            .Append(Stack(Make<Item>(2, "game:ingot-tin"))).Append(Stack(Make<Item>(3, "game:chair-oak"))).ToList();

        Both(() =>
        {
            var rest = all.ToList();
            var icons = new List<string>();
            while (rest.Count > 0) // the way the game fills a page
            {
                var first = rest[0];
                rest.RemoveAt(0);
                icons.Add(string.Join(",", new SlideshowItemstackTextComponent(capi, first, rest, 40, EnumFloat.Inline).Itemstacks.Select(s => all.IndexOf(s))));
            }
            return string.Join(" / ", icons);
        });
    }

    [Theory]
    [InlineData("""["ingot-*"]""")]
    [InlineData("""["*-copper", "other:ingot-*"]""")]
    [InlineData("""["ingot-copper", "INGOT-T*"]""")]
    [InlineData("""["@(ingot|plate)-tin"]""")]
    [InlineData("""["*:plate-*"]""")]
    [InlineData("""[]""")]
    public void A_slideshow_takes_the_same_stacks_out_of_the_list(string groupBy)
    {
        var first = Make<Item>(1, "game:ingot-gold", $$"""{ "handbook": { "groupBy": {{groupBy}} } }""");
        var all = new[] { "game:ingot-copper", "game:ingot-tin", "game:plate-tin", "game:plate-copper", "other:ingot-tin", "other:plate-tin", "game:ing" }
            .Select((code, i) => Stack(Make<Item>(i + 2, code)))
            .Append(Stack(Make<Item>(20, "game:odd", """{ "handbook": { "isDuplicate": true } }""")))
            .Append(Stack(Make<Item>(21, "game:even", """{ "handbook": { "isDuplicate": false } }"""))).ToList();

        Both(() =>
        {
            var rest = all.ToList();
            var shown = new SlideshowItemstackTextComponent(capi, Stack(first), rest, 40, EnumFloat.Inline);
            return string.Join(",", shown.Itemstacks.Select(s => s.Collectible.Code)) + " / " + string.Join(",", rest.Select(s => s.Collectible.Code));
        });
    }
}
