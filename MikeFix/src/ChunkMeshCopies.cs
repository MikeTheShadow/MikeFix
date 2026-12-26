using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Client;

namespace MikeFix;

/// <summary>
/// A chunk's mesh is built in large buffers that are used again for every chunk, and then copied. The game copies the used part of
/// most of them, but the whole of those for tints, water and the like, up to a megabyte for each piece of a chunk.
/// </summary>
internal static class ChunkMeshCopiesPatch
{
    /// <summary>Another mod's patch on these would find the buffers missing.</summary>
    static readonly GameMethod code = new(nameof(MikeFixConfig.TrimChunkMeshCopies), AccessTools.Method(typeof(MeshData), nameof(MeshData.CloneUsingRecycler)), AccessTools.Method(typeof(MeshData), nameof(MeshData.Clone)), AccessTools.Method(typeof(MeshData), "CloneExtraData"));

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(Vintagestory.Client.NoObf.ChunkTesselator), "populateTesselatedChunkPart") ?? throw new MissingMethodException("ChunkTesselator.populateTesselatedChunkPart"),
            transpiler: new HarmonyMethod(typeof(ChunkMeshCopiesPatch), nameof(Change)));

    static IEnumerable<CodeInstruction> Change(IEnumerable<CodeInstruction> instructions)
    {
        var copy = AccessTools.Method(typeof(MeshData), nameof(MeshData.CloneUsingRecycler));
        var code = instructions.ToList();
        var calls = code.Where(c => c.Calls(copy)).ToList();
        if (calls.Count != 4) throw new InvalidOperationException($"expected 4 copies of meshes, found {calls.Count}");
        foreach (var call in calls) (call.opcode, call.operand) = (OpCodes.Call, AccessTools.Method(typeof(ChunkMeshCopiesPatch), nameof(Copy)));
        return code;
    }

    /// <summary>
    /// The buffers belong to the thread that builds the mesh, which is the one that gets here. They are taken out while the game
    /// copies everything else.
    /// </summary>
    internal static MeshData Copy(MeshData mesh)
    {
        if (!MF.Config.TrimChunkMeshCopies || !code.IsUnchanged) return mesh.CloneUsingRecycler();
        var (ints, floats, shorts, bytes) = (mesh.CustomInts?.Values, mesh.CustomFloats?.Values, mesh.CustomShorts?.Values, mesh.CustomBytes?.Values);
        MeshData copy;
        try
        {
            if (ints != null) mesh.CustomInts!.Values = null;
            if (floats != null) mesh.CustomFloats!.Values = null;
            if (shorts != null) mesh.CustomShorts!.Values = null;
            if (bytes != null) mesh.CustomBytes!.Values = null;
            copy = mesh.CloneUsingRecycler();
        }
        finally
        {
            if (ints != null) mesh.CustomInts!.Values = ints;
            if (floats != null) mesh.CustomFloats!.Values = floats;
            if (shorts != null) mesh.CustomShorts!.Values = shorts;
            if (bytes != null) mesh.CustomBytes!.Values = bytes;
        }
        Fill(copy.CustomInts, ints, mesh.VerticesCount);
        Fill(copy.CustomFloats, floats, mesh.VerticesCount);
        Fill(copy.CustomShorts, shorts, mesh.VerticesCount);
        Fill(copy.CustomBytes, bytes, mesh.VerticesCount);
        return copy;
    }

    /// <summary>
    /// The game reads up to two values for every corner, even if a mod's block added fewer than that, so there have to be as many.
    /// </summary>
    static void Fill<T>(CustomMeshDataPart<T>? part, T[]? values, int corners)
    {
        if (part == null || values == null) return;
        int used = Math.Max(Math.Max(part.Count, part.AllocationSize), 2 * corners);
        part.Values = used >= values.Length ? (T[])values.Clone() : values.AsSpan(0, used).ToArray();
    }
}
