using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.Common.Database;

namespace MikeFix;

/// <summary>
/// The game builds the meshes of all chunks on one thread, and spends more than half of that time on collecting the
/// blocks and light of a chunk and its neighbours and on finding visible faces. Here, a few helper threads do that for the
/// next chunks in the queue. The game's thread still takes the chunks in its own order, picks up what is ready and
/// builds the mesh, so all code of mods that adds to it runs where it always did. When something near a chunk has
/// changed since it was read, or anything else doesn't fit, the game's own code runs as if this weren't here.
/// </summary>
internal static class ChunkMeshesPatch
{
    static readonly AccessTools.FieldRef<ChunkTesselatorManager, ClientMain> gameOfManager = AccessTools.FieldRefAccess<ChunkTesselatorManager, ClientMain>("game");
    static readonly AccessTools.FieldRef<ChunkTesselator, ClientMain> gameOf = AccessTools.FieldRefAccess<ChunkTesselator, ClientMain>("game");
    static readonly AccessTools.FieldRef<ChunkTesselator, Block[]> blocksExtOf = AccessTools.FieldRefAccess<ChunkTesselator, Block[]>("currentChunkBlocksExt");
    static readonly AccessTools.FieldRef<ChunkTesselator, Block[]> fluidsExtOf = AccessTools.FieldRefAccess<ChunkTesselator, Block[]>("currentChunkFluidBlocksExt");
    static readonly AccessTools.FieldRef<ChunkTesselator, int[]> lightExtOf = AccessTools.FieldRefAccess<ChunkTesselator, int[]>("currentChunkRgbsExt");
    static readonly AccessTools.FieldRef<ChunkTesselator, byte[]> facesOf = AccessTools.FieldRefAccess<ChunkTesselator, byte[]>("currentChunkDraw32");
    static readonly AccessTools.FieldRef<ChunkTesselator, byte[]> fluidFacesOf = AccessTools.FieldRefAccess<ChunkTesselator, byte[]>("currentChunkDrawFluids");
    static readonly AccessTools.FieldRef<ChunkTesselator, ClientChunk[]> nearbyOf = AccessTools.FieldRefAccess<ChunkTesselator, ClientChunk[]>("chunksNearby");
    static readonly AccessTools.FieldRef<ChunkTesselator, Block[]> blockListOf = AccessTools.FieldRefAccess<ChunkTesselator, Block[]>("blocksFast");
    static readonly AccessTools.FieldRef<ChunkTesselator, ColorUtil.LightUtil> lightOf = AccessTools.FieldRefAccess<ChunkTesselator, ColorUtil.LightUtil>("lightConverter");
    static readonly AccessTools.FieldRef<ClientMain, UniqueQueue<long>> urgentOf = AccessTools.FieldRefAccess<ClientMain, UniqueQueue<long>>("dirtyChunksPriority");
    static readonly AccessTools.FieldRef<ClientMain, object> urgentLockOf = AccessTools.FieldRefAccess<ClientMain, object>("dirtyChunksPriorityLock");
    static readonly AccessTools.FieldRef<ClientMain, UniqueQueue<long>> queueOf = AccessTools.FieldRefAccess<ClientMain, UniqueQueue<long>>("dirtyChunks");
    static readonly AccessTools.FieldRef<ClientMain, object> queueLockOf = AccessTools.FieldRefAccess<ClientMain, object>("dirtyChunksLock");
    static readonly AccessTools.FieldRef<ClientChunk, bool> fromServer = AccessTools.FieldRefAccess<ClientChunk, bool>("loadedFromServer");
    static readonly AccessTools.FieldRef<ClientChunk, bool> needsSunlight = AccessTools.FieldRefAccess<ClientChunk, bool>("shouldSunRelight");
    static readonly AccessTools.FieldRef<WorldChunk, object> packLockOf = AccessTools.FieldRefAccess<WorldChunk, object>("packUnpackLock");
    static readonly AccessTools.FieldRef<WorldChunk, ChunkData?> dataOf = AccessTools.FieldRefAccess<WorldChunk, ChunkData?>("chunkdata");
    static readonly Action<ClientWorldMap, ClientChunk[], int, int, int> getNeighbours =
        AccessTools.MethodDelegate<Action<ClientWorldMap, ClientChunk[], int, int, int>>(AccessTools.Method(typeof(ClientWorldMap), "GetNeighbouringChunks"));
    static readonly System.Func<ClientWorldMap, long, ClientChunk?> getChunk =
        AccessTools.MethodDelegate<System.Func<ClientWorldMap, long, ClientChunk?>>(AccessTools.Method(typeof(ClientWorldMap), "GetClientChunk", [typeof(long)]));

    static readonly int helpers = Math.Clamp(Environment.ProcessorCount / 4, 0, 4);

    /// <summary>Set while chunks are being prepared and for a few seconds after, so that it doesn't keep a closed world in memory.</summary>
    static volatile Preparer? active;
    static readonly object activeLock = new();
    /// <summary>Whether to work in this world; other worlds may have other mods.</summary>
    static readonly ConditionalWeakTable<ClientMain, StrongBox<bool>> usable = new();

    /// <summary>For tests: also run the game's code and compare.</summary>
    internal static bool Check;
    internal static long Used, UsedFaces, NotReady, Outdated, Failed, Compared, Different;

    static MethodInfo Method(Type type, string name, Type[]? parameters = null) =>
        AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.Name, name);

    static MethodInfo[] Replaced =>
    [
        Method(typeof(ChunkTesselator), "BuildExtendedChunkData"),
        Method(typeof(ChunkTesselator), nameof(ChunkTesselator.CalculateVisibleFaces)),
        Method(typeof(ChunkTesselator), nameof(ChunkTesselator.CalculateVisibleFaces_Fluids)),
    ];

    public static void Apply(Harmony harmony)
    {
        if (helpers == 0) return;
        HarmonyMethod Mine(string name) => new(typeof(ChunkMeshesPatch), name);

        // What discards comes first: if one of these is missing, nothing may be prepared.
        harmony.Patch(Method(typeof(ClientWorldMap), nameof(ClientWorldMap.MarkChunkDirty)), prefix: Mine(nameof(BeforeMark)));
        harmony.Patch(Method(typeof(ClientWorldMap), nameof(ClientWorldMap.SetChunkDirty)), prefix: Mine(nameof(BeforeSetDirty)));
        harmony.Patch(Method(typeof(ClientChunk), nameof(ClientChunk.FinishLightDoubleBuffering)), postfix: Mine(nameof(AfterLight)));
        harmony.Patch(Method(typeof(TerrainIlluminator), nameof(TerrainIlluminator.SunRelightChunk), [typeof(ClientChunk), typeof(ChunkPos)]), postfix: Mine(nameof(AfterSunlight)));

        var replaced = Replaced;
        harmony.Patch(replaced[0], prefix: Mine(nameof(BeforeCollecting)), postfix: Mine(nameof(AfterCollecting)));
        harmony.Patch(replaced[1], prefix: Mine(nameof(BeforeFaces)), postfix: Mine(nameof(AfterFaces)));
        harmony.Patch(replaced[2], prefix: Mine(nameof(BeforeFluidFaces)), postfix: Mine(nameof(AfterFluidFaces)));
        harmony.Patch(Method(typeof(ChunkTesselatorManager), nameof(ChunkTesselatorManager.TesselateChunk)), prefix: Mine(nameof(BeforeChunk)));
    }

    /// <summary>If another mod changes how the game does this, leave it to the game and that mod.</summary>
    static bool Usable(ClientMain game) => usable.GetValue(game, _ =>
    {
        var others = Replaced.SelectMany(m => Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>())
            .Where(o => !o.StartsWith("mikefix", StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
        if (others.Length > 0) game.Logger.Notification("[MikeFix] Chunk meshes are prepared by the game alone, because another mod changes that: {0}", string.Join(", ", others));
        return new StrongBox<bool>(others.Length == 0);
    }).Value;

    // Discarding what has changed ----------------------------------------------------------------------

    static void BeforeMark(int cx, int cy, int cz) => active?.Changed(cx, cy, cz);

    static void BeforeSetDirty(ClientWorldMap __instance, long index3d)
    {
        if (active is not { } preparer) return;
        var pos = __instance.ChunkPosFromChunkIndex3D(index3d);
        preparer.Changed(pos.X, pos.InternalY, pos.Z);
    }

    static void AfterLight(ClientChunk __instance) => active?.Changed(__instance);

    static void AfterSunlight() => active?.EverythingChanged();

    // The game's mesh thread ---------------------------------------------------------------------------

    static void BeforeChunk(ChunkTesselatorManager __instance, int chunkX, int chunkY, int chunkZ)
    {
        if (!MF.Config.PrepareChunkMeshesInParallel) return;
        var game = gameOfManager(__instance);
        if (!Usable(game)) return;
        var preparer = active;
        if (preparer?.Game != game)
        {
            // A single changed block isn't worth starting helpers for.
            if (queueOf(game).Count + urgentOf(game).Count < 2) return;
            lock (activeLock) active = preparer = new Preparer(game);
        }
        preparer.LookAhead((chunkX, chunkY, chunkZ));
        // The last helper to end lets go of the world. If none was needed, nobody else would.
        if (!preparer.HasHelpers) preparer.LetGo();
    }

    static bool BeforeCollecting(ChunkTesselator __instance, int chunkX, int chunkY, int chunkZ, bool skipChunkCenter)
    {
        if (active is not { } preparer || preparer.Tesselator != __instance) return true;
        return !preparer.TakeUp(chunkX, chunkY, chunkZ, skipChunkCenter) || Check;
    }

    static bool BeforeFluidFaces(ChunkTesselator __instance, ref bool __result)
    {
        if (InUse(__instance) is not { HasFaces: true } slot || Check) return true;
        Buffer.BlockCopy(slot.Snapshot.FluidFaces, 0, fluidFacesOf(__instance), 0, ChunkSnapshot.Inner);
        __result = slot.Snapshot.AnyFluids;
        return false;
    }

    static bool BeforeFaces(ChunkTesselator __instance, ref bool __result)
    {
        if (InUse(__instance) is not { HasFaces: true } slot || Check) return true;
        Buffer.BlockCopy(slot.Snapshot.Faces, 0, facesOf(__instance), 0, ChunkSnapshot.Inner);
        __result = slot.Snapshot.AnyBlocks;
        UsedFaces++;
        return false;
    }

    static Slot? InUse(ChunkTesselator tesselator) => active is { } preparer && preparer.Tesselator == tesselator ? preparer.InUse : null;

    static void AfterCollecting(ChunkTesselator __instance)
    {
        if (!Check || InUse(__instance) is not { } slot) return;
        Compare(slot, slot.Snapshot.Blocks.AsSpan().SequenceEqual(blocksExtOf(__instance)) && slot.Snapshot.Fluids.AsSpan().SequenceEqual(fluidsExtOf(__instance))
            && slot.Snapshot.Light.AsSpan().SequenceEqual(lightExtOf(__instance)));
    }

    static void AfterFluidFaces(ChunkTesselator __instance, bool __result)
    {
        if (!Check || InUse(__instance) is not { HasFaces: true } slot) return;
        Compare(slot, __result == slot.Snapshot.AnyFluids && slot.Snapshot.FluidFaces.AsSpan().SequenceEqual(fluidFacesOf(__instance)));
    }

    static void AfterFaces(ChunkTesselator __instance, bool __result)
    {
        // Read once: the last helper to end sets it to null, also just now.
        if (active is not { } preparer || preparer.Tesselator != __instance || preparer.InUse is not { } slot) return;
        if (Check && slot.HasFaces) Compare(slot, __result == slot.Snapshot.AnyBlocks && slot.Snapshot.Faces.AsSpan().SequenceEqual(facesOf(__instance)));
        preparer.PutBack();
    }

    static void Compare(Slot slot, bool same)
    {
        // A change since then would have been built anew by the game as well.
        if (slot.Outdated) return;
        Compared++;
        if (!same) Different++;
    }

    // Preparing ----------------------------------------------------------------------------------------

    internal enum Stage { Free, Waiting, Working, Ready, InUse }

    /// <summary>One chunk being prepared, with its buffers (about 0.9 MB), which are used again and again.</summary>
    internal sealed class Slot
    {
        public ChunkSnapshot Snapshot => snapshot ??= new();
        ChunkSnapshot? snapshot;
        public readonly ClientChunk?[] Around = new ClientChunk?[27];
        public int X, Y, Z;
        /// <summary>Changed under the preparer's lock only.</summary>
        public Stage Stage;
        public bool HasFaces;
        volatile bool outdated;

        public bool Outdated { get => outdated; set => outdated = value; }
        public bool Is(int x, int y, int z) => X == x && Y == y && Z == z;
        public bool Near(int x, int y, int z) => Math.Abs(X - x) <= 1 && Math.Abs(Y - y) <= 1 && Math.Abs(Z - z) <= 1;
    }

    /// <summary>The slots and their life: wanted, worked on by a helper, taken up by the game's thread or discarded.</summary>
    internal class Slots(int count, int helpers, Action<Slot> prepare)
    {
        const int IdleMs = 3000, LongestWaitMs = 250;
        readonly Slot[] slots = [.. Enumerable.Range(0, count).Select(_ => new Slot())];
        /// <summary>For chunks the game's thread reads itself because no helper got to them in time.</summary>
        readonly Slot spare = new();
        int alive;

        public int Count => slots.Length;
        public Slot? InUse { get; private set; }

        public bool HasHelpers
        {
            get { lock (slots) return alive > 0; }
        }

        /// <summary>Whether so few are left that it is worth looking for more.</summary>
        public bool RunningLow
        {
            get { lock (slots) return slots.Count(s => s.Stage is Stage.Waiting or Stage.Working or Stage.Ready) <= slots.Length / 2; }
        }

        /// <summary>Prepares these chunks, in this order, and gives up those that are no longer among them.</summary>
        /// <param name="current">The chunk the game's thread is about to take up. It has left the queue already, but what was prepared for it is needed now.</param>
        public void Want(List<(int X, int Y, int Z)> chunks, (int X, int Y, int Z)? current = null)
        {
            lock (slots)
            {
                foreach (var slot in slots)
                {
                    if (slot.Stage is Stage.Waiting or Stage.Ready && (slot.Outdated
                        || !(slot.Stage == Stage.Ready && (slot.X, slot.Y, slot.Z) == current) && !chunks.Contains((slot.X, slot.Y, slot.Z)))) Free(slot); // what nobody has begun comes too late for it
                }
                foreach (var (x, y, z) in chunks)
                {
                    if (slots.Any(s => s.Stage != Stage.Free && s.Is(x, y, z))) continue;
                    if (slots.FirstOrDefault(s => s.Stage == Stage.Free) is not { } slot) break;
                    // In this order: a change seen by the new position must not be forgotten again.
                    slot.Outdated = false;
                    (slot.X, slot.Y, slot.Z) = (x, y, z);
                    slot.HasFaces = false;
                    slot.Stage = Stage.Waiting;
                }
                if (!slots.Any(s => s.Stage == Stage.Waiting)) return;
                for (; alive < helpers; alive++) new Thread(Help) { IsBackground = true, Name = "mikefix-chunks" }.Start();
                Monitor.PulseAll(slots);
            }
        }

        /// <summary>The prepared chunk, or null if the game has to do it. A helper that is at it just now is waited for.</summary>
        public Slot? Take(int x, int y, int z)
        {
            lock (slots)
            {
                if (slots.FirstOrDefault(s => s.Stage != Stage.Free && s.Is(x, y, z)) is not { } slot)
                {
                    NotReady++;
                    return null;
                }
                long until = Environment.TickCount64 + LongestWaitMs;
                while (slot.Stage == Stage.Working && !slot.Outdated && until - Environment.TickCount64 is > 0 and var left) Monitor.Wait(slots, (int)left);
                if (slot.Stage == Stage.Ready && !slot.Outdated)
                {
                    slot.Stage = Stage.InUse;
                    return InUse = slot;
                }
                if (slot.Outdated) Outdated++; else NotReady++;
                if (slot.Stage == Stage.Working) slot.Outdated = true; // freed by its helper
                else Free(slot);
                return null;
            }
        }

        /// <summary>Prepares a chunk on the calling thread. Even without helpers that is faster than the game's way.</summary>
        public Slot? Now(int x, int y, int z)
        {
            spare.Outdated = false;
            (spare.X, spare.Y, spare.Z) = (x, y, z);
            spare.HasFaces = false;
            try { prepare(spare); }
            catch (Exception e)
            {
                Report(e);
                Array.Clear(spare.Around);
                return null;
            }
            return InUse = spare;
        }

        public void PutBack()
        {
            if (InUse is not { } slot) return;
            lock (slots) Free(slot);
            InUse = null;
        }

        static void Free(Slot slot)
        {
            slot.Stage = Stage.Free;
            Array.Clear(slot.Around);
        }

        public void Changed(int x, int y, int z)
        {
            // The change must be visible to helpers before the positions are read, else both could miss each other.
            Interlocked.MemoryBarrier();
            foreach (var slot in slots) if (slot.Near(x, y, z)) slot.Outdated = true;
            if (spare.Near(x, y, z)) spare.Outdated = true;
        }

        public void Changed(ClientChunk chunk)
        {
            Interlocked.MemoryBarrier();
            foreach (var slot in slots) if (Array.IndexOf(slot.Around, chunk) >= 0) slot.Outdated = true;
            if (Array.IndexOf(spare.Around, chunk) >= 0) spare.Outdated = true;
        }

        public void EverythingChanged()
        {
            Interlocked.MemoryBarrier();
            foreach (var slot in slots) slot.Outdated = true;
            spare.Outdated = true;
        }

        void Help()
        {
            while (true)
            {
                Slot? slot;
                lock (slots)
                {
                    while ((slot = slots.FirstOrDefault(s => s.Stage == Stage.Waiting)) == null)
                    {
                        if (Monitor.Wait(slots, IdleMs)) continue;
                        if (--alive == 0) Idle();
                        return;
                    }
                    slot.Stage = Stage.Working;
                }
                bool worked = false;
                try
                {
                    if (!slot.Outdated) prepare(slot);
                    worked = !slot.Outdated;
                }
                catch (Exception e) { Report(e); }
                lock (slots)
                {
                    if (worked) slot.Stage = Stage.Ready;
                    else Free(slot);
                    Monitor.PulseAll(slots);
                }
            }
        }

        /// <summary>All helpers have ended for lack of work.</summary>
        protected virtual void Idle() { }

        protected virtual void Report(Exception e) { }
    }

    internal sealed class Preparer : Slots
    {
        const int Ahead = 16;

        public readonly ClientMain Game;
        readonly List<(int, int, int)> next = [];
        readonly List<long> queued = [];
        readonly Vec3i pos = new();
        bool reported;

        public ChunkTesselator Tesselator => Game.TerrainChunkTesselator;

        public Preparer(ClientMain game) : base(Ahead, helpers, slot => Prepare(game, slot)) => Game = game;

        /// <summary>Has the chunks prepared that the game's thread will come to next.</summary>
        public void LookAhead((int, int, int) current)
        {
            if (!RunningLow) return;
            next.Clear();
            Collect(urgentLockOf(Game), urgentOf(Game));
            Collect(queueLockOf(Game), queueOf(Game));
            if (next.Count > 0) Want(next, current);
        }

        void Collect(object queueLock, UniqueQueue<long> queue)
        {
            // The game queues chunks while it holds the lock of all chunks. So that lock must not be waited for with the queue held,
            // or both would wait for each other forever: only copy here, and look the chunks up below.
            // Many chunks are only air and take no time, so look a bit further.
            queued.Clear();
            lock (queueLock)
            {
                foreach (long key in queue)
                {
                    if (queued.Count == Ahead * 4) break;
                    queued.Add(key);
                }
            }
            foreach (long key in queued)
            {
                if (next.Count == Ahead) return;
                if (key < 0) continue; // only the edge
                var map = Game.WorldMap;
                MapUtil.PosInt3d(key, map.index3dMulX, map.index3dMulZ, pos);
                if (pos.Y < map.ChunkMapSizeY && getChunk(map, key) is { Empty: false } chunk && fromServer(chunk) && !needsSunlight(chunk)) next.Add((pos.X, pos.Y, pos.Z));
            }
        }

        static void Prepare(ClientMain game, Slot slot)
        {
            var tesselator = game.TerrainChunkTesselator;
            var blocks = blockListOf(tesselator);
            var light = lightOf(tesselator);
            getNeighbours(game.WorldMap, slot.Around!, slot.X, slot.Y, slot.Z);
            Interlocked.MemoryBarrier();
            for (int i = 0; i < 27; i++)
            {
                var chunk = slot.Around[i]!;
                // Data is only ever freed under this lock.
                lock (packLockOf(chunk))
                {
                    if (chunk.Disposed) throw new ObjectDisposedException("chunk");
                    chunk.Unpack();
                    slot.Snapshot.Read(i, dataOf(chunk)!, blocks, game.Blocks.Count, light);
                }
                if (slot.Outdated) return;
            }
            slot.HasFaces = slot.Snapshot.FindFaces(blocks[0]);
        }

        /// <summary>Hands the game's thread what was prepared for this chunk. False if the game has to do it itself.</summary>
        public bool TakeUp(int x, int y, int z, bool edgeOnly)
        {
            PutBack();
            if (edgeOnly || y >= Game.WorldMap.ChunkMapSizeY) return false;
            var slot = Take(x, y, z);
            if (slot != null)
            {
                var nearby = nearbyOf(Tesselator);
                getNeighbours(Game.WorldMap, nearby, x, y, z);
                if (!nearby.AsSpan().SequenceEqual(slot.Around) || slot.Outdated)
                {
                    Outdated++;
                    PutBack();
                    slot = null;
                }
            }
            if (slot != null) Used++;
            else if ((slot = Now(x, y, z)) == null) return false;
            // A change while it is being read here is no different from one while the game's code is reading: the chunk is built again.
            if (slot.Outdated && !slot.HasFaces)
            {
                PutBack();
                return false;
            }
            if (Check) return true;
            Array.Copy(slot.Snapshot.Blocks, blocksExtOf(Tesselator), ChunkSnapshot.Cells);
            Array.Copy(slot.Snapshot.Fluids, fluidsExtOf(Tesselator), ChunkSnapshot.Cells);
            Array.Copy(slot.Snapshot.Light, lightExtOf(Tesselator), ChunkSnapshot.Cells);
            return true;
        }

        protected override void Idle() => LetGo();

        public void LetGo()
        {
            lock (activeLock) if (active == this) active = null;
        }

        protected override void Report(Exception e)
        {
            Interlocked.Increment(ref Failed);
            if (reported || e is ObjectDisposedException) return;
            reported = true;
            Game.Logger.Notification("[MikeFix] A chunk couldn't be prepared, so the game does it itself: {0}", e);
        }
    }
}
