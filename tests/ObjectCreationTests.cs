using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class ObjectCreationTests
{
    static int count;
    class ModBlock : Block { public int Number = ++count; }
    class ModBehavior(Block block) : BlockBehavior(block) { public override void Initialize(JsonObject properties) => count++; }
    class ModItem : Item { public int Number = ++count; }

    static ClassRegistry Registry()
    {
        var registry = new ClassRegistry();
        registry.BlockClassToTypeMapping["Block"] = typeof(Block);
        registry.BlockClassToTypeMapping["BlockChute"] = typeof(BlockChute);
        registry.BlockClassToTypeMapping["Mod"] = typeof(ModBlock);
        registry.ItemClassToTypeMapping["Item"] = typeof(Item);
        registry.ItemClassToTypeMapping["Mod"] = typeof(ModItem);
        registry.blockbehaviorToTypeMapping["Lockable"] = typeof(BlockBehaviorLockable);
        registry.blockbehaviorToTypeMapping["Mod"] = typeof(ModBehavior);
        registry.blockbehaviorToTypeMapping["Both"] = typeof(BlockBehaviorLockable);
        registry.collectibleBehaviorToTypeMapping["Both"] = typeof(ModBehavior);
        return registry;
    }

    [Fact]
    public void Only_objects_made_of_classes_without_shared_state_are_safe()
    {
        var safe = new SafeToCreate(Registry(), AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)));
        Assert.True(safe.Block("Block", []));
        Assert.True(safe.Block("BlockChute", ["Lockable"]));
        Assert.True(safe.Item("Item", []));
        Assert.False(safe.Block("Mod", []));
        Assert.False(safe.Block("Block", ["Lockable", "Mod"]));
        Assert.False(safe.Block("Block", ["Both"]));
        Assert.False(safe.Block("Block", ["Unknown"]));
        Assert.False(safe.Block("Unknown", []));
        Assert.False(safe.Block(null, [null]));
        Assert.False(safe.Item("Mod", []));
    }

    static void Postfix() { }
    static IEnumerable<CodeInstruction> LeavesAll(IEnumerable<CodeInstruction> code) => new CodeMatcher(code).InstructionEnumeration();
    static IEnumerable<CodeInstruction> AddsCall(IEnumerable<CodeInstruction> code) => code.Prepend(CodeInstruction.Call(typeof(ObjectCreationTests), nameof(Postfix)));

    /// <summary>The same instructions, but the errors that are caught are others.</summary>
    static IEnumerable<CodeInstruction> CatchesOther(IEnumerable<CodeInstruction> code)
    {
        foreach (var instruction in code)
        {
            foreach (var block in instruction.blocks) if (block.blockType == ExceptionBlockType.BeginCatchBlock) block.catchType = typeof(InvalidOperationException);
            yield return instruction;
        }
    }

    static int Catches(string text)
    {
        try { return int.Parse(text); }
        catch (FormatException) { return -1; }
    }

    [Fact]
    public void Changing_which_errors_are_caught_is_a_change()
    {
        var other = new Harmony("another-mod-catches");
        var method = AccessTools.Method(typeof(ObjectCreationTests), nameof(Catches));
        try
        {
            other.Patch(method, transpiler: new HarmonyMethod(typeof(ObjectCreationTests), nameof(LeavesAll)));
            Assert.False(SafeToCreate.IsRewritten(method));
            other.Patch(method, transpiler: new HarmonyMethod(typeof(ObjectCreationTests), nameof(CatchesOther)));
            Assert.True(SafeToCreate.IsRewritten(method));
        }
        finally { other.UnpatchAll(other.Id); }
    }

    [Fact]
    public void Classes_and_creators_changed_by_another_mod_are_not_safe()
    {
        var other = new Harmony("another-mod");
        try
        {
            other.Patch(AccessTools.Method(typeof(BlockBehaviorLockable), "Initialize", [typeof(JsonObject)]) is { } own && own.DeclaringType == typeof(BlockBehaviorLockable)
                ? own : AccessTools.Constructor(typeof(BlockBehaviorLockable), [typeof(Block)]), postfix: new HarmonyMethod(typeof(ObjectCreationTests), nameof(Postfix)));
            // The test assembly plays the other mod, so its patches count as someone else's.
            var safe = new SafeToCreate(Registry(), AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)));
            Assert.True(safe.Block("Block", []));
            Assert.False(safe.Block("Block", ["Lockable"]));

            other.Patch(AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)), postfix: new HarmonyMethod(typeof(ObjectCreationTests), nameof(Postfix)));
            safe = new SafeToCreate(Registry(), AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)));
            Assert.False(safe.Block("Block", []));

            // A mod can also rewrite the code itself. Attribute Rendering Library goes through thousands of methods and changes a few.
            foreach (var (rewriter, isSafe) in new[] { (nameof(LeavesAll), true), (nameof(AddsCall), false) })
            {
                other.UnpatchAll("another-mod");
                other.Patch(AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)), transpiler: new HarmonyMethod(typeof(ObjectCreationTests), rewriter));
                safe = new SafeToCreate(Registry(), AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)));
                Assert.Equal(isSafe, safe.Block("Block", []));
            }
        }
        finally { other.UnpatchAll("another-mod"); }
    }

    [Fact]
    public void The_games_code_has_to_be_known_for_every_method_that_is_prepared_for()
    {
        var harmony = new Harmony("mikefix-tests-creation-known");
        try
        {
            ObjectCreationPatch.Apply(harmony);
            var names = Patches.ReplacedBy(harmony.Id).Select(m => m.Name).ToList();
            // These only get their list ready before the game's own code runs, which goes wrong if that code fills it in another way.
            Assert.Contains("RegisterBlock", names);
            Assert.Contains("RegisterItem", names);
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
}
