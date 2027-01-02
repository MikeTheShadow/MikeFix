using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace MikeFix;

internal static class Patches
{
    /// <summary>Every feature with its name in the log, in the order they are applied.</summary>
    static readonly (string Name, Action<Harmony, ILogger> Apply)[] features =
    [
        ("JSON line info", (harmony, log) => JsonLineInfoPatch.Apply(harmony)),
        ("handbook dummy inventory", (harmony, log) => HandbookInventoryPatch.Apply(harmony)),
        ("scoped Harmony UnpatchAll()", (harmony, log) => ScopedUnpatchAll.Apply(harmony)),
        ("translations", (harmony, log) => TranslationPatch.Apply(harmony)),
        ("type loading", (harmony, log) => TypeLoadingPatch.Apply(harmony)),
        ("asset locations", (harmony, log) => AssetLocationPatch.Apply(harmony)),
        (ObjectCreationPatch.Name, (harmony, log) => ObjectCreationPatch.Apply(harmony)),
        ("block search", (harmony, log) => BlockSearchPatch.Apply(harmony)),
        ("mod loading", (harmony, log) => ModLoadingPatch.Apply(harmony)),
        ("recipe index", (harmony, log) => RecipeIndexPatch.Apply(harmony)),
        ("grid recipes", (harmony, log) => GridRecipeLoadingPatch.Apply(harmony)),
        ("client recipes", (harmony, log) => ClientRecipesPatch.Apply(harmony)),
        ("assets packet", (harmony, log) => AssetsPacketPatch.Apply(harmony)),
        ("shape loading", (harmony, log) => ShapeLoadingPatch.Apply(harmony)),
        (LazyInventoryMeshesPatch.Name, (harmony, log) => LazyInventoryMeshesPatch.Apply(harmony)),
        ("atlas images", (harmony, log) => AtlasImagesPatch.Apply(harmony)),
        ("loading helpers", (harmony, log) => LoadingHelpersPatch.Apply(harmony)),
        ("recipe code search", (harmony, log) => CodeSearchPatch.Apply(harmony)),
        ("JSON patches", (harmony, log) => JsonPatchPatch.Apply(harmony)),
        ("launch tasks", (harmony, log) => LaunchTasksPatch.Apply(harmony)),
        ("compaction on entry", (harmony, log) => EntryCompactionPatch.Apply(harmony)),
        ("mod loading hooks", (harmony, log) => ModFixesPatch.Apply(harmony, log)),
        ("structure schematics", (harmony, log) => SchematicsPatch.Apply(harmony)),
        (ShapeUnloadingPatch.Name, (harmony, log) => ShapeUnloadingPatch.Apply(harmony)),
        (SoundMemoryPatch.Name, (harmony, log) => SoundMemoryPatch.Apply(harmony)),
        ("far shadows", (harmony, log) => FarShadowsPatch.Apply(harmony)),
        ("motion guard", (harmony, log) => MotionGuardPatch.Apply(harmony)),
        ("position guard", (harmony, log) => PositionGuardPatch.Apply(harmony)),
        ("missing liquids", (harmony, log) => LiquidPicturePatch.Apply(harmony)),
        (CreativeSearchPatch.Name, (harmony, log) => CreativeSearchPatch.Apply(harmony)),
        ("broken handbook pages", (harmony, log) => BrokenPagePatch.Apply(harmony)),
        ("saving before closing", (harmony, log) => SaveOnClosePatch.Apply(harmony)),
        (HandbookPatch.Name, (harmony, log) => HandbookPatch.Apply(harmony)),
        ("handbook list", (harmony, log) => LazyDescriptions.Apply(harmony)),
        (PageScans.Name, (harmony, log) => PageScans.Apply(harmony)),
        ("handbook page lists", (harmony, log) => PageLists.Apply(harmony)),
        ("handbook item pages", (harmony, log) => LazyPages.Apply(harmony)),
        ("saved land", (harmony, log) => SavedLandPatch.Apply(harmony)),
        ("chunk thread", (harmony, log) => ChunkThreadRestPatch.Apply(harmony)),
        ("lost chunks", (harmony, log) => LostChunksPatch.Apply(harmony)),
        ("chunk shaders", (harmony, log) => ChunkShadersPatch.Apply(harmony)),
        ("leaf depth", (harmony, log) => LeafDepthPatch.Apply(harmony)),
        ("mesh pools", (harmony, log) => MeshPoolsPatch.Apply(harmony)),
        ("effect buffers", (harmony, log) => EffectBuffersPatch.Apply(harmony)),
        ("animation uploads", (harmony, log) => AnimationUploadsPatch.Apply(harmony)),
        ("shadow casters", (harmony, log) => ShadowCastersPatch.Apply(harmony)),
        ("ambient sounds", (harmony, log) => AmbientSoundsPatch.Apply(harmony)),
        ("clutter meshes", (harmony, log) => ClutterMeshesPatch.Apply(harmony)),
        ("chunk meshes", (harmony, log) => ChunkMeshesPatch.Apply(harmony)),
        ("ore veins", (harmony, log) => OreVeinsPatch.Apply(harmony)),
        ("ore vein outlines", (harmony, log) => OreNoisePatch.Apply(harmony, log)),
        ("caves", (harmony, log) => CaveReachPatch.Apply(harmony)),
        ("cave digging", (harmony, log) => CaveDiggingPatch.Apply(harmony)),
        ("turning structures", (harmony, log) => StructureTurningPatch.Apply(harmony)),
        ("turning chiselled blocks", (harmony, log) => ChiselledTurningPatch.Apply(harmony)),
        ("light of new land", (harmony, log) => NewLandLightPatch.Apply(harmony)),
        ("terrain generation", (harmony, log) => TerrainGenPatch.Apply(harmony)),
        ("Terra Prety map layers", (harmony, log) => TerraPretyMapsPatch.Apply(harmony, log)),
        ("map region noise", (harmony, log) => MapRegionNoisePatch.Apply(harmony)),
        ("rock strata", (harmony, log) => RockStrataPatch.Apply(harmony)),
        ("block layers", (harmony, log) => BlockLayersPatch.Apply(harmony)),
        (StructurePacking.Name, (harmony, log) => StructurePacking.Apply(harmony)),
        ("sent chunks", (harmony, log) => SentChunksPatch.Apply(harmony)),
        ("inventories of handbook pages", (harmony, log) => HandbookPageInventoryPatch.Apply(harmony)),
        ("JSON texts", (harmony, log) => JsonTextPatch.Apply(harmony)),
        (CraftingSearchPatch.Name, (harmony, log) => CraftingSearchPatch.Apply(harmony)),
        ("building help", (harmony, log) => BuildingHelpPatch.Apply(harmony)),
        ("saving map regions", (harmony, log) => RegionSavingPatch.Apply(harmony)),
        ("pause before saving", (harmony, log) => PauseSoonerPatch.Apply(harmony)),
        (StutterPatch.Name, (harmony, log) => StutterPatch.Apply(harmony)),
    ];

    /// <summary>Features that are only safe while another one is on, too.</summary>
    static readonly (string Name, string Needs)[] needs =
    [
        (LazyInventoryMeshesPatch.Name, ShapeUnloadingPatch.Name), // makes pictures when the game has already dropped the shapes and their files
    ];

    /// <summary>
    /// Small methods that one feature patches and another one's method calls. That other method is compiled anew when it is patched, and .NET copies small methods into it. If they are
    /// patched only later, the copy stays as it was. Methods that the game itself has used a lot before any mod is loaded may contain copies anyway.
    /// </summary>
    static MethodBase?[] CalledEarly =>
    [
        AccessTools.Constructor(typeof(AssetLocation), [typeof(string), typeof(string)]),
        AccessTools.Method(typeof(StringExtensions), nameof(StringExtensions.DeDuplicate)),
        AccessTools.Method(typeof(BlockList), nameof(BlockList.PreAlloc)),
        AccessTools.Method("Vintagestory.Client.NoObf.ClientMain:EnqueueGameLaunchTask"),
        AccessTools.Method(typeof(BlockSchematic), nameof(BlockSchematic.Init)),
    ];

    /// <summary>Harmony's own way to forbid such copies, which it uses for each method at the moment it is patched. Without it, only some of the speed is lost.</summary>
    internal static bool KeepCalledApart()
    {
        try
        {
            // Harmony loads this with its first patch, and there may not have been one yet.
            var platform = Assembly.Load(typeof(Harmony).Assembly.GetReferencedAssemblies().First(a => a.Name == "MonoMod.Core")).GetType("MonoMod.Core.Platforms.PlatformTriple");
            var forbid = AccessTools.Method(platform, "TryDisableInlining", [typeof(MethodBase)]);
            object? current = AccessTools.Property(platform, "Current").GetValue(null);
            bool all = true;
            foreach (var method in CalledEarly) all &= method != null && (bool)forbid.Invoke(current, [method])!;
            return all;
        }
        catch (Exception) { return false; }
    }

    /// <summary>The features that were applied and not taken back, each with the id of its patches and the methods they are on.</summary>
    static readonly ConcurrentDictionary<string, (string Id, MethodBase[] Methods)> applied = new();

    /// <summary>
    /// Whether all patches of a feature are in place. Code outside of the patches has to ask this before it drops or changes anything that they
    /// bring back: the feature may not have fitted this version of the game, or another mod may have removed its patches since.
    /// </summary>
    public static bool IsOn(string name) => applied.TryGetValue(name, out var its) && its.Methods.Length > 0 && its.Methods.All(m => Harmony.GetPatchInfo(m)?.Owners.Contains(its.Id) == true);

    /// <summary>
    /// The same for what only the patches bring back later, maybe hours from now. Until then, a mod that calls UnpatchAll() without an id would remove them,
    /// unless <see cref="ScopedUnpatchAll"/> limits it.
    /// </summary>
    public static bool WillStay(string name) => ScopedUnpatchAll.IsOn && IsOn(name);

    /// <summary>For tests.</summary>
    internal static void ForgetAll() => applied.Clear();

    /// <summary>
    /// A dedicated server shows nothing, and its download has none of the libraries for a window. This one can't even be tried without them.
    /// The others that only matter on a client are harmless there.
    /// </summary>
    internal static IEnumerable<(string Name, Action<Harmony, ILogger> Apply)> For(bool dedicatedServer) => features.Where(f => !dedicatedServer || f.Name != "handbook item pages");

    /// <summary>Returns the names of the features that are off because they didn't fit.</summary>
    public static List<string> ApplyAll(Harmony harmony, ILogger log, bool dedicatedServer = false) => Apply(For(dedicatedServer), harmony, log);

    internal static List<string> Apply(IEnumerable<(string Name, Action<Harmony, ILogger> Apply)> wanted, Harmony harmony, ILogger log)
    {
        if (!KeepCalledApart()) log.Warning("Small methods could not be kept apart: some of the speed may be lost");
        List<string> off = [.. wanted.Where(f => !Try(harmony, log, f.Name, f.Apply)).Select(f => f.Name)];
        foreach (var (name, other) in needs)
        {
            if (!applied.ContainsKey(name) || applied.ContainsKey(other)) continue;
            log.Warning("Took back {0}, because it needs {1}, which is off", name, other);
            TakeBack(new Harmony(IdOf(harmony, name)), log, name);
            off.Add(name);
        }
        return off;
    }

    static string IdOf(Harmony harmony, string name) => $"{harmony.Id}.{name.Replace(' ', '-')}";

    static void TakeBack(Harmony own, ILogger log, string name)
    {
        applied.TryRemove(name, out _); // first, so that nothing starts while the patches go
        try { own.UnpatchAll(own.Id); }
        catch (Exception e) { log.Error("Could not take back what was patched for {0}: {1}", name, e); }
    }

    /// <summary>True if at least one of this mod's patches is still in place.</summary>
    public static bool AnyApplied(Harmony harmony) =>
        Harmony.GetAllPatchedMethods().Any(m => Harmony.GetPatchInfo(m)?.Owners.Any(o => o == harmony.Id || o.StartsWith(harmony.Id + ".")) == true);

    /// <summary>Applies a feature completely or not at all. Each gets its own id, so that its patches can be told from the others.</summary>
    internal static bool Try(Harmony harmony, ILogger log, string name, Action<Harmony, ILogger> apply)
    {
        var own = new Harmony(IdOf(harmony, name));
        applied.TryRemove(name, out _);
        try
        {
            apply(own, log);
            var changed = ReplacedBy(own.Id).Where(m => !KnownCode.Knows(m)).Select(KnownCode.Name).ToList();
            if (changed.Count > 0) throw new NotSupportedException($"this version of the game has other code than it was made for in {string.Join(", ", changed)}");
            // They look up fields of the game. Without this, one that is missing would only be noticed in the middle of the game.
            foreach (var type in ClassesOf(own.Id)) RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            applied[name] = (own.Id, [.. own.GetPatchedMethods()]);
            log.Notification("Patched: {0}", name);
            return true;
        }
        catch (Exception e)
        {
            log.Error("Could not patch {0}, that feature is off: {1}", name, e);
            TakeBack(own, log, name);
            return false;
        }
    }

    static List<Type> ClassesOf(string id) => [.. Harmony.GetAllPatchedMethods().ToList().Select(Harmony.GetPatchInfo).OfType<HarmonyLib.Patches>()
        .SelectMany(info => info.Prefixes.Concat(info.Postfixes).Concat(info.Transpilers).Concat(info.Finalizers)).Where(p => p.owner == id)
        .Select(p => p.PatchMethod.DeclaringType).OfType<Type>().Where(t => !t.ContainsGenericParameters).Distinct()];

    /// <summary>
    /// The methods that a feature may run its own code instead of, prepares something for, or whose code it rewrites. Those that rewrite also check that they find
    /// what they replace, but not whether the code around it still does what they were written for.
    /// </summary>
    internal static IEnumerable<MethodBase> ReplacedBy(string id) => Harmony.GetAllPatchedMethods().ToList()
        .Where(m => Harmony.GetPatchInfo(m) is { } info && (info.Transpilers.Any(p => p.owner == id) || info.Prefixes.Any(p => p.owner == id)));
}

/// <summary>Skip creating Newtonsoft's per-token line info records.</summary>
internal static class JsonLineInfoPatch
{
    public static void Apply(Harmony harmony)
    {
        var target = AccessTools.Method(typeof(JToken), "SetLineInfo", [typeof(int), typeof(int)])
            ?? throw new MissingMethodException("JToken.SetLineInfo(int, int)");
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(JsonLineInfoPatch), nameof(Prefix)));
    }

    static bool Prefix() => !MF.Config.StripJsonLineInfo;
}

/// <summary>
/// CollectibleBehaviorHandbookTextAndExtraInfo.OnLoaded does `new InventorySmelting("smelting-handbook", api)`
/// for every block and item. Replace that constructor call with a lookup of one shared inventory per api.
/// </summary>
internal static class HandbookInventoryPatch
{
    static readonly ConditionalWeakTable<ICoreAPI, InventorySmelting> shared = new();

    public static void Apply(Harmony harmony)
    {
        var type = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);
        harmony.Patch(AccessTools.Method(type, "OnLoaded"),
            transpiler: new HarmonyMethod(typeof(HandbookInventoryPatch), nameof(Transpiler)));

        // The shared inventory is written to while checking smeltability; keep that check single-threaded.
        harmony.Patch(AccessTools.Method(type, "getCanContainerSmelt"),
            prefix: new HarmonyMethod(typeof(HandbookInventoryPatch), nameof(LockPrefix)),
            finalizer: new HarmonyMethod(typeof(HandbookInventoryPatch), nameof(LockFinalizer)));
    }

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var ctor = AccessTools.Constructor(typeof(InventorySmelting), [typeof(string), typeof(ICoreAPI)]);
        var replacement = AccessTools.Method(typeof(HandbookInventoryPatch), nameof(GetInventory));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (ins.opcode == OpCodes.Newobj && Equals(ins.operand, ctor))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, replacement).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else
            {
                yield return ins;
            }
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 InventorySmelting constructor call, found {replaced}");
    }

    public static InventorySmelting GetInventory(string inventoryId, ICoreAPI api)
    {
        if (!MF.Config.ShareHandbookDummyInventory) return new InventorySmelting(inventoryId, api);
        return shared.GetValue(api, a => new InventorySmelting(inventoryId, a));
    }

    static readonly object smeltLock = new();
    static void LockPrefix(out bool __state)
    {
        __state = false;
        Monitor.Enter(smeltLock, ref __state);
    }

    static Exception? LockFinalizer(Exception? __exception, bool __state)
    {
        if (__state) Monitor.Exit(smeltLock);
        return __exception;
    }
}

/// <summary>
/// BlockBehaviorDisplay builds a SelectionBoxes array per block variant (often ~250 boxes each, plus an
/// Id string per box). Other mods may adjust them per block while loading (w4rd0s furniture rebuilds them
/// from offset placement surfaces), so sharing is done once loading is over, and only between arrays whose
/// final contents are identical. PlacementSurfaces are left alone: they are small and some mods edit them.
/// The arrays are only read afterwards (block entities rotate copies of them).
/// </summary>
internal static class DisplayBoxSharing
{
    public static void Run(ICoreAPI api, ILogger log)
    {
        var byHash = new Dictionary<int, List<CuboidfWithId[]>>();
        int behaviors = 0, shared = 0;
        long boxesFreed = 0;
        foreach (var block in api.World.Blocks)
        {
            if (block?.BlockBehaviors == null) continue;
            foreach (var bh in block.BlockBehaviors)
            {
                if (bh is not BlockBehaviorDisplay display || display.SelectionBoxes == null || display.SelectionBoxes.Length == 0) continue;
                behaviors++;
                var boxes = display.SelectionBoxes;
                int hash = Hash(boxes);
                if (!byHash.TryGetValue(hash, out var candidates)) byHash[hash] = candidates = [];
                var match = candidates.FirstOrDefault(c => ReferenceEquals(c, boxes) || SameBoxes(c, boxes));
                if (match == null)
                {
                    candidates.Add(boxes);
                }
                else if (!ReferenceEquals(match, boxes))
                {
                    display.SelectionBoxes = match;
                    shared++;
                    boxesFreed += boxes.Length;
                }
            }
        }
        log.Notification("[{0}] Display selection boxes: {1:N0} of {2:N0} shelf-type blocks now share {3:N0} distinct box sets ({4:N0} boxes freed)",
            api.Side, shared, behaviors, byHash.Values.Sum(l => l.Count), boxesFreed);
    }

    static int Hash(CuboidfWithId[] boxes)
    {
        var h = new HashCode();
        h.Add(boxes.Length);
        foreach (var b in boxes)
        {
            if (b == null) { h.Add(0); continue; }
            h.Add(b.X1); h.Add(b.Y1); h.Add(b.Z1); h.Add(b.X2); h.Add(b.Y2); h.Add(b.Z2); h.Add(b.Id);
        }
        return h.ToHashCode();
    }

    internal static bool SameBoxes(CuboidfWithId[] a, CuboidfWithId[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            var x = a[i]; var y = b[i];
            if (x == null || y == null) { if (x != y) return false; continue; }
            if (!Same(x.X1, y.X1) || !Same(x.Y1, y.Y1) || !Same(x.Z1, y.Z1) || !Same(x.X2, y.X2) || !Same(x.Y2, y.Y2) || !Same(x.Z2, y.Z2) || x.Id != y.Id) return false;
            if (x.GetType() != y.GetType()) return false;
        }
        return true;

        // The exact bits, because 0 equals -0.
        static bool Same(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
    }
}
