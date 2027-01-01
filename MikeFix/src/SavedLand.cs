using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// The game asks for land ring by ring around the player, 16 columns per tick, and starts the next ring only once the
/// last one was loaded and sent. In singleplayer, this asks for the rings ahead at once, but only for land that is
/// saved and finished. It stops at the first ring that has, or touches, anything else: generating land and the order it
/// is generated in stay entirely the game's.
/// </summary>
internal static class SavedLandPatch
{
    /// <summary>Per server tick, so that the main thread doesn't have to take in everything in a single tick.</summary>
    const int MostPerTick = 64;

    static readonly Type sending = AccessTools.TypeByName("Vintagestory.Server.ServerSystemSendChunks");
    static readonly AccessTools.FieldRef<object, ServerMain> serverOfSending = AccessTools.FieldRefAccess<ServerMain>(sending, "server");
    static readonly AccessTools.FieldRef<object, ServerMain> serverOfSupply = AccessTools.FieldRefAccess<ServerMain>(ChunkThreadRestPatch.System, "server");
    static readonly AccessTools.FieldRef<object, ChunkServerThread> threadOf = AccessTools.FieldRefAccess<ChunkServerThread>(ChunkThreadRestPatch.System, "chunkthread");
    static readonly AccessTools.FieldRef<ChunkServerThread, GameDatabase> databaseOf = AccessTools.FieldRefAccess<ChunkServerThread, GameDatabase>("gameDatabase");
    static readonly AccessTools.FieldRef<ServerMain, UniqueQueue<ClientChunkRequest>> requestsOf = AccessTools.FieldRefAccess<ServerMain, UniqueQueue<ClientChunkRequest>>("requestedChunkColumns");
    static readonly AccessTools.FieldRef<ServerMain, object> requestsLockOf = AccessTools.FieldRefAccess<ServerMain, object>("requestedChunkColumnsLock");
    static readonly AccessTools.FieldRef<ServerMain, ConcurrentDictionary<long, int>> requestedOf = AccessTools.FieldRefAccess<ServerMain, ConcurrentDictionary<long, int>>("ChunkColumnRequested");

    static readonly AccessTools.FieldRef<ServerMain, EnumServerRunPhase> phaseOf = AccessTools.FieldRefAccess<ServerMain, EnumServerRunPhase>("RunPhase");
    static readonly AccessTools.FieldRef<ServerMain, ConcurrentDictionary<long, ServerMapChunk>> columnsOf = AccessTools.FieldRefAccess<ServerMain, ConcurrentDictionary<long, ServerMapChunk>>("loadedMapChunks");
    static readonly AccessTools.FieldRef<ServerMain, ConcurrentDictionary<long, ServerMapRegion>> regionsOf = AccessTools.FieldRefAccess<ServerMain, ConcurrentDictionary<long, ServerMapRegion>>("loadedMapRegions");

    static readonly AccessTools.FieldRef<GameDatabase, IGameDbConnection> connectionOf = AccessTools.FieldRefAccess<GameDatabase, IGameDbConnection>("connection");

    static readonly ConditionalWeakTable<ServerMain, State> states = new();

    sealed record Wish(int Client, int X, int Z, int FromRing, int ToRing);

    sealed class State
    {
        public Wish? Wish;
        public bool Broken, UnpackBroken;
        public readonly LookAhead Ahead = new();
        /// <summary>Only for as long as the player stays in one chunk: land can be deleted and generated anew.</summary>
        public readonly Dictionary<long, bool> Finished = [];
        public int X, Z;
    }

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(sending, "sendAndEnqueueChunks"), postfix: new HarmonyMethod(typeof(SavedLandPatch), nameof(AfterSending)));
        harmony.Patch(AccessTools.Method(ChunkThreadRestPatch.System, "OnSeparateThreadTick"), prefix: new HarmonyMethod(typeof(SavedLandPatch), nameof(BeforeChunkThreadTick)));
    }

    /// <summary>Server main thread: note what the player will need. The chunk thread, which owns the database, does the rest.</summary>
    static void AfterSending(object __instance, ConnectedClient client)
    {
        if (!MF.Config.RequestSavedLandEarly || !client.IsSinglePlayerClient) return;
        var server = serverOfSending(__instance);
        if (!server.SendChunks || !server.AutoGenerateChunks || client.Player?.Entity is not { } entity || entity.Pos.Dimension != 0) return;
        int last = Math.Min(server.Config.MaxChunkRadius, (int)Math.Ceiling((float)client.WorldData.Viewdistance / MagicNum.ServerChunkSize));
        // The game stops asking once it has reached this ring.
        if (client.CurrentChunkSentRadius >= last) return;
        var wish = new Wish(client.Id, (int)client.Position.X / MagicNum.ServerChunkSize, (int)client.Position.Z / MagicNum.ServerChunkSize, client.CurrentChunkSentRadius, last);
        Volatile.Write(ref states.GetOrCreateValue(server).Wish, wish);
    }

    static void BeforeChunkThreadTick(object __instance)
    {
        var server = serverOfSupply(__instance);
        if (phaseOf(server) != EnumServerRunPhase.RunGame) return;
        GameDatabase? database = null;
        if (states.TryGetValue(server, out var state) && !state.Broken && Interlocked.Exchange(ref state.Wish, null) is { } wish)
        {
            database = databaseOf(threadOf(__instance));
            try { Fulfil(server, database, state, wish); }
            catch (Exception e)
            {
                state.Broken = true;
                ServerMain.Logger.Warning("[MikeFix] Not asking for saved land early any more: {0}", e);
            }
        }
        if (!MF.Config.SmallWorldUnpackAhead) return;
        database ??= databaseOf(threadOf(__instance));
        if (database == null || connectionOf(database) is not SmallWorlds.SmallWorldConnection small) return;
        state ??= states.GetOrCreateValue(server);
        if (state.UnpackBroken) return;
        try { UnpackQueued(server, small); }
        catch (Exception e)
        {
            state.UnpackBroken = true;
            ServerMain.Logger.Warning("[MikeFix] Not unpacking queued land ahead any more: {0}", e);
        }
    }

    /// <summary>
    /// Also on a server, for LAN guests, or when <see cref="MikeFixConfig.RequestSavedLandEarly"/> is off:
    /// peek the columns the game has already queued for loading so up to four threads can unpack them ahead of time.
    /// </summary>
    static void UnpackQueued(ServerMain server, SmallWorlds.SmallWorldConnection small)
    {
        var loaded = columnsOf(server);
        var map = server.WorldMap;
        var positions = SelectQueued(requestsOf(server), requestsLockOf(server), loaded.ContainsKey, index =>
        {
            var pos = map.MapChunkPosFromChunkIndex2D(index);
            return map.IsValidChunkPos(pos.X, 0, pos.Y) ? ChunkPos.ToChunkIndex(pos.X, 0, pos.Y) : null;
        }, MostPerTick);
        if (positions.Count > 0) small.Expect(positions);
    }

    internal static List<ulong> SelectQueued(UniqueQueue<ClientChunkRequest> requests, object requestsLock, Func<long, bool> isLoaded, Func<long, ulong?> toPosition, int most)
    {
        List<long>? queued = null;
        lock (requestsLock)
        {
            if (requests.Count == 0) return [];
            foreach (var request in requests)
            {
                long index = request.Index2d;
                if (isLoaded(index)) continue;
                (queued ??= new(Math.Min(requests.Count, most))).Add(index);
                if (queued.Count >= most) break;
            }
        }
        if (queued == null) return [];
        var positions = new List<ulong>(queued.Count);
        foreach (long index in queued)
        {
            if (toPosition(index) is { } pos) positions.Add(pos);
        }
        return positions;
    }

    static void Fulfil(ServerMain server, GameDatabase database, State state, Wish wish)
    {
        if (state.X != wish.X || state.Z != wish.Z)
        {
            (state.X, state.Z) = (wish.X, wish.Z);
            state.Finished.Clear();
        }
        var map = server.WorldMap;
        var requested = requestedOf(server);
        var small = connectionOf(database) as SmallWorlds.SmallWorldConnection;
        var asked = new List<ulong>();

        bool Finished(int x, int z)
        {
            if (!map.IsValidChunkPos(x, 0, z)) return false;
            long index = map.MapChunkIndex2D(x, z);
            if (state.Finished.TryGetValue(index, out bool known)) return known;
            var pass = columnsOf(server).TryGetValue(index, out var column) ? column.CurrentIncompletePass : PassOf(database, x, z);
            return state.Finished[index] = pass == EnumWorldGenPass.Done;
        }

        bool Ready(int x, int z)
        {
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                    if (!Finished(x + dx, z + dz)) return false;
            if (requested.ContainsKey(map.MapChunkIndex2D(x, z))) return true;
            return ChunkExists(database, x, z) && RegionsExist(server, database, x, z);
        }

        bool Request(int x, int z)
        {
            long index = map.MapChunkIndex2D(x, z);
            if (!requested.TryAdd(index, 1)) return false;
            asked.Add(ChunkPos.ToChunkIndex(x, 0, z));
            lock (requestsLockOf(server)) requestsOf(server).Enqueue(new ClientChunkRequest { Index2d = index, ClientId = wish.Client });
            return true;
        }

        state.Ahead.Next(wish.X, wish.Z, wish.FromRing, wish.ToRing, MostPerTick, Ready, Request);
        if (small != null && asked.Count > 0 && MF.Config.SmallWorldUnpackAhead) small.Expect(asked);
    }

    /// <summary>How far a column is that isn't loaded. Like the game, this looks first at what was unloaded since the last save.</summary>
    internal static EnumWorldGenPass? PassOf(GameDatabase database, int x, int z)
    {
        // In a small world, a whole column would have to be unpacked for its map chunk.
        if (connectionOf(database) is SmallWorlds.SmallWorldConnection small) return (EnumWorldGenPass?)small.PassOf(ChunkPos.ToChunkIndex(x, 0, z));
        var saved = database.GetStageMapChunk(x, z) ?? database.GetMapChunk(x, z);
        return saved == null ? null : ServerMapChunk.FromBytes(saved).CurrentIncompletePass;
    }

    internal static bool ChunkExists(GameDatabase database, int x, int z) => database.ChunkExists(x, 0, z) || database.GetStageChunk(x, 0, z, 0) != null;
    internal static bool RegionExists(GameDatabase database, int x, int z) => database.MapRegionExists(x, z) || database.GetStageMapRegion(x, z) != null;

    /// <summary>Loading a column loads the regions around its own and generates those that are missing.</summary>
    static bool RegionsExist(ServerMain server, GameDatabase database, int x, int z)
    {
        int size = server.WorldMap.RegionSize / MagicNum.ServerChunkSize;
        int countX = server.WorldMap.MapSizeX / server.WorldMap.RegionSize, countZ = server.WorldMap.MapSizeZ / server.WorldMap.RegionSize;
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dz = -1; dz <= 1; dz++)
            {
                int regionX = x / size + dx, regionZ = z / size + dz;
                if (regionX < 0 || regionZ < 0 || regionX >= countX || regionZ >= countZ) continue;
                if (!regionsOf(server).ContainsKey(server.WorldMap.MapRegionIndex2D(regionX, regionZ)) && !RegionExists(database, regionX, regionZ)) return false;
            }
        }
        return true;
    }

    /// <summary>Goes through the rings around a spot in the game's order, a few columns at a time.</summary>
    public sealed class LookAhead
    {
        int x = int.MinValue, z, ring, column;
        Vec2i[]? points;
        bool checkedRing;

        /// <param name="ready">Whether a column can be asked for early. If one of a ring can't, the ring and all after it are left alone.</param>
        /// <param name="request">Asks for a column; false if that has happened already.</param>
        /// <returns>The number of columns asked for.</returns>
        public int Next(int x, int z, int fromRing, int toRing, int most, Func<int, int, bool> ready, Func<int, int, bool> request)
        {
            if (x != this.x || z != this.z)
            {
                (this.x, this.z) = (x, z);
                GoTo(fromRing);
            }
            else if (fromRing > ring) GoTo(fromRing);

            int count = 0;
            while (ring <= toRing && count < most)
            {
                points ??= ShapeUtil.GetOctagonPoints(x, z, ring);
                if (!checkedRing)
                {
                    foreach (var point in points) if (!ready(point.X, point.Y)) return count;
                    checkedRing = true;
                }
                while (column < points.Length && count < most)
                {
                    var point = points[column++];
                    if (request(point.X, point.Y)) count++;
                }
                if (column == points.Length) GoTo(ring + 1);
            }
            return count;
        }

        void GoTo(int ring)
        {
            this.ring = ring;
            column = 0;
            points = null;
            checkedRing = false;
        }
    }
}
