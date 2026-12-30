using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Pages of items with thousands of uses (a hammer, a shelf) took seconds because the game compares each
/// stack it lists with every one listed before, and for each icon looks through all that are still to come.
/// </summary>
internal static class PageLists
{
    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "addToListUniquely")
            ?? throw new MissingMethodException("CollectibleBehaviorHandbookTextAndExtraInfo.addToListUniquely"),
            prefix: new HarmonyMethod(typeof(PageLists), nameof(AddUniquelyPrefix)));
        var constructor = AccessTools.Constructor(typeof(SlideshowItemstackTextComponent),
            [typeof(ICoreClientAPI), typeof(ItemStack), typeof(List<ItemStack>), typeof(double), typeof(EnumFloat), typeof(string), typeof(Action<ItemStack>)])
            ?? throw new MissingMethodException("SlideshowItemstackTextComponent constructor");
        slideshow = new(constructor);
        harmony.Patch(constructor,
            transpiler: new HarmonyMethod(typeof(PageLists), nameof(SlideshowTranspiler)));
    }

    /// <summary>
    /// What a list contains, by item and the text in its attributes. Stacks that differ in those can only be
    /// equal if one brings its own comparison.
    /// </summary>
    sealed class Contents
    {
        readonly Dictionary<(EnumItemClass, int, int), List<ItemStack>> alike = [];
        public readonly List<ItemStack> OwnRules = [];
        public ItemStack? Last;
        public int Count;

        public bool Describes(List<ItemStack> list) => Count == list.Count && (Count == 0 || ReferenceEquals(Last, list[^1]));

        public void Add(ItemStack stack)
        {
            if (ComparesIdFirst(stack.Collectible.GetType()))
            {
                var key = (stack.Class, stack.Id, Fingerprint(stack));
                if (!alike.TryGetValue(key, out var same)) alike[key] = same = [];
                same.Add(stack);
            }
            else OwnRules.Add(stack);
            Last = stack;
            Count++;
        }

        /// <summary>The listed stacks that could equal this one, other than those with their own rules.</summary>
        public List<ItemStack> Like(ItemStack stack) => alike.GetValueOrDefault((stack.Class, stack.Id, Fingerprint(stack))) ?? [];
    }

    static readonly ConditionalWeakTable<List<ItemStack>, Contents> contents = new();
    static readonly ConditionalWeakTable<Type, object> comparesIdFirst = new();

    static bool ComparesIdFirst(Type type) => (bool)comparesIdFirst.GetValue(type, t => StackIndex.ComparesIdFirst(t, nameof(MikeFixConfig.NarrowHandbookPages)));

    static readonly ConditionalWeakTable<Type, object> comparesAttributesOnly = new();

    /// <summary>Other mods may be there now, or others be ignored.</summary>
    public static void WorldStarts()
    {
        comparesIdFirst.Clear();
        comparesAttributesOnly.Clear();
    }

    /// <summary>True if the game's own code compares stacks of this type, by nothing but their item and attributes.</summary>
    static bool ComparesAttributesOnly(Type type) => (bool)comparesAttributesOnly.GetValue(type, t =>
        t.GetMethod(nameof(CollectibleObject.Equals), [typeof(ItemStack), typeof(ItemStack), typeof(string[])])?.DeclaringType == typeof(CollectibleObject)
        && !HandbookPatch.IsPatched(nameof(MikeFixConfig.NarrowHandbookPages), AccessTools.Method(typeof(TreeAttribute), nameof(TreeAttribute.Equals), [typeof(IWorldAccessor), typeof(IAttribute), typeof(string), typeof(string[])])));

    /// <summary>
    /// The same for all stacks of an item that the game may consider equal. Furniture mods have one block with
    /// hundreds of variants, told apart by the wood or cloth in their attributes. Containers all get the same,
    /// since comparing one has a side effect: it unpacks the contents.
    /// </summary>
    static int Fingerprint(ItemStack stack) =>
        ComparesAttributesOnly(stack.Collectible.GetType()) && TryHash((TreeAttribute)stack.Attributes, out int hash) ? hash : 0;

    /// <summary>
    /// Names of attributes and the text in them, in any order. Other values only count by name: the game takes
    /// some numbers of different types, or that differ a little, for equal. False if there is a stack inside,
    /// which may be a container.
    /// </summary>
    static bool TryHash(TreeAttribute tree, out int hash)
    {
        hash = 0;
        foreach (var (name, value) in tree)
        {
            if (GlobalConstants.IgnoredStackAttributes.Contains(name)) continue; // on every level, as in the game
            int content = 0;
            if (value is ItemstackAttribute || (value is TreeAttribute inner && !TryHash(inner, out content))) return false;
            if (value is not TreeAttribute && value?.GetValue() is string text) content = text.GetHashCode();
            hash += HashCode.Combine(name, content);
        }
        return true;
    }

    static bool AddUniquelyPrefix(ICoreClientAPI capi, List<ItemStack> list, ItemStack entry)
    {
        if (!MF.Config.NarrowHandbookPages || entry?.Collectible == null) return true;
        if (!contents.TryGetValue(list, out var known) || !known.Describes(list))
        {
            if (list.Any(s => s?.Collectible == null)) return true;
            known = new Contents();
            foreach (var stack in list) known.Add(stack);
            contents.AddOrUpdate(list, known);
        }
        bool Equal(ItemStack s) => s.Equals(capi.World, entry, GlobalConstants.IgnoredStackAttributes);
        if (known.Like(entry).Any(Equal) || known.OwnRules.Any(Equal)) return false;
        list.Add(entry);
        known.Add(entry);
        return false;
    }

    static IEnumerable<CodeInstruction> SlideshowTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var code = instructions.ToList();
        var args = original.GetParameters().Select((p, i) => (p.Name, Index: i + 1)).ToDictionary(p => p.Name!, p => p.Index);
        var enumerate = AccessTools.Method(typeof(List<ItemStack>), nameof(List<ItemStack>.GetEnumerator));
        var loops = Enumerable.Range(1, code.Count - 1).Where(i => code[i].Calls(enumerate) && code[i - 1].IsLdarg(args["allstacks"])).ToList();
        if (loops.Count != 1) throw new InvalidOperationException($"expected one loop over the other stacks, found {loops.Count}");
        code.InsertRange(loops[0], [CodeInstruction.LoadArgument(args["itemstackgroup"]), CodeInstruction.LoadArgument(args["groupByCode"]),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(PageLists), nameof(CouldBelong)))]);
        return code;
    }

    static Rewriters? slideshow;
    static readonly ConditionalWeakTable<CollectibleObject, object> isDuplicate = new();

    /// <summary>
    /// The code each stack of a list is grouped by. Some mods work theirs out from the stack's attributes,
    /// which took most of the time on pages that list thousands of variants of one block.
    /// </summary>
    static readonly ConditionalWeakTable<List<ItemStack>, Dictionary<ItemStack, AssetLocation?>> groupingCodes = new();

    static bool IsDuplicate(CollectibleObject collectible) =>
        (bool)isDuplicate.GetValue(collectible, c => c.Attributes?["handbook"]?["isDuplicate"].AsBool() == true);

    /// <summary>The stacks that belong to the same icon as the first one. The game checks them again.</summary>
    static List<ItemStack> CouldBelong(List<ItemStack> all, ItemStack first, string? groupByCode)
    {
        if (!MF.Config.NarrowHandbookPages || all.Count < 8 || slideshow?.Any(nameof(MikeFixConfig.NarrowHandbookPages)) == true) return all;
        var groups = first.Collectible.Attributes?["handbook"]?[groupByCode ?? "groupBy"]?.AsArray<string>();
        if (groups == null) return all;
        var wanted = new (AssetLocation Code, string Beginning)[groups.Length];
        for (int i = 0; i < groups.Length; i++)
        {
            var group = first.Collectible.GetCollectibleInterface<IHandbookGrouping>()?.GetWildcardForHandbookGrouping(groups[i], first) ?? groups[i];
            var code = group.Contains(':') ? new AssetLocation(group) : new AssetLocation(first.Collectible.Code.Domain, group);
            int star = code.Path.IndexOf('*');
            wanted[i] = (code, code.Path.StartsWith('@') ? "" : star < 0 ? code.Path : code.Path[..star]);
        }
        var codes = groupingCodes.GetValue(all, _ => new(ReferenceEqualityComparer.Instance));
        var some = new List<ItemStack>();
        foreach (var stack in all)
        {
            if (stack?.Collectible == null) return all;
            if (IsDuplicate(stack.Collectible))
            {
                some.Add(stack);
                continue;
            }
            if (!codes.TryGetValue(stack, out var code))
                codes[stack] = code = stack.Collectible.GetCollectibleInterface<IHandbookGrouping>()?.GetCodeForHandbookGrouping(stack) ?? stack.Collectible.Code;
            if (code == null) continue;
            foreach (var (group, beginning) in wanted)
            {
                if (!code.Path.StartsWith(beginning, StringComparison.OrdinalIgnoreCase) || !WildcardUtil.Match(group, code)) continue;
                some.Add(stack);
                break;
            }
        }
        return some;
    }
}
