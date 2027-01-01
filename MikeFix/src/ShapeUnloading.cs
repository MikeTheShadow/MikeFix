using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// The client keeps the shape of every block and item after building what it draws from them. The game can drop
/// them and read them again when needed, but only does so with optimizeRamMode 2, and has two bugs there: a shape
/// counts as loaded before it has been read, which another thread can run into, and shapes drawn on top of
/// another one are not read again at all. Neither happens with the shapes unloaded here.
/// </summary>
internal static class ShapeUnloadingPatch
{
    public const string Name = "shape unloading";
    static readonly AccessTools.FieldRef<ShapeTesselatorManager, UnloadableShape> basicCubeOf = AccessTools.FieldRefAccess<ShapeTesselatorManager, UnloadableShape>("basicCubeShape");
    static readonly AccessTools.FieldRef<ShapeTesselator, ClientMain> tesselatorGameOf = AccessTools.FieldRefAccess<ShapeTesselator, ClientMain>("game");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(UnloadableShape), nameof(UnloadableShape.Load)), prefix: Mine(nameof(LoadPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselator), nameof(ShapeTesselator.TesselateShape),
            [typeof(Shape), typeof(MeshData).MakeByRefType(), typeof(Vec3f), typeof(Vec3f), typeof(float), typeof(TesselationMetaData)]), prefix: Mine(nameof(TesselatePrefix)));
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "OnAllAssetsLoadedAndClientJoined"), postfix: Mine(nameof(LoadedPostfix)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselatorManager), "LoadDone"), prefix: Mine(nameof(LoadDonePrefix)));
        harmony.Patch(AccessTools.Method(typeof(ObjTesselator), nameof(ObjTesselator.Load)), prefix: Mine(nameof(LoadObjPrefix)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(ShapeUnloadingPatch), name);

    /// <summary>
    /// Whether shapes are needed that have been unloaded. The game makes its inventory pictures before it unloads any, <see cref="LazyInventoryMeshesPatch"/> makes them later.
    /// </summary>
    static bool Active => MF.Config.UnloadShapesAfterLoad || MF.Config.LazyInventoryMeshes;

    /// <summary>Where the unloaded shapes came from.</summary>
    static readonly ConditionalWeakTable<UnloadableShape, AssetLocation> sources = new();

    /// <summary>The same as the game's, but the shape only counts as loaded once it is complete.</summary>
    static bool LoadPrefix(UnloadableShape __instance, ClientMain game, AssetLocationAndSource srcandLoc, ref bool __result)
    {
        // Also while AssetUnloader may be dropping the files.
        if (!Active && !MF.Config.UnloadClientAssetsAfterLoad) return true;
        lock (__instance)
        {
            if (__instance.Loaded && __instance.Elements != null)
            {
                __result = true;
                return false;
            }
            // Unloading clears these, and reading the file doesn't bring them back.
            __instance.AnimationsByCrc32 ??= [];
            __instance.JointsById ??= [];
            __result = Read(__instance, game, srcandLoc);
            // The game had it and wouldn't have read it again, so if the file has gone since, draw nothing instead of failing each time.
            if (__instance.Elements == null && sources.TryGetValue(__instance, out _)) __instance.Elements = [];
            __instance.Loaded = true;
            return false;
        }
    }

    static bool Read(UnloadableShape shape, ClientMain game, AssetLocationAndSource source)
    {
        var location = FileOf(source);
        var (asset, data) = ReadFile(location);
        if (asset == null || data == null)
        {
            game.Platform.Logger.Warning("Did not find required shape {0} anywhere. (defined in {1})", location, source.Source);
            return false;
        }
        try
        {
            ShapeElement.locationForLogging = location;
            JsonUtil.PopulateObject(shape, Asset.BytesToString(data), asset.Location.Domain);
            if (RuntimeEnv.DebugOversizedUVs) shape.ValidateUvBounds(game.Logger, source);
            return true;
        }
        catch (Exception e)
        {
            game.Platform.Logger.Warning("Failed parsing shape model {0}\n{1}", location, e.Message);
            return false;
        }
    }

    /// <summary>Another thread may drop the files from memory at any moment (see <see cref="AssetUnloader"/>), also right after this one was read.</summary>
    static (IAsset? Asset, byte[]? Data) ReadFile(AssetLocation location)
    {
        IAsset? asset = null;
        byte[]? data = null;
        for (int tries = 0; tries < 5 && data == null; tries++)
        {
            asset = ScreenManager.Platform.AssetManager.TryGet(location);
            if (asset == null) break;
            data = asset.Data;
        }
        return (asset, data);
    }

    /// <summary>
    /// An obj model is read from its file each time it is drawn, but the files are dropped after loading: by the game, before our inventory pictures are made, and by
    /// <see cref="AssetUnloader"/>. The game gets a copy of its own, as another thread may drop the contents right after this. If the file has gone, it draws nothing.
    /// </summary>
    static void LoadObjPrefix(ref IAsset asset)
    {
        if (!MF.Config.LazyInventoryMeshes && !MF.Config.UnloadClientAssetsAfterLoad) return;
        var data = asset.Data ?? ReadFile(asset.Location).Data;
        if (data == null) ScreenManager.Platform.Logger.Warning("[mikefix] Did not find the model {0} again", asset.Location);
        asset = new Asset(data ?? [], asset.Location, asset.Origin);
    }

    static AssetLocation FileOf(AssetLocation shape) => shape.CopyWithPathPrefixAndAppendixOnce("shapes/", ".json");

    /// <summary>All drawing of shapes ends up here, also that of overlays and of shapes a mod has held on to since loading.</summary>
    internal static void TesselatePrefix(ShapeTesselator __instance, Shape shapeBase)
    {
        if (shapeBase is UnloadableShape { Loaded: false } shape && sources.TryGetValue(shape, out var location))
        {
            shape.Load(tesselatorGameOf(__instance), new AssetLocationAndSource(location));
        }
    }

    /// <summary>Before anything in the world is drawn, so no other thread is reading a shape at this point.</summary>
    static void LoadedPostfix(ClientMain ___game)
    {
        var manager = ___game.TesselatorManager;
        if (!MF.Config.UnloadShapesAfterLoad || !ScopedUnpatchAll.IsOn || ClientSettings.OptimizeRamMode == 2 || manager.shapes == null) return;
        int unloaded = Unload(manager.shapes, basicCubeOf(manager), HasFile);
        ___game.Logger.Notification("[mikefix] Unloaded {0:N0} of {1:N0} block and item shapes; the game reads them again when needed", unloaded, manager.shapes.Count);
    }

    static bool HasFile(AssetLocation shape) => ScreenManager.Platform.AssetManager.TryGet(FileOf(shape), false) is { } asset && AssetUnloader.HasFile(asset);

    /// <summary>With optimizeRamMode 2 the game unloads all shapes itself here, also after reloading them.</summary>
    static void LoadDonePrefix(ShapeTesselatorManager __instance)
    {
        if (Active && ClientSettings.OptimizeRamMode == 2 && __instance.shapes != null) BeforeTheGameUnloads(__instance.shapes, basicCubeOf(__instance), HasFile);
    }

    /// <summary>Notes where each shape can be read again, as the game doesn't do that for those drawn on top of another, and has it keep the others.</summary>
    internal static void BeforeTheGameUnloads(IDictionary<AssetLocation, UnloadableShape> shapes, UnloadableShape? standIn, System.Func<AssetLocation, bool> hasFile)
    {
        var again = Readable(shapes, standIn, hasFile).ToList();
        foreach (var (location, shape) in again) sources.AddOrUpdate(shape, location);
        foreach (var shape in shapes.Values.Except(again.Select(s => s.Value))) shape?.KeepLoaded();
    }

    /// <summary>
    /// Leaves out what could not be read again: shapes without a file, and those used for several locations,
    /// like the cube that stands in for broken shapes.
    /// </summary>
    static IEnumerable<KeyValuePair<AssetLocation, UnloadableShape>> Readable(IDictionary<AssetLocation, UnloadableShape> shapes, UnloadableShape? standIn, System.Func<AssetLocation, bool> hasFile)
    {
        var uses = new Dictionary<UnloadableShape, int>(ReferenceEqualityComparer.Instance);
        foreach (var shape in shapes.Values)
        {
            if (shape != null) uses[shape] = uses.GetValueOrDefault(shape) + 1;
        }
        return shapes.Where(s => s.Value is { } shape && !ReferenceEquals(shape, standIn) && uses[shape] == 1 && hasFile(s.Key));
    }

    public static int Unload(IDictionary<AssetLocation, UnloadableShape> shapes, UnloadableShape? standIn, System.Func<AssetLocation, bool> hasFile)
    {
        int unloaded = 0;
        foreach (var (location, shape) in Readable(shapes, standIn, hasFile))
        {
            if (!shape.Loaded || shape.keepLoaded) continue;
            sources.AddOrUpdate(shape, location);
            shape.Unload();
            unloaded++;
        }
        return unloaded;
    }
}
