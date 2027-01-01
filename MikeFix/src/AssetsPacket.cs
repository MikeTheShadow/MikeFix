using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// The server describes every block, item and recipe in one packet, on one thread and with a pause after every
/// thousand. The client can't start loading before it has that packet. Here the parts are made on all cores first;
/// the game then puts them together in its own order.
/// </summary>
internal static class AssetsPacketPatch
{
    const int PerTask = 256, RecipesPerTask = 2048;

    static readonly MethodInfo blockPacket = AccessTools.Method(typeof(BlockTypeNet), nameof(BlockTypeNet.GetBlockTypePacket), [typeof(Block), typeof(IClassRegistryAPI), typeof(FastMemoryStream)]);
    static readonly MethodInfo itemPacket = AccessTools.Method(typeof(ItemTypeNet), nameof(ItemTypeNet.GetItemTypePacket), [typeof(Item), typeof(IClassRegistryAPI), typeof(FastMemoryStream)]);
    static readonly MethodInfo sleep = AccessTools.Method(typeof(Thread), nameof(Thread.Sleep), [typeof(int)]);

    static readonly MethodInfo writeRecipes = AccessTools.Method(typeof(RecipeRegistryGeneric<GridRecipe>), nameof(RecipeRegistryGeneric<GridRecipe>.ToBytes), [typeof(IWorldAccessor), typeof(byte[]).MakeByRefType(), typeof(int).MakeByRefType(), typeof(FastMemoryStream)]);
    static readonly MethodInfo recipesPacket = AccessTools.Method(typeof(ServerMain), "RecipesToPacket");
    static readonly RecipesToPacket makeRecipes = AccessTools.MethodDelegate<RecipesToPacket>(recipesPacket);
    delegate Packet_Recipes RecipesToPacket(CustomRegistryBase recipes, string code, ServerMain world, FastMemoryStream stream);

    /// <summary>Only set on the thread that builds the packet, while it does.</summary>
    [ThreadStatic] static Dictionary<object, object>? ready;

    public static void Apply(Harmony harmony) => harmony.Patch(AccessTools.Method(typeof(ServerMain), "BuildServerAssetsPacket"),
        prefix: new HarmonyMethod(typeof(AssetsPacketPatch), nameof(Prefix)),
        transpiler: new HarmonyMethod(typeof(AssetsPacketPatch), nameof(Transpiler)),
        finalizer: new HarmonyMethod(typeof(AssetsPacketPatch), nameof(Finalizer)));

    static void Prefix(ServerMain __instance)
    {
        ready = null;
        if (!MF.Config.SpeedUpAssetsPacket) return;
        var registry = ((ICoreAPI)__instance.Api).ClassRegistry;
        object[] things = [.. __instance.Blocks.Where(b => b != null), .. __instance.Items.Where(i => i?.Code != null)];
        var packets = new object?[things.Length];
        int thingTasks = (things.Length + PerTask - 1) / PerTask;

        var grid = __instance.customRegistries.FirstOrDefault(r => r.Value is RecipeRegistryGeneric<GridRecipe>);
        StepAside.NotePatched(nameof(MikeFixConfig.SpeedUpAssetsPacket), writeRecipes);
        var recipes = grid.Value is RecipeRegistryGeneric<GridRecipe> registered && Harmony.GetPatchInfo(writeRecipes) == null ? registered.Recipes : [];
        var parts = new byte[]?[(recipes.Count + RecipesPerTask - 1) / RecipesPerTask];

        Threads.For(thingTasks + parts.Length, task =>
        {
            using var stream = new FastMemoryStream();
            if (task >= thingTasks)
            {
                int part = task - thingTasks;
                try { parts[part] = Write(recipes, part * RecipesPerTask, Math.Min(recipes.Count, (part + 1) * RecipesPerTask), stream); }
                catch (Exception) { } // the game runs into the same exception and reports it
                return;
            }
            for (int i = task * PerTask; i < Math.Min(things.Length, (task + 1) * PerTask); i++)
            {
                try
                {
                    packets[i] = things[i] is Block block ? BlockTypeNet.GetBlockTypePacket(block, registry, stream) : ItemTypeNet.GetItemTypePacket((Item)things[i], registry, stream);
                }
                catch (Exception) { stream.Reset(); } // as above
            }
        });

        Packet_Recipes? gridPacket = null;
        if (parts.Length > 0 && parts.All(p => p != null))
        {
            gridPacket = new Packet_Recipes { Code = grid.Key, Data = Join(parts!), Quantity = recipes.Count };
            ((RecipeRegistryGeneric<GridRecipe>)grid.Value!).FreeRAMServer();
        }
        var made = new Dictionary<object, object>(things.Length, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < things.Length; i++) if (packets[i] != null) made[things[i]] = packets[i]!;
        if (gridPacket != null) made[grid.Value!] = gridPacket;
        ready = made;
    }

    /// <summary>The same bytes as RecipeRegistryGeneric.ToBytes: one recipe after the other, with nothing in between.</summary>
    internal static byte[] Write(List<GridRecipe> recipes, int from, int to, FastMemoryStream stream)
    {
        stream.Reset();
        var writer = new BinaryWriter(stream);
        for (int i = from; i < to; i++) recipes[i].ToBytes(writer);
        return stream.ToArray();
    }

    internal static byte[] Join(byte[][] parts)
    {
        var all = GC.AllocateUninitializedArray<byte>(parts.Sum(p => p.Length));
        int at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(all, at);
            at += part.Length;
        }
        return all;
    }

    static void Finalizer() => ready = null;

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int blocks = 0, items = 0, recipes = 0;
        foreach (var ins in instructions)
        {
            if (ins.Calls(blockPacket)) { blocks++; ins.operand = AccessTools.Method(typeof(AssetsPacketPatch), nameof(BlockPacket)); }
            else if (ins.Calls(itemPacket)) { items++; ins.operand = AccessTools.Method(typeof(AssetsPacketPatch), nameof(ItemPacket)); }
            else if (ins.Calls(recipesPacket)) { recipes++; ins.operand = AccessTools.Method(typeof(AssetsPacketPatch), nameof(RecipesPacket)); }
            else if (ins.Calls(sleep)) ins.operand = AccessTools.Method(typeof(AssetsPacketPatch), nameof(Pause));
            yield return ins;
        }
        if (blocks != 1 || items != 1 || recipes != 1) throw new InvalidOperationException("BuildServerAssetsPacket looks different");
    }

    static Packet_BlockType BlockPacket(Block block, IClassRegistryAPI registry, FastMemoryStream stream) =>
        block != null && ready?.GetValueOrDefault(block) is Packet_BlockType packet ? packet : BlockTypeNet.GetBlockTypePacket(block, registry, stream);

    static Packet_ItemType ItemPacket(Item item, IClassRegistryAPI registry, FastMemoryStream stream) =>
        ready?.GetValueOrDefault(item) is Packet_ItemType packet ? packet : ItemTypeNet.GetItemTypePacket(item, registry, stream);

    static Packet_Recipes RecipesPacket(CustomRegistryBase recipes, string code, ServerMain world, FastMemoryStream stream) =>
        ready?.GetValueOrDefault(recipes) is Packet_Recipes packet ? packet : makeRecipes(recipes, code, world, stream);

    static void Pause(int milliseconds)
    {
        if (ready == null) Thread.Sleep(milliseconds);
    }
}
