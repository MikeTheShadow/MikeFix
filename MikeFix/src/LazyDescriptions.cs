using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Most of the time the handbook takes to load goes into writing the description of every stack, which only
/// its text search uses. While the list loads, pages get their name only; the rest is filled in afterwards.
/// </summary>
internal static class LazyDescriptions
{
    [ThreadStatic] static List<GuiHandbookItemStackPage>? waiting;

    public static void Apply(Harmony harmony)
    {
        var page = AccessTools.Constructor(typeof(GuiHandbookItemStackPage), [typeof(ICoreClientAPI), typeof(ItemStack)])
            ?? throw new MissingMethodException("GuiHandbookItemStackPage constructor");
        harmony.Patch(page, postfix: new HarmonyMethod(typeof(LazyDescriptions), nameof(CreatedPostfix)),
            transpiler: new HarmonyMethod(typeof(LazyDescriptions), nameof(Transpiler)));
    }

    /// <summary>From here until End(), pages made on this thread get no description. Returns those pages.</summary>
    public static List<GuiHandbookItemStackPage> Begin() => waiting = [];

    public static void End() => waiting = null;

    /// <summary>Gives the pages the text they would have had from the start.</summary>
    public static void Fill(List<GuiHandbookItemStackPage> pages, ICoreClientAPI api, Func<bool> stop)
    {
        int failed = 0;
        foreach (var page in pages)
        {
            if (stop()) return;
            try
            {
                var name = page.Stack.GetName();
                var nameOnly = (name + " ").ToSearchFriendly();
                var text = (name + " " + page.Stack.GetDescription(api.World, page.dummySlot)).ToSearchFriendly();
                var now = page.TextCacheAll ?? "";
                page.TextCacheAll = now.StartsWith(nameOnly, StringComparison.Ordinal) ? text + now[nameOnly.Length..] : text + " " + now;
            }
            catch (Exception e)
            {
                if (failed++ == 0) api.Logger.Warning("[mikefix] Handbook search only knows {0} by name, its description failed: {1}", page.Stack?.Collectible?.Code, e);
            }
        }
        if (failed > 1) api.Logger.Warning("[mikefix] {0} handbook descriptions failed", failed);
    }

    static void CreatedPostfix(GuiHandbookItemStackPage __instance) => waiting?.Add(__instance);

    static string DescribeNowOrLater(ItemStack stack, IWorldAccessor world, ItemSlot slot, bool debug) =>
        waiting != null ? "" : stack.GetDescription(world, slot, debug);

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var describe = AccessTools.Method(typeof(ItemStack), nameof(ItemStack.GetDescription));
        var calls = code.Where(c => c.Calls(describe)).ToList();
        if (calls.Count != 1) throw new InvalidOperationException($"expected one description per page, found {calls.Count}");
        calls[0].opcode = OpCodes.Call;
        calls[0].operand = AccessTools.Method(typeof(LazyDescriptions), nameof(DescribeNowOrLater));
        return code;
    }
}
