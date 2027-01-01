using System;
using System.Collections.Generic;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// Tesselates and uploads block and item inventory meshes on demand instead of building GPU buffers for all
/// ~80,000 blocks and items while loading a world. World block meshes are already lazy in the game; this
/// applies the same idea to inventory meshes, preserving <see cref="Block.ShapeUsesColormap"/> up front.
/// </summary>
internal static class LazyInventoryMeshesPatch
{
    public const string Name = "lazy inventory meshes";
    static readonly AccessTools.FieldRef<ShapeTesselatorManager, ClientMain> gameOf =
        AccessTools.FieldRefAccess<ShapeTesselatorManager, ClientMain>("game");

    delegate MeshData TesselateBlockForInv(ShapeTesselatorManager self, Block block);
    static readonly TesselateBlockForInv tesselateBlockForInv =
        AccessTools.MethodDelegate<TesselateBlockForInv>(AccessTools.Method(typeof(ShapeTesselatorManager), "TesselateBlockForInventory"));
    static readonly Action<ShapeTesselatorManager> blockTesselationHalfCompleted =
        AccessTools.MethodDelegate<Action<ShapeTesselatorManager>>(AccessTools.Method(typeof(ShapeTesselatorManager), "BlockTesselationHalfCompleted"));

    public static void Apply(Harmony harmony)
    {
        var stm = typeof(ShapeTesselatorManager);
        harmony.Patch(AccessTools.Method(stm, nameof(ShapeTesselatorManager.TesselateItems)),
            prefix: Mine(nameof(TesselateItemsPrefix)));
        harmony.Patch(AccessTools.Method(stm, nameof(ShapeTesselatorManager.TesselateBlocksForInventory_ASync)),
            prefix: Mine(nameof(TesselateBlocksForInventoryAsyncPrefix)));
        harmony.Patch(AccessTools.Method(stm, nameof(ShapeTesselatorManager.TesselateBlocksForInventory)),
            prefix: Mine(nameof(TesselateBlocksForInventoryPrefix)));
        harmony.Patch(AccessTools.Method(stm, "TesselateBlocksAndItems"),
            prefix: Mine(nameof(ReloadPrefix)));
        harmony.Patch(AccessTools.Method(stm, nameof(ShapeTesselatorManager.GetDefaultBlockMeshRef)),
            prefix: Mine(nameof(GetDefaultBlockMeshRefPrefix)));
        harmony.Patch(AccessTools.Method(stm, nameof(ShapeTesselatorManager.GetDefaultItemMeshRef)),
            prefix: Mine(nameof(GetDefaultItemMeshRefPrefix)));
        harmony.Patch(AccessTools.Method(typeof(InventoryItemRenderer), nameof(InventoryItemRenderer.GetItemStackRenderInfo)),
            prefix: Mine(nameof(GetItemStackRenderInfoPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselator), nameof(ShapeTesselator.TesselateShape),
            [typeof(string), typeof(AssetLocation), typeof(CompositeShape), typeof(MeshData).MakeByRefType(), typeof(ITexPositionSource), typeof(int), typeof(byte), typeof(byte), typeof(int?), typeof(string[])]),
            prefix: Mine(nameof(TesselateShapePrefix)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(LazyInventoryMeshesPatch), name);

    /// <summary>Not if a mod could remove the patches meanwhile: then nothing would make the pictures that are still missing.</summary>
    static bool Later => MF.Config.LazyInventoryMeshes && ScopedUnpatchAll.IsOn;

    /// <summary>For each item with several shapes, the game makes the list of its moving models along with the pictures. It is used whenever a player holds the item.</summary>
    static bool TesselateItemsPrefix(IList<Item> itemtypes, int offset, int maxCount, MultiTextureMeshRef[][] ___altItemAnimationModelRefsInventory, ref int __result)
    {
        if (!Later) return true;
        for (int i = offset; i < maxCount; i++)
        {
            if (itemtypes[i] is { Shape.BakedAlternates: { } shapes } item) ___altItemAnimationModelRefsInventory[item.ItemId] = new MultiTextureMeshRef[shapes.Length];
        }
        __result = maxCount;
        return false;
    }

    static bool TesselateBlocksForInventoryAsyncPrefix(ShapeTesselatorManager __instance, IList<Block> blocks)
    {
        if (!Later) return true;
        try
        {
            MarkColorMapUsage(__instance, gameOf(__instance), blocks);
        }
        finally
        {
            blockTesselationHalfCompleted(__instance);
            __instance.ThreadDispose();
        }
        return false;
    }

    static bool TesselateBlocksForInventoryPrefix(ShapeTesselatorManager __instance, IList<Block> blocks, int maxCount, ref int __result)
    {
        if (!Later) return true;
        MarkColorMapUsage(__instance, gameOf(__instance), blocks);
        blockTesselationHalfCompleted(__instance);
        __result = maxCount;
        return false;
    }

    /// <summary>When reloading shapes in-game, clear cached item refs so they are rebuilt on demand.</summary>
    static void ReloadPrefix(ShapeTesselatorManager __instance)
    {
        if (!Later) return;
        lock (creating) // the chunk thread may be asking for one: it must find both or neither
        {
            if (__instance.itemModelRefsInventory is { } items)
            {
                for (int i = 0; i < items.Length; i++)
                {
                    if (items[i] != null && items[i] != __instance.unknownItemModelRef) items[i].Dispose();
                    items[i] = null;
                }
            }
            if (__instance.altItemModelRefsInventory is { } alts)
            {
                for (int i = 0; i < alts.Length; i++)
                {
                    if (alts[i] == null) continue;
                    for (int j = 0; j < alts[i].Length; j++) alts[i][j]?.Dispose();
                    alts[i] = null;
                }
            }
        }
    }

    static void GetDefaultBlockMeshRefPrefix(ShapeTesselatorManager __instance, Block block)
    {
        if (MF.Config.LazyInventoryMeshes && block != null) EnsureBlockMesh(__instance, gameOf(__instance), block);
    }

    static void GetDefaultItemMeshRefPrefix(ShapeTesselatorManager __instance, Item item)
    {
        if (MF.Config.LazyInventoryMeshes && item != null) EnsureItemMesh(__instance, gameOf(__instance), item);
    }

    /// <summary>The game's method is static, so there is no renderer to take the game from.</summary>
    static void GetItemStackRenderInfoPrefix(ClientMain game, ItemSlot inSlot)
    {
        if (!MF.Config.LazyInventoryMeshes) return;
        var stack = inSlot?.Itemstack;
        if (stack?.Collectible?.Code == null) return;
        var mgr = game.TesselatorManager;
        if (stack.Class == EnumItemClass.Block) EnsureBlockMesh(mgr, game, stack.Block);
        else EnsureItemMesh(mgr, game, stack.Item);
    }

    /// <summary>
    /// A mesh that is handed out before it exists. Only the main thread can create meshes on the graphics card,
    /// but chunk building asks for them on its own thread (items lying on the ground) and keeps what it gets.
    /// So everyone gets this same object, which draws nothing until the main thread has filled it in.
    /// </summary>
    sealed class LateMesh() : MultiTextureMeshRef([], [])
    {
        public bool Filled { get; private set; }

        public void Fill(ClientMain game, MeshData data)
        {
            var uploaded = ((ICoreClientAPI)game.api).Render.UploadMultiTextureMesh(data);
            textureids = uploaded.textureids;
            meshrefs = uploaded.meshrefs;
            Filled = true;
        }
    }

    static readonly object creating = new();

    static bool OnMainThread => Environment.CurrentManagedThreadId == RuntimeEnv.MainThreadId;

    /// <summary>Whether there is nothing left to do for this mesh on the current thread.</summary>
    static bool Settled(MultiTextureMeshRef? mesh) => mesh != null && (mesh is not LateMesh { Filled: false } || !OnMainThread);

    static void EnsureBlockMesh(ShapeTesselatorManager mgr, ClientMain game, Block block)
    {
        var refs = mgr.blockModelRefsInventory;
        int id = block.BlockId;
        if (refs == null || (uint)id >= (uint)refs.Length || Settled(refs[id]) || mgr.unknownBlockModelRef == null) return;
        CreateBlockMesh(mgr, game, block, refs, id);
    }

    /// <summary>Apart from the check above, which runs for every block drawn: the lambda here costs memory on each call.</summary>
    static void CreateBlockMesh(ShapeTesselatorManager mgr, ClientMain game, Block block, MultiTextureMeshRef[] refs, int id)
    {
        if (block.Code == null || id == 0 || block.IsMissing)
        {
            refs[id] = mgr.unknownBlockModelRef;
            return;
        }
        LateMesh? mesh;
        lock (creating)
        {
            if (Settled(refs[id])) return;
            mesh = (refs[id] ??= new LateMesh()) as LateMesh;
        }
        if (mesh != null) FillOnMainThread(game, () => FillBlock(mgr, game, block, mesh));
    }

    static void FillBlock(ShapeTesselatorManager mgr, ClientMain game, Block block, LateMesh mesh)
    {
        if (mesh.Filled || mesh.Disposed) return;
        bool before = makingPicture; // a mod may need another picture for this one
        makingPicture = true;
        try { mesh.Fill(game, tesselateBlockForInv(mgr, block)); }
        finally { makingPicture = before; }
    }

    static void EnsureItemMesh(ShapeTesselatorManager mgr, ClientMain game, Item item)
    {
        var refs = mgr.itemModelRefsInventory;
        int id = item.ItemId;
        if (refs == null || (uint)id >= (uint)refs.Length || Settled(refs[id]) || mgr.unknownItemModelRef == null) return;
        CreateItemMesh(mgr, game, item, refs, id);
    }

    /// <summary>Apart from the check above, which runs for every item drawn: the lambda here costs memory on each call.</summary>
    static void CreateItemMesh(ShapeTesselatorManager mgr, ClientMain game, Item item, MultiTextureMeshRef[] refs, int id)
    {
        if (item.Code == null || ((item.FirstTexture == null || item.FirstTexture.Base.Path == "unknown") && item.Shape == null))
        {
            refs[id] = mgr.unknownItemModelRef;
            return;
        }
        var shapes = item.Shape?.BakedAlternates ?? [];
        LateMesh? mesh;
        MultiTextureMeshRef[] others = [];
        lock (creating)
        {
            if (Settled(refs[id])) return;
            if (shapes.Length > 0 && mgr.altItemModelRefsInventory is { } alts && (uint)id < (uint)alts.Length)
            {
                others = alts[id] ??= new MultiTextureMeshRef[shapes.Length];
                for (int j = 0; j < others.Length; j++) others[j] ??= new LateMesh();
            }
            mesh = (refs[id] ??= new LateMesh()) as LateMesh; // last: once it is there, the others are too
        }
        if (mesh != null) FillOnMainThread(game, () => FillItem(mgr, game, item, mesh, shapes, others));
    }

    static void FillItem(ShapeTesselatorManager mgr, ClientMain game, Item item, LateMesh mesh, CompositeShape[] shapes, MultiTextureMeshRef[] others)
    {
        bool before = makingPicture; // a mod may need another picture for this one
        makingPicture = true;
        try
        {
            for (int j = 0; j < others.Length && j < shapes.Length; j++)
            {
                if (others[j] is not LateMesh { Filled: false, Disposed: false } other) continue;
                mgr.Tesselator.TesselateItem(item, shapes[j], out var data);
                other.Fill(game, data);
            }
            if (mesh.Filled || mesh.Disposed) return;
            mgr.Tesselator.TesselateItem(item, item.Shape, out var modeldata);
            mesh.Fill(game, modeldata);
        }
        finally { makingPicture = before; }
    }

    /// <summary>Whether this thread is making a picture the game would have made while loading.</summary>
    [ThreadStatic] static bool makingPicture;

    /// <summary>
    /// Shapes are looked up by the name they had while loading. Some mods add the folder and the ending to that name in the block or item itself, for example when a
    /// shirt is put on. The game no longer needs the name by then, but a picture made later does.
    /// </summary>
    static void TesselateShapePrefix(ShapeTesselator __instance, ref CompositeShape compositeShape)
    {
        if (makingPicture && compositeShape is { Format: EnumShapeFormat.VintageStory }) compositeShape = WithKnownNames(__instance.shapes, compositeShape);
    }

    /// <summary>The same shape if all its names are known, otherwise a copy with the names from while loading.</summary>
    static CompositeShape WithKnownNames(IDictionary<AssetLocation, UnloadableShape> shapes, CompositeShape shape)
    {
        if (shapes == null || (IsKnown(shape) && Array.TrueForAll(shape.Overlays ?? [], IsKnown))) return shape;
        var copy = shape.CloneWithoutAlternates(); // with copies of the overlays
        copy.Base = KnownName(shapes, copy.Base);
        foreach (var overlay in copy.Overlays ?? []) overlay.Base = KnownName(shapes, overlay.Base);
        return copy;

        bool IsKnown(CompositeShape part) => part.Base?.Path == null || shapes.ContainsKey(part.Base);
    }

    static AssetLocation KnownName(IDictionary<AssetLocation, UnloadableShape> shapes, AssetLocation name)
    {
        if (name?.Path == null || shapes.ContainsKey(name)) return name!; // as it is, for the game to report
        const string folder = "shapes/", ending = ".json";
        string path = name.Path;
        string noFolder = path.StartsWith(folder, StringComparison.Ordinal) ? path[folder.Length..] : path;
        foreach (string candidate in (string[])[WithoutEnding(noFolder), noFolder, WithoutEnding(path)])
        {
            var known = new AssetLocation(name.Domain, candidate);
            if (shapes.ContainsKey(known)) return known;
        }
        return name;

        static string WithoutEnding(string p) => p.EndsWith(ending, StringComparison.Ordinal) ? p[..^ending.Length] : p;
    }

    static void FillOnMainThread(ClientMain game, Action fill)
    {
        if (OnMainThread) fill();
        else game.EnqueueMainThreadTask(fill, "mikefix-inventorymesh");
    }

    /// <summary>
    /// ChunkTesselator reads <see cref="Block.ShapeUsesColormap"/> before lazily tesselating world meshes.
    /// In vanilla, eager inventory tesselation happened to populate it; compute the exact same flag here in ~1 ms.
    /// </summary>
    internal static void MarkColorMapUsage(ShapeTesselatorManager mgr, ClientMain game, IList<Block> blocks)
    {
        var shapes = mgr.shapes;
        var colorMaps = game.ColorMaps;
        var shapeCache = new Dictionary<AssetLocation, bool>();

        bool ShapeHasColorMap(CompositeShape? cs)
        {
            if (cs == null || cs.Format != EnumShapeFormat.VintageStory || cs.VoxelizeTexture) return false;
            if (cs.Base != null && ShapesCheck(cs.Base)) return true;
            if (cs.Overlays != null)
            {
                for (int j = 0; j < cs.Overlays.Length; j++)
                    if (ShapeHasColorMap(cs.Overlays[j])) return true;
            }
            return false;
        }

        bool ShapesCheck(AssetLocation loc)
        {
            if (shapeCache.TryGetValue(loc, out bool cached)) return cached;
            bool uses = false;
            if (shapes != null && shapes.TryGetValue(loc, out var shape) && shape != null)
                uses = ElementsUseColorMap(shape.Elements, colorMaps);
            return shapeCache[loc] = uses;
        }

        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block == null || block.Code == null || block.BlockId == 0 || block.IsMissing) continue;
            var invShape = block.ShapeInventory ?? block.Shape;
            if (invShape != null && invShape.Format == EnumShapeFormat.VintageStory)
            {
                if (block.ClimateColorMap != null || block.SeasonColorMap != null || ShapeHasColorMap(invShape))
                    block.ShapeUsesColormap = true;
            }
            if (block.Shape != null && block.Shape != invShape && block.Shape.Format == EnumShapeFormat.VintageStory)
            {
                if (block.ClimateColorMap != null || block.SeasonColorMap != null || ShapeHasColorMap(block.Shape))
                    block.ShapeUsesColormap = true;
            }
        }
    }

    static bool ElementsUseColorMap(ShapeElement[]? elements, Vintagestory.API.Datastructures.OrderedDictionary<string, ColorMap> colorMaps)
    {
        if (elements == null) return false;
        for (int i = 0; i < elements.Length; i++)
        {
            var el = elements[i];
            if (el == null) continue;
            if (HasAnyFace(el.FacesResolved))
            {
                if (!string.IsNullOrEmpty(el.ClimateColorMap) && colorMaps.IndexOfKey(el.ClimateColorMap) >= 0) return true;
                if (!string.IsNullOrEmpty(el.SeasonColorMap) && colorMaps.ContainsKey(el.SeasonColorMap)) return true;
            }
            if (ElementsUseColorMap(el.Children, colorMaps)) return true;
        }
        return false;
    }

    static bool HasAnyFace(ShapeElementFace[]? faces)
    {
        if (faces == null) return false;
        for (int i = 0; i < faces.Length; i++) if (faces[i] != null) return true;
        return false;
    }
}
