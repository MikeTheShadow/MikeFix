using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The game keeps the land on the graphics card in pools of 10 MB (14 MB and more without SSBOs), and every kind of block has its own, even if there are only a few of them around. They also keep that size
/// once they are empty. Here, the buffers of a pool start small, grow when a mesh wouldn't fit anymore, and shrink again when they have been far too large for a while.
/// The game's own bookkeeping doesn't change by that.
/// <para>Land that was unloaded leaves holes, which are only filled by something that fits into them: after some walking, half of a pool can be holes. When moving the meshes together would
/// make a pool half as large or less, the graphics card does so (<see cref="Pack"/>). Only with SSBOs, where the same index buffer fits any place in any pool.</para>
/// </summary>
internal static class MeshPoolsPatch
{
    /// <summary>A pool starts with this part of its full size, and doubles from there.</summary>
    internal const int Parts = 16;
    const long Patience = 10_000;

    /// <summary>How much of a pool really exists on the graphics card.</summary>
    sealed class Room
    {
        public int Vertices, Indices;
        /// <summary>All buffers are per corner, and can be replaced or copied.</summary>
        public bool Packable;
        /// <summary>It holds something other than whole faces in order, so it isn't packed anymore.</summary>
        public bool Odd;
        public long TooLargeSince;
        public required List<Part> Buffers;
    }

    /// <summary>One buffer of a pool. Those that can't change their size (<see cref="Fixed"/>) are replaced by a new one.</summary>
    sealed record Part(AccessTools.FieldRef<VAO, int> Id, bool OfIndices, int Stride, BufferUsageHint Use, bool Fixed);

    static readonly AccessTools.FieldRef<MeshDataPool, MeshRef> meshOf = AccessTools.FieldRefAccess<MeshDataPool, MeshRef>("modelRef");
    static readonly AccessTools.FieldRef<VAO, int> faces = Id(nameof(VAO.xyzVboId)), indices = Id(nameof(VAO.vboIdIndex));
    static readonly AccessTools.FieldRef<VAO, int>[] perVertex = [faces, Id(nameof(VAO.normalsVboId)), Id(nameof(VAO.uvVboId)), Id(nameof(VAO.rgbaVboId)), Id(nameof(VAO.flagsVboId)),
        Id(nameof(VAO.customDataFloatVboId)), Id(nameof(VAO.customDataIntVboId)), Id(nameof(VAO.customDataShortVboId)), Id(nameof(VAO.customDataByteVboId))];
    static readonly AccessTools.FieldRef<MeshDataPool, List<ModelDataPoolLocation>> meshesOf = AccessTools.FieldRefAccess<MeshDataPool, List<ModelDataPoolLocation>>("poolLocations");
    static readonly AccessTools.FieldRef<object, object?> slotsOf = AccessTools.FieldRefAccess<object?>(typeof(ModelDataPoolLocation), "Slots");
    static readonly AccessTools.FieldRef<object, int> slotOf = AccessTools.FieldRefAccess<int>(typeof(ModelDataPoolLocation), "Slot");
    static readonly AccessTools.FieldRef<object, int[]> startsOf = AccessTools.FieldRefAccess<int[]>(AccessTools.TypeByName("Vintagestory.API.Client.PoolCullData"), "indexStartBytes");
    static readonly ConditionalWeakTable<MeshDataPool, Room?> rooms = new();
    static readonly AccessTools.FieldRef<ClientPlatformWindows, bool> canBeFixed = AccessTools.FieldRefAccess<ClientPlatformWindows, bool>("supportsBufferStorage");
    static int next;

    static AccessTools.FieldRef<VAO, int> Id(string field) => AccessTools.FieldRefAccess<VAO, int>(field);

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(MeshDataPoolMasterManager), nameof(MeshDataPoolMasterManager.AddModelDataPool)), postfix: Mine(nameof(Added)));
        harmony.Patch(AccessTools.Method(typeof(MeshDataPool), "InsertAt"), prefix: Mine(nameof(MakeRoom)));
        harmony.Patch(AccessTools.Method(typeof(MeshDataPoolMasterManager), nameof(MeshDataPoolMasterManager.OnFrame)), postfix: Mine(nameof(LookAtOne)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(MeshPoolsPatch), name);

    /// <summary>A new pool, which is still empty.</summary>
    static void Added(MeshDataPool pool)
    {
        if (MF.Config.GrowMeshPools && pool.IsEmpty() && meshOf(pool) is VAO { Disposed: false } mesh && Know(pool, mesh) is { } room) Resize(pool, mesh, room, 0, 0);
    }

    /// <summary>From here on, we look after the size of this pool. Null if its buffers aren't built the way we know.</summary>
    static Room? Know(MeshDataPool pool, VAO mesh)
    {
        if (rooms.TryGetValue(pool, out var known)) return known;
        known = mesh.Persistent || Describe(mesh, pool) is not { } buffers ? null : new Room { Buffers = buffers, Vertices = pool.VerticesPoolSize, Indices = pool.IndicesPoolSize, Packable = !mesh.OwnsIndexBuffer && mesh.uvVboId == 0 };
        rooms.Add(pool, known);
        return known;
    }

    /// <summary>Null if a buffer isn't built the way we know.</summary>
    static List<Part>? Describe(VAO mesh, MeshDataPool pool)
    {
        List<Part> found = [];
        foreach (var id in perVertex)
        {
            if (id(mesh) == 0) continue;
            // The faces are only attached when they are drawn, if the shader fetches them itself. All others belong to the vertex array.
            if (Measure(id, mesh, pool.VerticesPoolSize, false) is not { } part || part.Fixed && !(id == faces && mesh.uvVboId == 0 && !mesh.OwnsIndexBuffer)) return null;
            found.Add(part);
        }
        // With SSBOs, all pools share one index buffer.
        if (mesh.OwnsIndexBuffer && mesh.vboIdIndex != 0 && mesh.vboIdIndex != ClientPlatformAbstract.singleIndexBufferId)
        {
            if (Measure(indices, mesh, pool.IndicesPoolSize, true) is not { Fixed: false } part) return null;
            found.Add(part);
        }
        return found;
    }

    static Part? Measure(AccessTools.FieldRef<VAO, int> id, VAO mesh, int count, bool ofIndices)
    {
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, id(mesh));
        GL.GetBufferParameter(BufferTarget.CopyWriteBuffer, BufferParameterName.BufferSize, out int bytes);
        GL.GetBufferParameter(BufferTarget.CopyWriteBuffer, BufferParameterName.BufferUsage, out int use);
        int isFixed = 0;
        // Asking a driver that doesn't know this would be an error. It can't have such buffers either.
        if (ScreenManager.Platform is ClientPlatformWindows platform && canBeFixed(platform)) GL.GetBufferParameter(BufferTarget.CopyWriteBuffer, BufferParameterName.BufferImmutableStorage, out isFixed);
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
        return count <= 0 || bytes <= 0 || bytes % count != 0 ? null : new Part(id, ofIndices, bytes / count, (BufferUsageHint)use, isFixed != 0);
    }

    /// <summary>Right before the game puts a mesh into a pool.</summary>
    static void MakeRoom(MeshDataPool __instance, MeshData modeldata, int indexPosition, int vertexPosition)
    {
        if (!rooms.TryGetValue(__instance, out var room) || room == null) return;
        int vertices = vertexPosition + modeldata.VerticesCount, wanted = indexPosition + modeldata.IndicesCount;
        // With SSBOs, a pool has no indices of its own. What is large enough already doesn't shrink here.
        if (vertices > room.Vertices || !room.Packable && wanted > room.Indices) Resize(__instance, (VAO)meshOf(__instance), room, Math.Max(vertices, room.Vertices), Math.Max(wanted, room.Indices));
    }

    /// <summary>One pool per frame: is it still far too large?</summary>
    static void LookAtOne(List<MeshDataPool> ___modelPools)
    {
        if (___modelPools.Count == 0) return;
        if (++next >= ___modelPools.Count) next = 0;
        var pool = ___modelPools[next];
        if (pool == null || meshOf(pool) is not VAO { Disposed: false } mesh || (MF.Config.GrowMeshPools ? Know(pool, mesh) : rooms.TryGetValue(pool, out var known) ? known : null) is not { } room) return;
        bool grow = !MF.Config.GrowMeshPools && (room.Vertices < pool.VerticesPoolSize || !room.Packable && room.Indices < pool.IndicesPoolSize);
        bool pack = MF.Config.GrowMeshPools && MF.Config.PackMeshPools && room.Packable && !room.Odd && pool.UsedVertices < pool.verticesPosition && WorthPacking(room.Vertices, pool.UsedVertices, pool.VerticesPoolSize);
        if (!grow && !pack && !(MF.Config.GrowMeshPools && TooLarge(room.Vertices, pool.verticesPosition, pool.VerticesPoolSize) && (room.Packable || TooLarge(room.Indices, pool.indicesPosition, pool.IndicesPoolSize))))
        {
            room.TooLargeSince = 0;
            return;
        }
        long now = Environment.TickCount64;
        if (!grow && room.TooLargeSince == 0) room.TooLargeSince = now;
        else if (grow || now - room.TooLargeSince > Patience)
        {
            if (!pack) Resize(pool, mesh, room, pool.verticesPosition, pool.indicesPosition);
            // Something in this pool isn't as we know it, so leave it as it is.
            else if (!Pack(pool, mesh, room)) room.Odd = true;
        }
    }

    /// <summary>A little more than needed, or the next mesh would make it grow again.</summary>
    static int WithReserve(int used, int full) => (int)Math.Min(full, used * 9L / 8);

    internal static bool WorthPacking(int room, int used, int full) => Size(WithReserve(used, full), full) is var size && size < room && size <= room / 2 + Rounding;

    /// <summary>Moves all meshes of a pool together, in their order, into smaller buffers.</summary>
    static bool Pack(MeshDataPool pool, VAO mesh, Room room)
    {
        var meshes = meshesOf(pool);
        if (Runs(meshes) is not { } runs) return false;
        int used = 0;
        foreach (var (_, count) in runs) used += count;
        if (used != pool.UsedVertices) return false;
        foreach (var one in meshes) if (slotsOf(one) is not { } slots || startsOf(slots)[slotOf(one)] != one.IndicesStart * 4) return false;

        int size = Size(WithReserve(used, pool.VerticesPoolSize), pool.VerticesPoolSize);
        foreach (var part in room.Buffers) Rebuild(ref part.Id(mesh), part, size, runs, used);
        int at = 0;
        foreach (var one in meshes)
        {
            int count = one.VerticesEnd - one.VerticesStart;
            (one.VerticesStart, one.VerticesEnd, one.IndicesStart, one.IndicesEnd) = (at, at + count, at / 4 * 6, (at + count) / 4 * 6);
            startsOf(slotsOf(one)!)[slotOf(one)] = one.IndicesStart * 4;
            at += count;
        }
        (pool.verticesPosition, pool.indicesPosition, pool.CurrentFragmentation) = (used, used / 4 * 6, 0);
        (room.Vertices, room.Indices, room.TooLargeSince) = (size, pool.IndicesPoolSize, 0);
        return true;
    }

    /// <summary>The used stretches of a pool, from front to back. Null if the meshes aren't made of whole faces, aren't in order or overlap.</summary>
    internal static List<(int From, int Count)>? Runs(List<ModelDataPoolLocation> meshes)
    {
        List<(int From, int Count)> runs = [];
        int end = 0;
        foreach (var one in meshes)
        {
            int from = one.VerticesStart, count = one.VerticesEnd - from;
            if (from < end || count < 0 || from % 4 != 0 || count % 4 != 0 || one.IndicesStart != from / 4 * 6 || one.IndicesEnd != one.VerticesEnd / 4 * 6) return null;
            if (runs.Count > 0 && from == end) runs[^1] = (runs[^1].From, runs[^1].Count + count);
            else runs.Add((from, count));
            end = from + count;
        }
        return runs;
    }

    static void Rebuild(ref int buffer, Part part, int vertices, List<(int From, int Count)> runs, int used)
    {
        int packed = GL.GenBuffer();
        nint size = (nint)vertices * part.Stride, keep = (nint)used * part.Stride, to = 0;
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, packed);
        if (part.Fixed) GL.BufferStorage(BufferTarget.CopyWriteBuffer, size, IntPtr.Zero, BufferStorageFlags.DynamicStorageBit);
        else GL.BufferData(BufferTarget.CopyWriteBuffer, keep, IntPtr.Zero, BufferUsageHint.StreamCopy);
        GL.BindBuffer(BufferTarget.CopyReadBuffer, buffer);
        foreach (var (from, count) in runs)
        {
            nint bytes = (nint)count * part.Stride;
            GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer, (nint)from * part.Stride, to, bytes);
            to += bytes;
        }
        GL.BindBuffer(BufferTarget.CopyReadBuffer, 0);
        if (part.Fixed)
        {
            GL.DeleteBuffer(buffer);
            buffer = packed;
        }
        else
        {
            GL.BindBuffer(BufferTarget.CopyWriteBuffer, buffer);
            GL.BufferData(BufferTarget.CopyWriteBuffer, size, IntPtr.Zero, part.Use);
            Copy(packed, keep);
            GL.DeleteBuffer(packed);
        }
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
    }

    /// <summary>Four times as much as needed, or empty and not at its smallest.</summary>
    internal static bool TooLarge(int room, int used, int full) => Size(used, full) is var size && size < room && (used == 0 || size <= room / 4 + Rounding);

    /// <summary>Sizes are rounded up to this, so half the size can be a little more than half.</summary>
    const int Rounding = 12;

    /// <summary>The smallest size for this much: 1/16 of the full one, 1/8, 1/4, a half or all. Always whole faces.</summary>
    internal static int Size(int needed, int full)
    {
        for (int parts = Parts; parts > 1; parts /= 2)
        {
            int size = (full + parts * Rounding - 1) / (parts * Rounding) * Rounding;
            if (size < full && needed <= size) return size;
        }
        return full;
    }

    static void Resize(MeshDataPool pool, VAO mesh, Room room, int vertices, int wanted)
    {
        bool all = !MF.Config.GrowMeshPools;
        int newVertices = all ? pool.VerticesPoolSize : Size(vertices, pool.VerticesPoolSize), newIndices = all ? pool.IndicesPoolSize : Size(wanted, pool.IndicesPoolSize);
        foreach (var part in room.Buffers)
        {
            int before = part.OfIndices ? room.Indices : room.Vertices, after = part.OfIndices ? newIndices : newVertices;
            int used = Math.Min(part.OfIndices ? pool.indicesPosition : pool.verticesPosition, Math.Min(before, after));
            if (before != after) Resize(ref part.Id(mesh), part, (nint)after * part.Stride, (nint)used * part.Stride);
        }
        (room.Vertices, room.Indices, room.TooLargeSince) = (newVertices, newIndices, 0);
    }

    static void Resize(ref int buffer, Part part, nint size, nint keep)
    {
        if (part.Fixed)
        {
            int larger = GL.GenBuffer();
            GL.BindBuffer(BufferTarget.CopyWriteBuffer, larger);
            GL.BufferStorage(BufferTarget.CopyWriteBuffer, size, IntPtr.Zero, BufferStorageFlags.DynamicStorageBit);
            Copy(buffer, keep);
            GL.DeleteBuffer(buffer);
            buffer = larger;
        }
        else
        {
            // The vertex array knows this buffer by its number, so it has to stay the same one.
            int aside = 0;
            if (keep > 0)
            {
                aside = GL.GenBuffer();
                GL.BindBuffer(BufferTarget.CopyWriteBuffer, aside);
                GL.BufferData(BufferTarget.CopyWriteBuffer, keep, IntPtr.Zero, BufferUsageHint.StreamCopy);
                Copy(buffer, keep);
            }
            GL.BindBuffer(BufferTarget.CopyWriteBuffer, buffer);
            GL.BufferData(BufferTarget.CopyWriteBuffer, size, IntPtr.Zero, part.Use);
            if (aside != 0)
            {
                Copy(aside, keep);
                GL.DeleteBuffer(aside);
            }
        }
        GL.BindBuffer(BufferTarget.CopyWriteBuffer, 0);
    }

    /// <summary>Within the graphics card, into the buffer that is bound for writing.</summary>
    static void Copy(int from, nint bytes)
    {
        if (bytes == 0) return;
        GL.BindBuffer(BufferTarget.CopyReadBuffer, from);
        GL.CopyBufferSubData(BufferTarget.CopyReadBuffer, BufferTarget.CopyWriteBuffer, IntPtr.Zero, IntPtr.Zero, bytes);
        GL.BindBuffer(BufferTarget.CopyReadBuffer, 0);
    }
}
