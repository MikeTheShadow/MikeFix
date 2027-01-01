using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Each piece of clutter (ruins, rubble, bookshelves) keeps a copy of its mesh, turned and moved into place, though it is only needed while its chunk is being drawn.
/// Here, what it was made from is kept instead, and the game's own code makes the same copy again when the chunk is drawn the next time.
/// </summary>
internal static class ClutterMeshesPatch
{
    /// <summary>Takes the place of a mesh that has been drawn. Everybody else only asks whether there is a mesh at all.</summary>
    internal sealed class PutAway(Source source) : MeshData(false)
    {
        public readonly Source Source = source;
    }

    /// <summary>All that TransformMesh looks at.</summary>
    internal readonly record struct Source(MeshData Mesh, IShapeTypeProps Props, BlockEntity Entity, BlockShapeFromAttributes Block,
        float OffsetX, float OffsetY, float OffsetZ, float RotateX, float RotateY, float RotateZ, ushort Wrench);

    static readonly MethodInfo
        draw = AccessTools.Method(typeof(BEBehaviorShapeFromAttributes), nameof(BEBehaviorShapeFromAttributes.OnTesselation)),
        load = AccessTools.Method(typeof(BEBehaviorShapeFromAttributes), "MaybeInitialiseMesh_OffThread"),
        transform = AccessTools.Method(typeof(BEBehaviorShapeFromAttributes), "TransformMesh");
    static readonly AccessTools.FieldRef<BEBehaviorShapeFromAttributes, MeshData?>
        meshOf = AccessTools.FieldRefAccess<BEBehaviorShapeFromAttributes, MeshData?>("mesh"), farMeshOf = AccessTools.FieldRefAccess<BEBehaviorShapeFromAttributes, MeshData?>("lod2mesh");
    static readonly AccessTools.FieldRef<BEBehaviorShapeFromAttributes, ushort> wrenchOf = AccessTools.FieldRefAccess<BEBehaviorShapeFromAttributes, ushort>("wrenchRotation");
    static readonly Action<BEBehaviorShapeFromAttributes, float> setRotateY = AccessTools.MethodDelegate<Action<BEBehaviorShapeFromAttributes, float>>(AccessTools.PropertySetter(typeof(BEBehaviorShapeFromAttributes), "rotateY"));
    static readonly Action<BEBehaviorShapeFromAttributes> loadIfNeeded = AccessTools.MethodDelegate<Action<BEBehaviorShapeFromAttributes>>(load);
    static readonly System.Func<BEBehaviorShapeFromAttributes, MeshData, IShapeTypeProps, bool, MeshData> transformMesh =
        AccessTools.MethodDelegate<System.Func<BEBehaviorShapeFromAttributes, MeshData, IShapeTypeProps, bool, MeshData>>(transform);

    static readonly GameMethod code = new(nameof(MikeFixConfig.PutAwayClutterMeshes), draw, load, transform,
        AccessTools.Method(typeof(BEBehaviorShapeFromAttributes), "loadMesh"), AccessTools.Method(typeof(BEBehaviorShapeFromAttributes), "createMesh"), AccessTools.Method(typeof(BEBehaviorClutterBookshelf), "loadMesh"),
        AccessTools.Method(typeof(BEBehaviorRockRubbleFromAttributes), nameof(BEBehaviorRockRubbleFromAttributes.OnTesselation)));

    /// <summary>Kinds that want their mesh for drawing only. Those of mods may use it for more. A shelf with a book in it makes its mesh elsewhere, and there are few.</summary>
    static bool IsKnown(Type kind) => kind == typeof(BEBehaviorShapeFromAttributes) || kind == typeof(BEBehaviorClutterBookshelf) || kind == typeof(BEBehaviorRockRubbleFromAttributes);

    /// <summary>While a piece is being drawn: which mesh came from what. At most the usual and the far one.</summary>
    [ThreadStatic] static (MeshData Made, Source From)[]? made;
    [ThreadStatic] static int madeCount;
    [ThreadStatic] static bool noting;
    [ThreadStatic] static BEBehaviorShapeFromAttributes? stand;

    /// <summary>For tests: how many were put away and made again.</summary>
    internal static long Away, Back;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(transform, prefix: new HarmonyMethod(typeof(ClutterMeshesPatch), nameof(BeforeTransform)), postfix: new HarmonyMethod(typeof(ClutterMeshesPatch), nameof(AfterTransform)));
        harmony.Patch(draw, prefix: new HarmonyMethod(typeof(ClutterMeshesPatch), nameof(Draw)) { priority = Priority.First });
    }

    static void BeforeTransform(BEBehaviorShapeFromAttributes __instance, MeshData baseMesh, IShapeTypeProps cprops, out Source __state) =>
        __state = noting ? Look(__instance, baseMesh, cprops) : default;

    static void AfterTransform(BEBehaviorShapeFromAttributes __instance, MeshData baseMesh, IShapeTypeProps cprops, bool forceClone, MeshData __result, Source __state)
    {
        // Without a turn it is the mesh that all pieces share. And the main thread may have turned the piece just now.
        if (!noting || forceClone || __result == null || __result == baseMesh || Look(__instance, baseMesh, cprops) != __state) return;
        made ??= new (MeshData, Source)[2];
        if (madeCount < made.Length) made[madeCount++] = (__result, __state);
    }

    static Source Look(BEBehaviorShapeFromAttributes piece, MeshData mesh, IShapeTypeProps props) => new(mesh, props, piece.Blockentity, piece.clutterBlock,
        piece.offsetX, piece.offsetY, piece.offsetZ, piece.rotateX, piece.rotateY, piece.rotateZ, wrenchOf(piece));

    /// <summary>
    /// Does what the game's method does. What is made again stays in here, so the main thread can draw a falling piece at the same time.
    /// If this may not be used (any more), it only brings back what it had put away.
    /// </summary>
    static bool Draw(BEBehaviorShapeFromAttributes __instance, ITerrainMeshPool mesher, ref bool __result)
    {
        ref var nearPlace = ref meshOf(__instance);
        ref var farPlace = ref farMeshOf(__instance);
        if (!MF.Config.PutAwayClutterMeshes || !IsKnown(__instance.GetType()) || !code.IsUnchanged)
        {
            Bring(ref nearPlace);
            Bring(ref farPlace);
            return true;
        }
        try
        {
            noting = true;
            try { loadIfNeeded(__instance); }
            finally { noting = false; }
            var far = Volatile.Read(ref farPlace); // first, as the game does: it is made last
            var near = Volatile.Read(ref nearPlace);
            if (far == null) mesher.AddMeshData(Whole(near));
            else
            {
                mesher.AddMeshData(Whole(near), 2);
                mesher.AddMeshData(Whole(far), 3);
            }
            Put(ref nearPlace, near);
            Put(ref farPlace, far);
        }
        finally
        {
            if (made != null) Array.Clear(made);
            madeCount = 0;
        }
        __result = true;
        return false;
    }

    static MeshData? Whole(MeshData? mesh)
    {
        if (mesh is not PutAway away) return mesh;
        Interlocked.Increment(ref Back);
        return Make(away.Source);
    }

    static void Bring(ref MeshData? place)
    {
        if (Volatile.Read(ref place) is PutAway away) Interlocked.CompareExchange(ref place, Make(away.Source), away);
    }

    /// <summary>A new mesh that the main thread has set meanwhile stays.</summary>
    static void Put(ref MeshData? place, MeshData? mesh)
    {
        for (int i = 0; i < madeCount; i++)
        {
            if (made![i].Made != mesh) continue;
            Interlocked.CompareExchange(ref place, new PutAway(made[i].From), mesh);
            Interlocked.Increment(ref Away);
            return;
        }
    }

    /// <summary>The game's own code makes the copy, from a stand-in, as the piece itself may have been turned since and wait for its new mesh.</summary>
    internal static MeshData Make(in Source from)
    {
        var piece = stand ??= (BEBehaviorShapeFromAttributes)RuntimeHelpers.GetUninitializedObject(typeof(BEBehaviorShapeFromAttributes));
        piece.Blockentity = from.Entity;
        piece.clutterBlock = from.Block;
        (piece.offsetX, piece.offsetY, piece.offsetZ) = (from.OffsetX, from.OffsetY, from.OffsetZ);
        (piece.rotateX, piece.rotateZ) = (from.RotateX, from.RotateZ);
        setRotateY(piece, from.RotateY);
        wrenchOf(piece) = from.Wrench;
        try { return transformMesh(piece, from.Mesh, from.Props, false); }
        finally
        {
            piece.Blockentity = null!;
            piece.clutterBlock = null!;
        }
    }
}
