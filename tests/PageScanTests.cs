using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class PageScanTests
{
    static readonly Item Apple = new() { Code = "game:apple", ItemId = 1 }, Pear = new() { Code = "game:pear", ItemId = 2 };

    /// <summary>Like some modded items: equal to stacks of a different item.</summary>
    class LooseItem : Item
    {
        public override bool Equals(ItemStack a, ItemStack b, params string[] ignore) => true;
    }

    static readonly System.Func<Type, bool> byId = type => type != typeof(LooseItem);

    static int[] For(PageIndex.ByItem list, Item item) => list.For(new ItemStack(item)).ToArray();

    [Fact]
    public void Entries_come_back_in_their_original_order_and_once()
    {
        var list = new PageIndex.ByItem();
        list.Add(1, new ItemStack(Apple), byId);
        list.Always(2);
        list.Add(3, new ItemStack(Apple), byId);
        list.Always(3);
        list.Add(4, new ItemStack(Pear), byId);
        list.Add(5, new ItemStack(Apple), byId);
        list.Add(5, new ItemStack(Apple), byId);
        list.Always(7);

        Assert.Equal([1, 2, 3, 5, 7], For(list, Apple));
        Assert.Equal([2, 3, 4, 7], For(list, Pear));
        Assert.Equal([2, 3, 7], For(list, new Item { Code = "game:other", ItemId = 9 }));
    }

    [Fact]
    public void Items_with_their_own_idea_of_equality_are_always_checked()
    {
        var list = new PageIndex.ByItem();
        list.Add(1, new ItemStack(new LooseItem { Code = "game:loose", ItemId = 5 }), byId);
        list.Add(2, null, byId);

        Assert.Equal([1], For(list, Apple));
    }

    [Fact]
    public void A_block_and_an_item_with_the_same_id_are_different()
    {
        var list = new PageIndex.ByItem();
        list.Add(1, new ItemStack(new Block { Code = "game:block", BlockId = 1 }), byId);

        Assert.Empty(For(list, Apple));
    }

    [Fact]
    public void Every_loop_is_found_in_the_games_code()
    {
        var harmony = new Harmony("mikefix-tests-pages");
        try { PageScans.Apply(harmony); }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    static IEnumerable<CodeInstruction> Leaves(IEnumerable<CodeInstruction> code) => new CodeMatcher(code).InstructionEnumeration();
    static IEnumerable<CodeInstruction> Rewrites(IEnumerable<CodeInstruction> code, System.Reflection.Emit.ILGenerator generator, System.Reflection.MethodBase original)
    {
        Assert.NotNull(generator);
        foreach (var instruction in code)
        {
            if (instruction.operand is System.Reflection.MethodInfo { Name: nameof(ItemStack.Satisfies) })
            {
                instruction.opcode = System.Reflection.Emit.OpCodes.Call;
                instruction.operand = AccessTools.Method(typeof(PageScanTests), nameof(Loosely));
            }
            yield return instruction;
        }
    }
    static bool Loosely(ItemStack a, ItemStack b) => true;

    [Fact]
    public void A_section_that_a_mod_has_rewritten_gets_everything_to_choose_from()
    {
        var method = AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addCreatedByInfo");
        foreach (var (transpiler, narrow) in new[] { (nameof(Leaves), true), (nameof(Rewrites), false) })
        {
            var other = new Harmony("another-mod-pages");
            try
            {
                other.Patch(method, transpiler: new HarmonyMethod(typeof(PageScanTests), transpiler));
                Assert.Equal(narrow ? 0 : 1, new Rewriters(method).Now.Length);
                AccessTools.Field(typeof(Rewriters), "askAgain").SetValue(PageScans.rewriters["addCreatedByInfo"], long.MinValue);
                Assert.Equal(narrow, PageScans.MayNarrow("addCreatedByInfo", new ItemStack(Apple)));
                Assert.True(PageScans.MayNarrow("addStoredInInfo", new ItemStack(Apple)));
            }
            finally { other.UnpatchAll(other.Id); }
        }
    }

    // Like Attribute Rendering Library: an attribute of an item is asked for together with the stack, as its variants may have values of their own.
    static Vintagestory.API.Datastructures.JsonObject? Own(Vintagestory.API.Datastructures.JsonObject? attributes, string key, IItemStack stack) =>
        stack.Attributes.HasAttribute("own-" + key) ? new(Newtonsoft.Json.Linq.JToken.Parse("['head']")) : attributes?[key];
    static bool OwnIsTrue(Vintagestory.API.Datastructures.JsonObject? attributes, string key, IItemStack stack) => attributes?.IsTrue(key) == true;

    static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> code, string key, System.Func<CodeInstruction> stack)
    {
        string? last = null;
        foreach (var instruction in code)
        {
            if (last == key && instruction.operand is System.Reflection.MethodInfo { Name: "get_Item" or "IsTrue" } read)
            {
                yield return stack();
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PageScanTests), read.Name == "IsTrue" ? nameof(OwnIsTrue) : nameof(Own)));
            }
            else yield return instruction;
            last = instruction.operand as string;
        }
    }
    static CodeInstruction PageStack() => new(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4);
    static IEnumerable<CodeInstruction> OwnDress(IEnumerable<CodeInstruction> code) => Redirect(code, "allowedDresstypes", PageStack);
    static IEnumerable<CodeInstruction> OwnFlux(IEnumerable<CodeInstruction> code) => Redirect(code, "isFlux", PageStack);
    static IEnumerable<CodeInstruction> NoStack(IEnumerable<CodeInstruction> code) => Redirect(code, "allowedDresstypes", () => new(System.Reflection.Emit.OpCodes.Ldnull));
    static IEnumerable<CodeInstruction> OwnDressAndMore(IEnumerable<CodeInstruction> code) => OwnDress(code).Append(new(System.Reflection.Emit.OpCodes.Nop));
    static IEnumerable<CodeInstruction> OwnText(IEnumerable<CodeInstruction> code, System.Reflection.Emit.ILGenerator generator) => OwnTextBy(code, generator, local => local);
    static IEnumerable<CodeInstruction> OwnTextByNumber(IEnumerable<CodeInstruction> code, System.Reflection.Emit.ILGenerator generator) => OwnTextBy(code, generator, local => (byte)local.LocalIndex);
    static IEnumerable<CodeInstruction> OwnTextBy(IEnumerable<CodeInstruction> code, System.Reflection.Emit.ILGenerator generator, System.Func<System.Reflection.Emit.LocalBuilder, object> written)
    {
        // The stack is in a field here, so it is kept in a new local on the way.
        var list = code.ToList();
        var kept = written(generator.DeclareLocal(typeof(ItemStack)));
        int key = list.FindIndex(i => i.operand is "handbook");
        int load = list.FindLastIndex(key, i => i.operand is System.Reflection.FieldInfo { Name: "stack" });
        list.InsertRange(load + 1, [new(System.Reflection.Emit.OpCodes.Stloc_S, kept), new(System.Reflection.Emit.OpCodes.Ldloc_S, kept)]);
        return Redirect(list, "handbook", () => new(System.Reflection.Emit.OpCodes.Ldloc_S, kept));
    }

    static bool MayNarrowWith(string section, string transpiler, ItemStack stack)
    {
        var other = new Harmony("another-mod-attributes");
        try
        {
            other.Patch(AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), section), transpiler: new HarmonyMethod(typeof(PageScanTests), transpiler));
            AccessTools.Field(typeof(Rewriters), "askAgain").SetValue(PageScans.rewriters[section], long.MinValue);
            Assert.Single(PageScans.rewriters[section].Now);
            return PageScans.MayNarrow(section, stack);
        }
        finally
        {
            other.UnpatchAll(other.Id);
            AccessTools.Field(typeof(Rewriters), "askAgain").SetValue(PageScans.rewriters[section], long.MinValue);
        }
    }

    [Theory]
    [InlineData("addStoredInInfo", nameof(OwnDress))]
    [InlineData("addIngredientForInfo", nameof(OwnFlux))]
    [InlineData("addCreatedByInfo", nameof(OwnText))]
    [InlineData("addCreatedByInfo", nameof(OwnTextByNumber))] // this is how Attribute Rendering Library 3.2.0 does it
    public void A_section_that_only_reads_an_attribute_of_its_own_item_another_way_stays_quick(string section, string transpiler) =>
        Assert.True(MayNarrowWith(section, transpiler, new ItemStack(Apple)));

    [Theory]
    [InlineData(nameof(NoStack))]
    [InlineData(nameof(OwnDressAndMore))]
    public void Any_other_change_of_such_a_section_still_gets_everything(string transpiler) =>
        Assert.False(MayNarrowWith("addStoredInInfo", transpiler, new ItemStack(Apple)));

    [Fact]
    public void What_only_the_other_mod_knows_to_hold_clothes_gets_everything_to_choose_from()
    {
        var stand = new ItemStack(new Item { Code = "game:stand", ItemId = 3, Attributes = new(Newtonsoft.Json.Linq.JToken.Parse("{}")) });
        Assert.True(MayNarrowWith("addStoredInInfo", nameof(OwnDress), stand));
        stand.Attributes.SetBool("own-allowedDresstypes", true);

        Assert.False(MayNarrowWith("addStoredInInfo", nameof(OwnDress), stand));
    }

    // Like GlassMaking: calls of its own in between, so that it can add to the page.
    static void Event(ItemSlot slot, Vintagestory.API.Client.ICoreClientAPI capi, ItemStack[] all, List<Vintagestory.API.Client.RichTextComponentBase> page) { }
    static void SlotEvent(ref ItemSlot slot) { }
    static void ListEvent(ItemStack[] some) { }
    static int Page(System.Reflection.MethodBase method) => method.GetMethodBody()!.LocalVariables.First(l => l.LocalType == typeof(List<Vintagestory.API.Client.RichTextComponentBase>)).LocalIndex;
    static List<CodeInstruction> AddCall(IEnumerable<CodeInstruction> code, System.Func<List<CodeInstruction>, int> before, string method, params CodeInstruction[] given)
    {
        var list = code.ToList();
        int at = before(list);
        Assert.True(at > 0);
        list.InsertRange(at, given.Append(new(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(PageScanTests), method))));
        return list;
    }
    static CodeInstruction[] EventArguments(System.Reflection.MethodBase original) =>
        [new(System.Reflection.Emit.OpCodes.Ldarg_1), new(System.Reflection.Emit.OpCodes.Ldarg_2), new(System.Reflection.Emit.OpCodes.Ldarg_3), new(System.Reflection.Emit.OpCodes.Ldloc, Page(original))];
    static int CallOf(List<CodeInstruction> list, string name) => list.FindIndex(i => i.operand is System.Reflection.MethodInfo m && m.Name == name);

    static IEnumerable<CodeInstruction> AddsCalls(IEnumerable<CodeInstruction> code, System.Reflection.MethodBase original)
    {
        code = AddCall(code, list => CallOf(list, "addGeneralInfo"), nameof(Event), EventArguments(original));
        code = AddCall(code, list => CallOf(list, "addGeneralInfo") + 1, nameof(Event), EventArguments(original));
        return AddCall(code, list => list.FindIndex(i => i.opcode == System.Reflection.Emit.OpCodes.Ret), nameof(Event), EventArguments(original));
    }
    static IEnumerable<CodeInstruction> AddsCallInLoop(IEnumerable<CodeInstruction> code, System.Reflection.MethodBase original) =>
        AddCall(code, list => CallOf(list, "GetDropsForHandbook") + 1, nameof(Event), EventArguments(original));
    static IEnumerable<CodeInstruction> AddsCallThatMayChangeTheItem(IEnumerable<CodeInstruction> code) =>
        AddCall(code, list => CallOf(list, "addGeneralInfo") + 1, nameof(SlotEvent), new CodeInstruction(System.Reflection.Emit.OpCodes.Ldarga_S, (byte)1));
    static IEnumerable<CodeInstruction> AddsCallWithTheShortList(IEnumerable<CodeInstruction> code, System.Reflection.MethodBase original) =>
        AddCall(code, list => list.FindIndex(i => i.opcode == System.Reflection.Emit.OpCodes.Ret), nameof(ListEvent),
            new CodeInstruction(System.Reflection.Emit.OpCodes.Ldloc, original.GetMethodBody()!.LocalVariables.First(l => l.LocalType == typeof(ItemStack[])).LocalIndex));
    static IEnumerable<CodeInstruction> AddsCallAndMore(IEnumerable<CodeInstruction> code, System.Reflection.MethodBase original) => AddsCalls(code, original).Append(new(System.Reflection.Emit.OpCodes.Nop));

    [Fact]
    public void A_section_in_which_a_mod_only_adds_calls_of_its_own_stays_quick() =>
        Assert.True(MayNarrowWith("GetHandbookInfo", nameof(AddsCalls), new ItemStack(Apple)));

    [Theory]
    [InlineData(nameof(AddsCallInLoop))] // it would be asked for fewer items
    [InlineData(nameof(AddsCallThatMayChangeTheItem))]
    [InlineData(nameof(AddsCallWithTheShortList))]
    [InlineData(nameof(AddsCallAndMore))]
    public void An_added_call_that_could_notice_the_short_list_gets_everything(string transpiler) =>
        Assert.False(MayNarrowWith("GetHandbookInfo", transpiler, new ItemStack(Apple)));

    public class World : System.Reflection.DispatchProxy
    {
        public readonly Dictionary<string, object> Answers = [];
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => Answers.GetValueOrDefault(method!.Name);
    }

    [Fact]
    public void The_index_notices_a_recipe_or_creature_that_takes_the_place_of_another()
    {
        var capi = System.Reflection.DispatchProxy.Create<Vintagestory.API.Client.ICoreClientAPI, World>();
        var world = System.Reflection.DispatchProxy.Create<Vintagestory.API.Client.IClientWorldAccessor, World>();
        List<GridRecipe> recipes = [new(), new()];
        List<Vintagestory.API.Common.Entities.EntityProperties> creatures = [new(), new()];
        ((World)(object)capi).Answers["get_World"] = world;
        var answers = ((World)(object)world).Answers;
        answers["get_GridRecipes"] = recipes;
        answers["get_EntityTypes"] = creatures;
        var ingredients = new System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>> { [new CraftingRecipeIngredient { Code = "game:apple" }] = [] };
        answers["get_FastSearchRecipesByIngredient"] = ingredients;

        var index = new PageIndex(capi, []);
        Assert.True(index.UpToDate);
        recipes[1] = new();
        Assert.False(index.UpToDate);
        index = new PageIndex(capi, []);
        Assert.True(index.UpToDate);
        creatures[0] = new();
        Assert.False(index.UpToDate);
        index = new PageIndex(capi, []);
        Assert.True(index.UpToDate);
        ingredients.RemoveAt(0);
        ingredients.Add(new CraftingRecipeIngredient { Code = "game:pear" }, []);
        Assert.False(index.UpToDate);
    }

    /// <summary>A mod's own class that looks at the item it is asked with, which is the one of the page.</summary>
    class Picky(CollectibleObject collectible) : CollectibleBehaviorSqueezable(collectible)
    {
        public override JsonItemStack[]? GetReturnStacks(ItemSlot slot) => slot.Itemstack?.Id == Apple.Id ? ReturnStacks : null;
    }

    [Theory]
    [InlineData(false, new[] { 0 }, new int[0])]
    [InlineData(true, new[] { 0 }, new[] { 0 })]
    public void Squeezed_items_are_found_from_what_they_give(bool picky, int[] apple, int[] pear)
    {
        var capi = System.Reflection.DispatchProxy.Create<Vintagestory.API.Client.ICoreClientAPI, World>();
        var world = System.Reflection.DispatchProxy.Create<Vintagestory.API.Client.IClientWorldAccessor, World>();
        ((World)(object)capi).Answers["get_World"] = world;
        var loader = System.Reflection.DispatchProxy.Create<IModLoader, World>();
        ((World)(object)loader).Answers["GetModSystem"] = new RecipeRegistrySystem();
        ((World)(object)capi).Answers["get_ModLoader"] = loader;
        var answers = ((World)(object)world).Answers;
        answers["get_GridRecipes"] = new List<GridRecipe>();
        answers["get_EntityTypes"] = new List<Vintagestory.API.Common.Entities.EntityProperties>();
        answers["get_FastSearchRecipesByIngredient"] = new System.Collections.Generic.OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>>();
        var comb = new Item { Code = "game:comb", ItemId = 3 };
        var squeezable = picky ? new Picky(comb) : new CollectibleBehaviorSqueezable(comb);
        squeezable.ReturnStacks = [new JsonItemStack { Code = "game:apple", ResolvedItemstack = new ItemStack(Apple) }];
        comb.CollectibleBehaviors = [squeezable];

        ItemStack[] stacks = [new(comb)];
        var index = new PageIndex(capi, stacks);
        while (!index.Step()) { }
        int[] MadeFrom(Item item) => [.. index.CreatedBy(new ItemStack(item)).Select(s => Array.IndexOf(stacks, s))];
        Assert.Equal(apple, MadeFrom(Apple));
        Assert.Equal(pear, MadeFrom(Pear));
    }
}
