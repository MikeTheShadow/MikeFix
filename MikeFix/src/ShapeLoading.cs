using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Reads and parses shape files on all cores. The game uses four threads for block shapes, but one for all
/// item shapes and one for all entity shapes, and everything after them waits.
/// </summary>
internal static class ShapeLoadingPatch
{
    static readonly AccessTools.FieldRef<ShapeTesselatorManager, ClientMain> gameOf = AccessTools.FieldRefAccess<ShapeTesselatorManager, ClientMain>("game");
    static readonly AccessTools.FieldRef<ShapeTesselatorManager, UnloadableShape> basicCubeOf = AccessTools.FieldRefAccess<ShapeTesselatorManager, UnloadableShape>("basicCubeShape");
    /// <summary>Entity shapes parsed ahead, per LoadEntityShapes call (they run one at a time per thread).</summary>
    [ThreadStatic] static ConcurrentDictionary<AssetLocation, Shape?>? parsed;

    /// <summary>Shapes parsed ahead for BlockShapeFromAttributes.OnCollectTextures.</summary>
    [ThreadStatic] static Dictionary<AssetLocation, Queue<Shape?>>? attrShapes;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselatorManager), "LoadBlockShapes", [typeof(IList<Block>)]),
            prefix: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(LoadBlockShapesPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselatorManager), "LoadShapes", [typeof(HashSet<AssetLocationAndSource>), typeof(IDictionary<AssetLocation, UnloadableShape>), typeof(string)]),
            prefix: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(LoadShapesPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselatorManager), nameof(ShapeTesselatorManager.LoadEntityShapes)),
            prefix: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(EntityShapesPrefix)),
            finalizer: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(EntityShapesFinalizer)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselatorManager), "LoadEntityShape"),
            transpiler: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(EntityShapeTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(BlockBehaviorDisplay), nameof(BlockBehaviorDisplay.OnLoaded)),
            prefix: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(DisplayOnLoadedPrefix)),
            transpiler: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(DisplayTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(BlockFruitTreeBranch), nameof(BlockFruitTreeBranch.OnLoaded)),
            transpiler: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(FruitTreeShapeTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(BlockShapeFromAttributes), nameof(BlockShapeFromAttributes.OnCollectTextures)),
            transpiler: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(AttrBlockCollectTranspiler)),
            finalizer: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(AttrBlockCollectFinalizer)));
        harmony.Patch(AccessTools.Method(typeof(CompositeTexture), nameof(CompositeTexture.Bake), [typeof(IAssetManager), typeof(CompositeTexture)]),
            transpiler: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(DontLoadWildcardAssetsTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(CompositeShape), "resolveShapeWildCards"),
            transpiler: new HarmonyMethod(typeof(ShapeLoadingPatch), nameof(DontLoadWildcardAssetsTranspiler)));
    }

    static readonly Type targetSetType = AccessTools.TypeByName("Vintagestory.Client.NoObf.TargetSet")!;
    static readonly MethodInfo collectBlockShapesMethod = AccessTools.Method(typeof(ShapeTesselatorManager), "CollectBlockShapes");
    static readonly Action<ShapeTesselatorManager, IDisposable[]?> disposeArray =
        AccessTools.MethodDelegate<Action<ShapeTesselatorManager, IDisposable[]?>>(AccessTools.Method(typeof(ShapeTesselatorManager), "DisposeArray"));
    static readonly Action<ShapeTesselatorManager, HashSet<AssetLocationAndSource>, HashSet<AssetLocationAndSource>> loadObjGltfShapes =
        AccessTools.MethodDelegate<Action<ShapeTesselatorManager, HashSet<AssetLocationAndSource>, HashSet<AssetLocationAndSource>>>(
            AccessTools.Method(typeof(ShapeTesselatorManager), "LoadShapes", [typeof(HashSet<AssetLocationAndSource>), typeof(HashSet<AssetLocationAndSource>)]));
    static readonly Action<ShapeTesselatorManager> finalizeLoading =
        AccessTools.MethodDelegate<Action<ShapeTesselatorManager>>(AccessTools.Method(typeof(ShapeTesselatorManager), "FinalizeLoading"));
    static readonly System.Func<ShapeTesselatorManager, bool> workerThreadsInProgress =
        AccessTools.MethodDelegate<System.Func<ShapeTesselatorManager, bool>>(AccessTools.Method(typeof(ShapeTesselatorManager), "WorkerThreadsInProgress"));
    static readonly FieldInfo tsShapeLocs = AccessTools.Field(targetSetType, "shapelocations");
    static readonly FieldInfo tsObjLocs = AccessTools.Field(targetSetType, "objlocations");
    static readonly FieldInfo tsGltfLocs = AccessTools.Field(targetSetType, "gltflocations");

    /// <summary>
    /// Vanilla LoadBlockShapes creates a TargetSet[1] array (scanning all 62,842 blocks on one thread) and then
    /// spins up 4 threads to parse JSON. Here both block shape collection and JSON parsing run across all cores.
    /// </summary>
    static bool LoadBlockShapesPrefix(ShapeTesselatorManager __instance, IList<Block> blocks,
        ref Vintagestory.API.Datastructures.OrderedDictionary<AssetLocation, UnloadableShape> __result)
    {
        if (!MF.Config.SpeedUpShapeLoading) return true;
        var game = gameOf(__instance);
        game.Platform.Logger.VerboseDebug("[LoadShapes] Searching through blocks...");
        int count = blocks.Count;
        disposeArray(__instance, __instance.blockModelRefsInventory);
        __instance.blockModelDatas = new MeshData[count + 1];
        __instance.altblockModelDatasLod0 = new MeshData[count + 1][];
        __instance.altblockModelDatasLod1 = new MeshData[count + 1][];
        __instance.altblockModelDatasLod2 = new MeshData[count + 1][];
        __instance.blockModelRefsInventory = new MultiTextureMeshRef[count + 1];

        var basicCube = new CompositeShape { Base = new AssetLocation("block/basic/cube") };
        int chunks = Math.Clamp(Environment.ProcessorCount * 2 / 3, 2, 16);
        if (count < 256) chunks = 1;
        var sets = new object[chunks];
        int totalCount = 0;

        Threads.For(chunks, c =>
        {
            var set = Activator.CreateInstance(targetSetType)!;
            sets[c] = set;
            int start = (int)((long)c * count / chunks);
            int end = (int)((long)(c + 1) * count / chunks);
            object?[] args = [blocks, start, end, set, basicCube, 0];
            collectBlockShapesMethod.Invoke(__instance, args);
            System.Threading.Interlocked.Add(ref totalCount, (int)args[5]!);
        });

        var shapelocations = new HashSet<AssetLocationAndSource> { new(basicCube.Base) };
        var objlocations = new HashSet<AssetLocationAndSource>();
        var gltflocations = new HashSet<AssetLocationAndSource>();
        for (int c = 0; c < chunks; c++)
        {
            foreach (var loc in (HashSet<AssetLocationAndSource>)tsShapeLocs.GetValue(sets[c])!) shapelocations.Add(loc);
            foreach (var loc in (HashSet<AssetLocationAndSource>)tsObjLocs.GetValue(sets[c])!) objlocations.Add(loc);
            foreach (var loc in (HashSet<AssetLocationAndSource>)tsGltfLocs.GetValue(sets[c])!) gltflocations.Add(loc);
        }

        game.Platform.Logger.VerboseDebug("[LoadShapes] Searched through " + totalCount + " blocks");
        while (workerThreadsInProgress(__instance) && !game.disposed) System.Threading.Thread.Sleep(10);
        game.Platform.Logger.VerboseDebug("[LoadShapes] Starting to parse block shapes...");
        loadObjGltfShapes(__instance, objlocations, gltflocations);
        LoadShapesPrefix(__instance, shapelocations, __instance.shapes, "for " + totalCount + " blocks");
        finalizeLoading(__instance);
        __result = __instance.shapes;
        return false;
    }

    static bool LoadShapesPrefix(ShapeTesselatorManager __instance, HashSet<AssetLocationAndSource> shapelocations, IDictionary<AssetLocation, UnloadableShape> shapes, string typeForLog)
    {
        if (!MF.Config.SpeedUpShapeLoading) return true;
        var game = gameOf(__instance);
        // Several threads can be given the same block shapes; whoever claims one first loads it.
        var mine = shapelocations.Where(location => AsyncHelper.CanProceedOnThisThread(ref location.loadedAlready)).ToArray();
        var loaded = new UnloadableShape?[mine.Length];
        Threads.For(mine.Length, i =>
        {
            if (game.disposed) return;
            var shape = new UnloadableShape { Loaded = true };
            loaded[i] = shape.Load(game, mine[i]) ? shape : basicCubeOf(__instance);
        });
        for (int i = 0; i < mine.Length; i++) if (loaded[i] != null) shapes[mine[i]] = loaded[i]!;
        game.Platform.Logger.VerboseDebug("[LoadShapes] parsed " + mine.Length + " shapes from JSON " + typeForLog);
        return false;
    }

    static void EntityShapesPrefix(IEnumerable<EntityProperties> entities, ICoreAPI api)
    {
        parsed = null;
        if (!MF.Config.SpeedUpShapeLoading) return;
        var wanted = new HashSet<AssetLocation>();
        foreach (var entity in entities)
        {
            var shape = entity?.Client?.Shape;
            if (shape == null) continue;
            Add(shape);
            foreach (var alternate in shape.Alternates ?? []) Add(alternate);
        }
        var result = new ConcurrentDictionary<AssetLocation, Shape?>();
        var locations = wanted.ToArray();
        Threads.For(locations.Length, i => result[locations[i]] = Shape.TryGet(api, locations[i]));
        parsed = result;

        void Add(CompositeShape shape)
        {
            if (shape?.Base?.Path is { Length: > 0 }) wanted.Add(shape.Base.CopyWithPathPrefixAndAppendixOnce("shapes/", ".json"));
        }
    }

    static void EntityShapesFinalizer() => parsed = null;

    /// <summary>Each parsed shape is handed out once, as the game changes them afterwards.</summary>
    static Shape? TakeEntityShape(ICoreAPI api, AssetLocation location) =>
        parsed != null && parsed.TryRemove(location, out var shape) ? shape : Shape.TryGet(api, location);

    static IEnumerable<CodeInstruction> EntityShapeTranspiler(IEnumerable<CodeInstruction> instructions) =>
        ReplaceCall(instructions, AccessTools.Method(typeof(Shape), nameof(Shape.TryGet), [typeof(ICoreAPI), typeof(AssetLocation)]),
            AccessTools.Method(typeof(ShapeLoadingPatch), nameof(TakeEntityShape)));

    static IEnumerable<CodeInstruction> DisplayTranspiler(IEnumerable<CodeInstruction> instructions)
    {

        var get = typeof(IAssetManager).GetMethods().Single(m => m.Name == nameof(IAssetManager.Get) && m.IsGenericMethodDefinition).MakeGenericMethod(typeof(Shape));
        return ReplaceCall(instructions, get, AccessTools.Method(typeof(ShapeLoadingPatch), nameof(DisplayShape)));
    }

    static readonly ConditionalWeakTable<IAssetManager, ConcurrentDictionary<AssetLocation, (IAsset, byte[], Shape)>> byAssets = new();
    static readonly ConditionalWeakTable<IAssetManager, ConcurrentDictionary<(AssetLocation, int, int), (IAsset, byte[], CuboidfWithId[], PlacementSurface[])>> displayBoxesByAssets = new();

    static readonly AccessTools.FieldRef<BlockBehaviorDisplay, ICoreClientAPI?> displayCapiOf =
        AccessTools.FieldRefAccess<BlockBehaviorDisplay, ICoreClientAPI?>("capi");
    static readonly AccessTools.FieldRef<BlockBehaviorDisplay, int> maxXDivisionsOf =
        AccessTools.FieldRefAccess<BlockBehaviorDisplay, int>("maxXDivisions");
    static readonly AccessTools.FieldRef<BlockBehaviorDisplay, int> maxZDivisionsOf =
        AccessTools.FieldRefAccess<BlockBehaviorDisplay, int>("maxZDivisions");
    static readonly MethodInfo onGetTransform = AccessTools.Method(typeof(BlockBehaviorDisplay), "OnGetTransform");
    static readonly MethodInfo onMouseUp = AccessTools.Method(typeof(BlockBehaviorDisplay), "Event_MouseUp") ?? throw new MissingMethodException("BlockBehaviorDisplay.Event_MouseUp");

    /// <summary>
    /// Caches SelectionBoxes and PlacementSurfaces templates per (shape, maxXDivisions, maxZDivisions) so
    /// thousands of shelf variants don't rebuild hundreds of identical CuboidfWithId objects + string IDs.
    /// PlacementSurfaces are shallow-cloned per block so mods (e.g. w4rd0s furniture) can safely modify them.
    /// </summary>
    static bool DisplayOnLoadedPrefix(BlockBehaviorDisplay __instance, ICoreAPI api)
    {
        if (!MF.Config.SpeedUpShapeLoading || __instance.block?.Shape?.Base == null) return true;
        var loc = __instance.block.Shape.Base.Clone().WithPathPrefixOnce("shapes/").WithPathAppendixOnce(".json");
        var asset = api.Assets.TryGet(loc);
        if (asset == null) return true; // let vanilla throw/report

        var capi = api as ICoreClientAPI;
        displayCapiOf(__instance) = capi;
        if (capi != null)
        {
            var handler = (EventBusListenerDelegate)Delegate.CreateDelegate(typeof(EventBusListenerDelegate), __instance, onGetTransform);
            capi.Event.RegisterEventBusListener(handler, 0.5, "ongettransform");
            capi.Event.MouseUp += onMouseUp.CreateDelegate<MouseEventDelegate>(__instance);
        }

        int maxX = maxXDivisionsOf(__instance);
        int maxZ = maxZDivisionsOf(__instance);
        var cache = displayBoxesByAssets.GetOrCreateValue(api.Assets);
        var key = (loc, maxX, maxZ);
        if (!cache.TryGetValue(key, out var entry) || !ReferenceEquals(entry.Item1, asset) || !ReferenceEquals(entry.Item2, asset.Data))
        {
            var shape = DisplayShape(api.Assets, loc);
            var surfaces = new List<PlacementSurface>();
            var boxes = new List<CuboidfWithId>();
            int surfaceIdx = 0;
            foreach (var el in shape.Elements)
            {
                if (el?.Name == null || !el.Name.StartsWith("psurface")) continue;
                string[] parts = el.Name.Substring("psurface".Length).Split('-');
                var size = new Size3i(ParseInt(parts[1].Substring(1)), ParseInt(parts[2].Substring(1)), ParseInt(parts[3].Substring(1)));
                var voxelPos = new Vec3f((float)el.From[0], (float)el.From[1], (float)el.From[2]);
                surfaces.Add(new PlacementSurface
                {
                    ElementName = el.Name,
                    Index = ParseInt(parts[0]),
                    Size = size,
                    VoxelPosition = voxelPos,
                    DisplayCategory = parts.Length > 4 ? parts[4] : null
                });
                int xDivs = Math.Min(maxX, size.Width);
                int zDivs = Math.Min(maxZ, size.Length);
                double xStep = (el.To[0] - voxelPos.X) / xDivs;
                double zStep = (el.To[2] - voxelPos.Z) / zDivs;
                for (int j = 0; j < xDivs; j++)
                {
                    double x1 = voxelPos.X + j * xStep;
                    double x2 = voxelPos.X + (j + 1) * xStep;
                    for (int k = 0; k < zDivs; k++)
                    {
                        double z1 = voxelPos.Z + k * zStep;
                        double z2 = voxelPos.Z + (k + 1) * zStep;
                        var box = new CuboidfWithId(x1 / 16.0, voxelPos.Y / 16.0, z1 / 16.0, x2 / 16.0, voxelPos.Y / 16.0, z2 / 16.0)
                        {
                            Id = new SlotLocation((float)(j * xStep), 0f, (float)(k * zStep)) { PlacementSurfaceIndex = surfaceIdx }.EncodedLocation
                        };
                        boxes.Add(box);
                    }
                }
                surfaceIdx++;
            }
            entry = (asset, asset.Data, boxes.ToArray(), surfaces.ToArray());
            cache[key] = entry;
        }

        __instance.SelectionBoxes = CopyOf(entry.Item3);
        var tpl = entry.Item4;
        var cloned = new PlacementSurface[tpl.Length];
        for (int i = 0; i < tpl.Length; i++)
        {
            var s = tpl[i];
            cloned[i] = new PlacementSurface
            {
                ElementName = s.ElementName,
                Index = s.Index,
                Size = new Size3i(s.Size.Width, s.Size.Height, s.Size.Length),
                VoxelPosition = new Vec3f(s.VoxelPosition.X, s.VoxelPosition.Y, s.VoxelPosition.Z),
                DisplayCategory = s.DisplayCategory
            };
        }
        __instance.PlacementSurfaces = cloned;
        return false;
    }

    /// <summary>Until everything is loaded, a mod may still move the boxes of one block. Equal ones are shared after that (<see cref="DisplayBoxSharing"/>).</summary>
    internal static CuboidfWithId[] CopyOf(CuboidfWithId[] boxes) => Array.ConvertAll(boxes, b => b == null ? null! : new CuboidfWithId(b) { Id = b.Id });

    internal static (int, int) Divisions(BlockBehaviorDisplay display) => (maxXDivisionsOf(display), maxZDivisionsOf(display));

    static int ParseInt(string s) =>
        int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) ? v : 0;

    static IEnumerable<CodeInstruction> FruitTreeShapeTranspiler(IEnumerable<CodeInstruction> instructions) =>
        ReplaceCall(instructions, AccessTools.Method(typeof(Shape), nameof(Shape.TryGet), [typeof(ICoreAPI), typeof(AssetLocation)]),
            AccessTools.Method(typeof(ShapeLoadingPatch), nameof(CachedShapeTryGet)));

    static Shape? CachedShapeTryGet(ICoreAPI api, AssetLocation location)
    {
        if (!MF.Config.SpeedUpShapeLoading || api?.Assets == null || location == null) return Shape.TryGet(api, location);
        var asset = api.Assets.TryGet(location);
        if (asset == null) return null;
        var known = byAssets.GetOrCreateValue(api.Assets);
        if (known.TryGetValue(location, out var entry) && ReferenceEquals(entry.Item1, asset) && ReferenceEquals(entry.Item2, asset.Data)) return entry.Item3;
        var shape = Shape.TryGet(api, location);
        if (shape != null) known[location] = (asset, asset.Data, shape);
        return shape;
    }

    /// <summary>The behavior only reads the shape, and thousands of variants use the same few.</summary>
    static Shape DisplayShape(IAssetManager assets, AssetLocation location)
    {
        if (!MF.Config.SpeedUpShapeLoading) return assets.Get<Shape>(location);
        var known = byAssets.GetOrCreateValue(assets);
        var asset = assets.Get(location);
        if (known.TryGetValue(location, out var entry) && ReferenceEquals(entry.Item1, asset) && ReferenceEquals(entry.Item2, asset.Data)) return entry.Item3;
        var shape = asset.ToObject<Shape>();
        known[location] = (asset, asset.Data, shape);
        return shape;
    }

    /// <summary>Shelf and fruit-tree shapes are only needed while blocks are loaded.</summary>
    public static void Forget(ICoreAPI api)
    {
        byAssets.Remove(api.Assets);
        displayBoxesByAssets.Remove(api.Assets);
    }

    // ---------------------------------------------------------------------------------------------
    // BlockShapeFromAttributes.OnCollectTextures:
    // Loads and parses hundreds of clutter/attribute shapes from disk & JSON sequentially on one thread.
    // Pre-parse them in parallel right after LoadTypes() populates AllTypes.
    // ---------------------------------------------------------------------------------------------

    static readonly MethodInfo loadTypesMethod = AccessTools.Method(typeof(BlockShapeFromAttributes), nameof(BlockShapeFromAttributes.LoadTypes));
    static readonly MethodInfo assetToShapeMethod = typeof(IAsset).GetMethods()
        .Single(m => m.Name == nameof(IAsset.ToObject) && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
        .MakeGenericMethod(typeof(Shape));

    static IEnumerable<CodeInstruction> AttrBlockCollectTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var preload = AccessTools.Method(typeof(ShapeLoadingPatch), nameof(LoadTypesAndPreload));
        var takeShape = AccessTools.Method(typeof(ShapeLoadingPatch), nameof(TakeAttrShape));
        int loads = 0, parses = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, loadTypesMethod))
            {
                loads++;
                yield return new CodeInstruction(OpCodes.Ldarg_1).WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Call, preload);
            }
            else if (Equals(ins.operand, assetToShapeMethod))
            {
                parses++;
                yield return new CodeInstruction(OpCodes.Call, takeShape).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (loads != 1 || parses != 1) throw new InvalidOperationException($"unexpected BlockShapeFromAttributes.OnCollectTextures: loads={loads}, parses={parses}");
    }

    static void LoadTypesAndPreload(BlockShapeFromAttributes block, ICoreAPI api)
    {
        block.LoadTypes();
        attrShapes = null;
        if (!MF.Config.SpeedUpShapeLoading || block.AllTypes == null) return;
        var paths = new List<AssetLocation>();
        foreach (var tp in block.AllTypes)
            if (tp?.ShapePath != null) paths.Add(tp.ShapePath);
        if (paths.Count <= 1) return;

        var results = new Shape?[paths.Count];
        Threads.For(paths.Count, i =>
        {
            try
            {
                var asset = api.Assets.TryGet(paths[i]);
                if (asset != null) results[i] = asset.ToObject<Shape>();
            }
            catch (Exception) { }
        });

        var map = new Dictionary<AssetLocation, Queue<Shape?>>();
        for (int i = 0; i < paths.Count; i++)
        {
            if (results[i] == null) continue;
            if (!map.TryGetValue(paths[i], out var q)) map[paths[i]] = q = new Queue<Shape?>();
            q.Enqueue(results[i]);
        }
        attrShapes = map;
    }

    static Shape? TakeAttrShape(IAsset asset, Newtonsoft.Json.JsonSerializerSettings? settings)
    {
        if (settings == null && attrShapes != null && attrShapes.TryGetValue(asset.Location, out var q) && q.Count > 0)
            return q.Dequeue();
        return asset.ToObject<Shape>(settings);
    }

    static void AttrBlockCollectFinalizer() => attrShapes = null;

    // ---------------------------------------------------------------------------------------------
    // CompositeTexture.Bake & CompositeShape.resolveShapeWildCards:
    // Both call GetManyInCategory(..., loadAsset: true) only to inspect asset.Location, needlessly reading
    // every wildcard texture/shape file from disk synchronously on one thread.
    // ---------------------------------------------------------------------------------------------

    static readonly MethodInfo getManyInCategory = AccessTools.Method(typeof(IAssetManager), nameof(IAssetManager.GetManyInCategory),
        [typeof(string), typeof(string), typeof(string), typeof(bool)]);

    static IEnumerable<CodeInstruction> DontLoadWildcardAssetsTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var helper = AccessTools.Method(typeof(ShapeLoadingPatch), nameof(GetManyInCategoryNoLoad));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, getManyInCategory))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, helper).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced == 0) throw new InvalidOperationException("expected at least 1 GetManyInCategory call");
    }

    static List<IAsset> GetManyInCategoryNoLoad(IAssetManager assets, string categoryCode, string pathBegins, string domain, bool loadAsset) =>
        assets.GetManyInCategory(categoryCode, pathBegins, domain, MF.Config.SpeedUpShapeLoading ? false : loadAsset);

    static IEnumerable<CodeInstruction> ReplaceCall(IEnumerable<CodeInstruction> instructions, MethodInfo call, MethodInfo with)
    {
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, call))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, with).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 call of {call.Name}, found {replaced}");
    }
}
