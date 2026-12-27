using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>
/// Says which blocks and items can be created on any thread. None of the game's own classes and behaviors touches
/// anything shared in its constructor or Initialize; a mod's class is read by <see cref="SharedState"/> to find
/// out. Objects with any other class, or one that a mod has patched there, are created one after the other, and
/// so are blocks with crop behaviors.
/// </summary>
internal sealed class SafeToCreate
{
    internal static readonly HashSet<Assembly> Game = [typeof(Block).Assembly, typeof(BlockBehaviorDisplay).Assembly, typeof(BlockType).Assembly];

    readonly HashSet<Type> changed = [];
    readonly ConcurrentDictionary<Type, bool> known = new();
    readonly IReadOnlyDictionary<string, Type> blocks, items, blockBehaviors, behaviors;
    readonly bool nothing;
    readonly SharedState shared = new(method => Harmony.GetPatchInfo(method) is { } info && (info.Transpilers.Any(Foreign) || AddsCode(method)));

    /// <summary>How many objects each unsafe class or behavior has kept on one thread.</summary>
    readonly ConcurrentDictionary<string, int> kept = new();

    readonly ConcurrentDictionary<Type, string> reasons = new();

    public string Kept() => string.Join(", ", kept.OrderByDescending(k => k.Value).Take(40).Select(k => $"{k.Key} {k.Value} ({Reason(k.Key)})"));

    string Reason(string code)
    {
        foreach (var types in new[] { blocks, items, blockBehaviors, behaviors })
        {
            if (types.TryGetValue(code, out var type) && reasons.TryGetValue(type, out var why)) return why;
        }
        return "patched or unknown";
    }

    bool Keep(string? name)
    {
        kept.AddOrUpdate(name ?? "(none)", 1, (_, n) => n + 1);
        return false;
    }

    /// <param name="creators">The game's methods that create the objects. If a mod adds code to one, nothing is safe.</param>
    public SafeToCreate(ClassRegistry registry, params MethodBase[] creators)
    {
        blocks = registry.BlockClassToTypeMapping;
        items = registry.ItemClassToTypeMapping;
        blockBehaviors = registry.blockbehaviorToTypeMapping;
        behaviors = registry.collectibleBehaviorToTypeMapping;
        nothing = creators.Any(c => c == null || AddsCode(c));
        foreach (var creator in creators) if (creator != null && AddsCode(creator)) StepAside.NotePatched(nameof(MikeFixConfig.CreateInParallel), creator);
        foreach (var method in Harmony.GetAllPatchedMethods())
        {
            if (method.DeclaringType != null && (method.IsConstructor || method.Name == nameof(CollectibleBehavior.Initialize)) && AddsCode(method))
            {
                changed.Add(method.DeclaringType);
                if (Game.Contains(method.DeclaringType.Assembly) && (typeof(CollectibleObject).IsAssignableFrom(method.DeclaringType) || typeof(CollectibleBehavior).IsAssignableFrom(method.DeclaringType)))
                    StepAside.NotePatched(nameof(MikeFixConfig.CreateInParallel), method, " for some blocks and items");
            }
        }
    }

    static bool Foreign(Patch patch) => patch.PatchMethod.DeclaringType?.Assembly != typeof(SafeToCreate).Assembly;

    static bool AddsCode(MethodBase method) => Harmony.GetPatchInfo(method) is { } info
        && (info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Any(Foreign) || info.Transpilers.Any(Foreign) && IsRewritten(method));

    /// <summary>
    /// Whether the patches that may rewrite a method have really changed it. Attribute Rendering Library goes through every method that
    /// uses the attributes of a block, also the one that creates blocks, but changes only a few.
    /// </summary>
    internal static bool IsRewritten(MethodBase method)
    {
        try
        {
            var (before, after) = (PatchProcessor.GetOriginalInstructions(method), PatchProcessor.GetCurrentInstructions(method));
            return before.Count != after.Count || !before.Zip(after).All(pair => Same(pair.First, pair.Second));
        }
        catch (Exception) { return true; } // can't tell
    }

    internal static bool Same(CodeInstruction a, CodeInstruction b) => a.opcode == b.opcode && a.labels.SequenceEqual(b.labels) && a.blocks.Select(x => (x.blockType, x.catchType)).SequenceEqual(b.blocks.Select(x => (x.blockType, x.catchType)))
        && (a.operand, b.operand) switch
        {
            (LocalBuilder x, LocalBuilder y) => x.LocalIndex == y.LocalIndex && x.LocalType == y.LocalType,
            (Label[] x, Label[] y) => x.SequenceEqual(y),
            var (x, y) => Equals(x, y),
        };

    public bool Block(string? blockClass, IEnumerable<string?> behaviorCodes) => Safe(blocks, blockClass, behaviorCodes);
    public bool Item(string? itemClass, IEnumerable<string?> behaviorCodes) => Safe(items, itemClass, behaviorCodes);

    bool Safe(IReadOnlyDictionary<string, Type> types, string? code, IEnumerable<string?> behaviorCodes)
    {
        if (nothing) return Keep("(creation patched)");
        bool all = Class(types, code) || Keep(code);
        foreach (var behavior in behaviorCodes) if (!Behavior(behavior)) all = Keep(behavior);
        return all;
    }

    bool Class(IReadOnlyDictionary<string, Type> types, string? code) => code != null && types.TryGetValue(code, out var type) && Type(type);

    bool Behavior(string? code)
    {
        if (code == null) return false;
        bool known = false;
        if (blockBehaviors.TryGetValue(code, out var type)) { if (!Type(type)) return false; known = true; }
        if (behaviors.TryGetValue(code, out type)) { if (!Type(type)) return false; known = true; }
        return known;
    }

    bool Type(Type type) => known.GetOrAdd(type, t =>
    {
        bool ofGame = true;
        for (var c = t; c != null && c != typeof(object); c = c.BaseType)
        {
            if (changed.Contains(c)) return false;
            ofGame &= Game.Contains(c.Assembly);
        }
        if (ofGame) return true;
        lock (shared)
        {
            if (shared.Untouched(t)) return true;
            reasons[t] = shared.Why;
            return false;
        }
    });
}

/// <summary>
/// The server creates its blocks and items, tens of thousands, on one thread, and so does the client from what
/// the server sends. Here those that are <see cref="SafeToCreate"/> are created on all cores. Registering them,
/// which gives them their number, stays in the game's order.
/// </summary>
internal static class ObjectCreationPatch
{
    public const string Name = "block and item creation";
    static readonly MethodInfo createBlock = AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock));
    static readonly MethodInfo createItem = AccessTools.Method(typeof(ItemType), nameof(ItemType.CreateItem));
    static readonly MethodInfo readBlock = AccessTools.Method(typeof(BlockTypeNet), nameof(BlockTypeNet.ReadBlockTypePacket));
    static readonly MethodInfo readItem = AccessTools.Method(typeof(ItemTypeNet), nameof(ItemTypeNet.ReadItemTypePacket));

    static readonly ConcurrentDictionary<BlockType, Block> readyBlocks =
        new(Environment.ProcessorCount * 2, 131072, ReferenceEqualityComparer.Instance);
    static readonly ConcurrentDictionary<ItemType, Item> readyItems =
        new(Environment.ProcessorCount * 2, 32768, ReferenceEqualityComparer.Instance);
    [ThreadStatic] static bool preparing;
    static readonly AccessTools.FieldRef<ClientSystemStartup, ClientMain> gameOf = AccessTools.FieldRefAccess<ClientSystemStartup, ClientMain>("game");
    static readonly AccessTools.FieldRef<ClientSystemStartup, Packet_ServerAssets> assetsOf = AccessTools.FieldRefAccess<ClientSystemStartup, Packet_ServerAssets>("pkt_srvrassets");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(createBlock, prefix: Mine(nameof(CreateBlockPrefix)));
        harmony.Patch(createItem, prefix: Mine(nameof(CreateItemPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "LoadBlocks"), prefix: Mine(nameof(LoadBlocksPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "LoadItems"), prefix: Mine(nameof(LoadItemsPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ServerMain), nameof(ServerMain.RegisterBlock)), prefix: Mine(nameof(RegisterBlockPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ServerMain), "RegisterItem", [typeof(Item)]), prefix: Mine(nameof(RegisterItemPrefix)), finalizer: Mine(nameof(RegisterItemFinalizer)));
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "PopulateBlocks"), prefix: Mine(nameof(PopulateBlocksPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "PopulateItems"), prefix: Mine(nameof(PopulateItemsPrefix)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(ObjectCreationPatch), name);

    // Server ---------------------------------------------------------------------------------------

    /// <summary>Type loading asks for this as well, also when the game creates them in a way that isn't known: then it mustn't be done by several threads.</summary>
    public static SafeToCreate? ForServer(ICoreServerAPI api) =>
        MF.Config.CreateInParallel && Patches.IsOn(Name) && api.World is ServerMain ? new SafeToCreate(ServerMain.ClassRegistry, createBlock, createItem) : null;

    /// <summary>Called on a loading thread as soon as a variant has been read.</summary>
    public static void Prepare(RegistryObjectType? type, ICoreServerAPI api, SafeToCreate safe)
    {
        preparing = true;
        try
        {
            if (type is BlockType block)
            {
                if (block.CropProps?.Behaviors is not { Length: > 0 } && safe.Block(block.Class, Names(block))) readyBlocks[block] = block.CreateBlock(api);
            }
            else if (type is ItemType item && safe.Item(item.Class, Names(item))) readyItems[item] = item.CreateItem(api);
        }
        catch (Exception) { } // the game runs into the same exception when it creates the object, and reports it
        finally { preparing = false; }
    }

    /// <summary>
    /// Types without VariantGroups bypass GatherVariantsAndPopulate and were never prepared during gathering
    /// (notably Attribute Rendering Library blocks). Create all remaining safe ones in parallel before registration.
    /// </summary>
    static void LoadBlocksPrefix(ModRegistryObjectTypeLoader __instance, List<RegistryObjectType>[] variantLists, ICoreServerAPI ___api)
    {
        if (!MF.Config.CreateInParallel || variantLists == null) return;
        var safe = TypeLoadingPatch.SafeFor(__instance, ___api);
        if (safe == null) return;
        var todo = new List<BlockType>();
        foreach (var list in variantLists)
        {
            if (list == null) continue;
            foreach (var t in list)
            {
                if (t is BlockType bt && !readyBlocks.ContainsKey(bt) && bt.CropProps?.Behaviors is not { Length: > 0 } && safe.Block(bt.Class, Names(bt)))
                    todo.Add(bt);
            }
        }
        if (todo.Count <= 1) return;
        const int perTask = 32;
        Threads.For((todo.Count + perTask - 1) / perTask, task =>
        {
            preparing = true;
            try
            {
                for (int i = task * perTask; i < Math.Min(todo.Count, (task + 1) * perTask); i++)
                {
                    try { readyBlocks[todo[i]] = todo[i].CreateBlock(___api); }
                    catch (Exception) { }
                }
            }
            finally { preparing = false; }
        });
    }

    static void LoadItemsPrefix(ModRegistryObjectTypeLoader __instance, List<RegistryObjectType>[] variantLists, ICoreServerAPI ___api)
    {
        if (!MF.Config.CreateInParallel || variantLists == null) return;
        var safe = TypeLoadingPatch.SafeFor(__instance, ___api);
        if (safe == null) return;
        var todo = new List<ItemType>();
        foreach (var list in variantLists)
        {
            if (list == null) continue;
            foreach (var t in list)
            {
                if (t is ItemType it && !readyItems.ContainsKey(it) && safe.Item(it.Class, Names(it)))
                    todo.Add(it);
            }
        }
        if (todo.Count <= 1) return;
        const int perTask = 32;
        Threads.For((todo.Count + perTask - 1) / perTask, task =>
        {
            preparing = true;
            try
            {
                for (int i = task * perTask; i < Math.Min(todo.Count, (task + 1) * perTask); i++)
                {
                    try { readyItems[todo[i]] = todo[i].CreateItem(___api); }
                    catch (Exception) { }
                }
            }
            finally { preparing = false; }
        });
    }

    /// <summary>Normally there is nothing left once the game has registered everything.</summary>
    public static void Forget()
    {
        readyBlocks.Clear();
        readyItems.Clear();
    }

    static IEnumerable<string?> Names(CollectibleType type) => (type.Behaviors ?? []).Select(b => b?.name);

    static bool CreateBlockPrefix(BlockType __instance, ref Block __result)
    {
        if (preparing || !readyBlocks.TryRemove(__instance, out var block)) return true;
        __result = block;
        return false;
    }

    static bool CreateItemPrefix(ItemType __instance, ref Item __result)
    {
        if (preparing || !readyItems.TryRemove(__instance, out var item)) return true;
        __result = item;
        return false;
    }

    /// <summary>For each new number the game first creates an "unknown" block, only to replace it at once.</summary>
    static void RegisterBlockPrefix(ServerMain __instance, Block block, int ___nextFreeBlockId)
    {
        if (!MF.Config.CreateInParallel || __instance.Blocks is not BlockList blocks || blocks.Count != ___nextFreeBlockId) return;
        if (string.IsNullOrEmpty(block?.Code?.Path) || __instance.BlocksByCode.ContainsKey(block.Code)) return; // refused by the game
        blocks.PreAlloc(___nextFreeBlockId + 1);
        blocks.Add(null);
    }

    /// <summary>Same as RegisterBlock: avoid allocating a throwaway "unknown" Item + Dictionary for every item above ID 4000.</summary>
    static void RegisterItemPrefix(ServerMain __instance, Item item, int ___nextFreeItemId)
    {
        if (!MF.Config.CreateInParallel || __instance.Items is not List<Item> items || items.Count != ___nextFreeItemId) return;
        if (string.IsNullOrEmpty(item?.Code?.Path) || __instance.ItemsByCode.ContainsKey(item.Code)) return; // refused by the game
        items.Add(null!);
    }

    /// <summary>If the item wasn't registered after all, the game expects no empty place at the end. The list of blocks fills one itself.</summary>
    static void RegisterItemFinalizer(ServerMain __instance, int ___nextFreeItemId)
    {
        if (__instance.Items is List<Item> { Count: > 0 } items && items.Count > ___nextFreeItemId && items[^1] == null) items.RemoveAt(items.Count - 1);
    }

    // Client ---------------------------------------------------------------------------------------

    static bool PopulateBlocksPrefix(ClientSystemStartup __instance, Block[] blocks, int start, int maxCount, ref int __result)
    {
        if (!MF.Config.CreateInParallel) return true;
        var game = gameOf(__instance);
        var packets = assetsOf(__instance).Blocks.Take(maxCount).Skip(start).Where(p => p?.Code != null).ToArray();
        Create(game.Logger, packets, new SafeToCreate(ClientMain.ClassRegistry, readBlock), (safe, p) => p.CropPropBehaviorsCount == 0 && safe.Block(p.Blockclass, p.Behaviors?.Take(p.BehaviorsCount).Select(b => b.Code) ?? []),
            p => blocks[p.BlockId] = BlockTypeNet.ReadBlockTypePacket(p, game, ClientMain.ClassRegistry));
        __result = packets.Length;
        return false;
    }

    static bool PopulateItemsPrefix(ClientSystemStartup __instance, List<Item> items, int listSize, ref int __result)
    {
        if (!MF.Config.CreateInParallel) return true;
        var game = gameOf(__instance);
        var assets = assetsOf(__instance);
        var packets = assets.Items.Take(assets.ItemsCount).Where(p => p?.Code != null).ToArray();
        var none = new Item(0);
        for (int i = 0; i < listSize; i++) items.Add(none);
        Create(game.Logger, packets, new SafeToCreate(ClientMain.ClassRegistry, readItem), (safe, p) => safe.Item(p.ItemClass, p.Behaviors?.Take(p.BehaviorsCount).Select(b => b.Code) ?? []),
            p => items[p.ItemId] = ItemTypeNet.ReadItemTypePacket(p, game, ClientMain.ClassRegistry));
        __result = packets.Length;
        return false;
    }

    /// <summary>Creates the safe ones on the helper threads while this one goes through the rest.</summary>
    static void Create<T>(ILogger log, T[] packets, SafeToCreate safe, System.Func<SafeToCreate, T, bool> isSafe, Action<T> create)
    {
        const int perTask = 64;
        var sorted = packets.ToLookup(p => isSafe(safe, p));
        T[] anywhere = sorted[true].ToArray(), here = sorted[false].ToArray();
        log.VerboseDebug("[mikefix] {0} of {1} {2} can be created on any thread. The others because of: {3}", anywhere.Length, packets.Length, typeof(T).Name, safe.Kept());
        Threads.For((anywhere.Length + perTask - 1) / perTask, task =>
        {
            for (int i = task * perTask; i < Math.Min(anywhere.Length, (task + 1) * perTask); i++) create(anywhere[i]);
        }, () =>
        {
            foreach (var packet in here) create(packet);
        });
    }
}
