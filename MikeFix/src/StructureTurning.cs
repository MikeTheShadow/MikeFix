using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.ServerMods;

namespace MikeFix;

/// <summary>
/// The first time a structure is considered for a place, the game turns it to all four directions. For every block of it, it
/// looks up the block by its name, puts together the name of the turned one, and looks that up too, although a structure is made
/// of a few kinds of blocks. Here, each kind is looked up once per structure.
/// </summary>
internal static class StructureTurningPatch
{
    sealed class Memory
    {
        // By identity: the texts needn't be compared, and a structure uses the same object for the same block.
        public readonly Dictionary<AssetLocation, Block?> Blocks = new(ReferenceEqualityComparer.Instance);
        public readonly Dictionary<(Block, int), AssetLocation?> Turned = [];
        public int Depth;
    }

    [ThreadStatic] static Memory? memory;

    static readonly MethodInfo fromWorld = AccessTools.Method(typeof(IWorldAccessor), nameof(IWorldAccessor.GetBlock), [typeof(AssetLocation)]);
    static readonly MethodInfo fromBlocks = AccessTools.Method(typeof(IBlockAccessor), nameof(IBlockAccessor.GetBlock), [typeof(AssetLocation)]);
    static readonly MethodInfo turnedCode = AccessTools.Method(typeof(Block), nameof(Block.GetRotatedBlockCode), [typeof(int)]);

    public static IEnumerable<MethodBase> Targets =>
    [
        AccessTools.Method(typeof(BlockSchematic), nameof(BlockSchematic.TransformWhilePacked)),
        AccessTools.Method(typeof(BlockSchematic), nameof(BlockSchematic.LoadMetaInformationAndValidate)),
        AccessTools.Method(typeof(BlockSchematicStructure), nameof(BlockSchematicStructure.Init)),
    ];

    static readonly GameMethod code = new(nameof(MikeFixConfig.RememberStructureBlocks), 
    [
        .. Targets, turnedCode,
        AccessTools.Method(typeof(GameMain), nameof(GameMain.GetBlock), [typeof(AssetLocation)]),
        AccessTools.Method(typeof(BlockAccessorBase), nameof(BlockAccessorBase.GetBlock), [typeof(AssetLocation)]),
    ]);

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Mine(string name) => new(typeof(StructureTurningPatch), name);
        foreach (var target in Targets) harmony.Patch(target, prefix: Mine(nameof(Begin)), transpiler: Mine(nameof(Change)), finalizer: Mine(nameof(End)));
    }

    static void Begin(out bool __state)
    {
        __state = MF.Config.RememberStructureBlocks && code.IsUnchanged;
        if (__state) (memory ??= new()).Depth++;
    }

    /// <summary>Nothing is remembered from one structure to the next, or from one world to another.</summary>
    static void End(bool __state)
    {
        if (!__state || memory is not { } m || --m.Depth > 0) return;
        m.Blocks.Clear();
        m.Turned.Clear();
    }

    static Block? FromWorld(IWorldAccessor world, AssetLocation? code)
    {
        if (code is null || memory is not { Depth: > 0 } m) return world.GetBlock(code);
        if (!m.Blocks.TryGetValue(code, out var block)) m.Blocks[code] = block = world.GetBlock(code);
        return block;
    }

    static Block? FromBlocks(IBlockAccessor blocks, AssetLocation? code)
    {
        if (code is null || memory is not { Depth: > 0 } m) return blocks.GetBlock(code);
        if (!m.Blocks.TryGetValue(code, out var block)) m.Blocks[code] = block = blocks.GetBlock(code);
        return block;
    }

    static AssetLocation? Turned(Block block, int angle)
    {
        if (memory is not { Depth: > 0 } m) return block.GetRotatedBlockCode(angle);
        if (!m.Turned.TryGetValue((block, angle), out var code)) m.Turned[(block, angle)] = code = block.GetRotatedBlockCode(angle);
        return code;
    }

    static IEnumerable<CodeInstruction> Change(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            string? instead = instruction.Calls(fromWorld) ? nameof(FromWorld) : instruction.Calls(fromBlocks) ? nameof(FromBlocks)
                : instruction.Calls(turnedCode) ? nameof(Turned) : null;
            if (instead == null) yield return instruction;
            else yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, AccessTools.Method(typeof(StructureTurningPatch), instead)).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
        }
    }
}
