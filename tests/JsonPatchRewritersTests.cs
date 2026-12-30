using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

/// <summary>SpeedUpJsonPatches writes the changed files itself, in place of the last loop. Only a mod that changes this loop or what follows needs the game's own.</summary>
[Collection("config")]
public class JsonPatchRewritersTests
{
    static readonly MethodInfo contains = AccessTools.Method(typeof(HashSet<string>), nameof(HashSet<string>.Contains), [typeof(string)]);
    static readonly MethodInfo loop = AccessTools.Method(typeof(List<AssetLocation>), nameof(List<AssetLocation>.GetEnumerator));

    static bool ContainsOrAlias(HashSet<string> ids, string id) => ids.Contains(id);
    static List<AssetLocation>.Enumerator Other(List<AssetLocation> files) => files.GetEnumerator();
    static void More() { }

    /// <summary>As OverhaulLib does it: mods also count under their old names.</summary>
    static IEnumerable<CodeInstruction> Before(IEnumerable<CodeInstruction> code) =>
        code.Select(i => i.Calls(contains) ? new CodeInstruction(OpCodes.Call, ((System.Func<HashSet<string>, string, bool>)ContainsOrAlias).Method) { labels = i.labels, blocks = i.blocks } : i);

    static IEnumerable<CodeInstruction> LongerBefore(IEnumerable<CodeInstruction> code) => code.Prepend(new CodeInstruction(OpCodes.Call, ((System.Action)More).Method));

    static IEnumerable<CodeInstruction> Loop(IEnumerable<CodeInstruction> code) =>
        code.Select(i => i.Calls(loop) ? new CodeInstruction(OpCodes.Call, ((System.Func<List<AssetLocation>, List<AssetLocation>.Enumerator>)Other).Method) { labels = i.labels, blocks = i.blocks } : i);

    static IEnumerable<CodeInstruction> InLoop(IEnumerable<CodeInstruction> code)
    {
        foreach (var i in code)
        {
            yield return i;
            if (i.operand is MethodInfo { Name: "set_IsPatched" }) yield return new CodeInstruction(OpCodes.Call, ((System.Action)More).Method);
        }
    }

    static IEnumerable<CodeInstruction> AtTheEnd(IEnumerable<CodeInstruction> code) =>
        code.SelectMany(i => i.opcode == OpCodes.Ret ? new[] { new CodeInstruction(OpCodes.Call, ((System.Action)More).Method) { labels = i.labels }, new CodeInstruction(OpCodes.Ret) } : [i]);

    static IEnumerable<CodeInstruction> Fails(IEnumerable<CodeInstruction> code) => throw new InvalidOperationException();

    [Theory]
    [InlineData(nameof(Before), true)]
    [InlineData(nameof(LongerBefore), true)]
    [InlineData(nameof(Loop), false)]
    [InlineData(nameof(InLoop), false)]
    [InlineData(nameof(AtTheEnd), false)]
    public void Only_changes_from_the_last_loop_on_are_in_the_way(string transpiler, bool leavesIt)
    {
        var method = AccessTools.Method(typeof(JsonPatchRewritersTests), transpiler);
        var (before, after) = Rewriters.BeforeAndAfter(method, AccessTools.Method(typeof(ModJsonPatchLoader), nameof(ModJsonPatchLoader.ApplyPatches)));
        Assert.False(before.Count == after.Count && before.Zip(after).All(p => SafeToCreate.Same(p.First, p.Second)), "the transpiler of this test changes nothing");
        Assert.Equal(leavesIt, JsonPatchPatch.LeavesLastLoop(method));
    }

    /// <summary>What can't be looked into is in the way, also if the feature says when a change is harmless.</summary>
    [Fact]
    public void A_transpiler_that_fails_here_is_in_the_way()
    {
        var target = AccessTools.Method(typeof(JsonPatchRewritersTests), nameof(More));
        var harmony = new Harmony("mikefix-tests-elsewhere");
        Assert.Throws<TargetInvocationException>(() => JsonPatchPatch.LeavesLastLoop(AccessTools.Method(typeof(JsonPatchRewritersTests), nameof(Fails))));
        harmony.Patch(target, transpiler: new HarmonyMethod(typeof(JsonPatchRewritersTests), nameof(LongerBefore)));
        try
        {
            Assert.True(new Rewriters(target, _ => throw new InvalidOperationException()).Any("SpeedUpJsonPatches"));
            Assert.True(new Rewriters(target, _ => false).Any("SpeedUpJsonPatches"));
            Assert.False(new Rewriters(target, _ => true).Any("SpeedUpJsonPatches"));
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
}
