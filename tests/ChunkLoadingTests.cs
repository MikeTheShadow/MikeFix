using Vintagestory.API.Server;
using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.Server;
using Xunit;

namespace MikeFix.Tests;

public class ChunkLoadingTests
{
    [Fact]
    public void Server_patches_find_the_code_they_change()
    {
        var harmony = new Harmony("mikefix-tests-chunks");
        SavedLandPatch.Apply(harmony);
        ChunkThreadRestPatch.Apply(harmony);
        Assert.Equal(4, Harmony.GetAllPatchedMethods().Count(m => Harmony.GetPatchInfo(m).Owners.Contains(harmony.Id)));
        harmony.UnpatchAll(harmony.Id);
    }

    // The chunk thread

    [Theory]
    [InlineData(-1, false, 100, 90, 2, -1)]  // busy a moment ago
    [InlineData(-1, true, 1000, 0, 2, -1)]   // something new to do
    [InlineData(5, false, 1000, 0, 2, 5)]    // the game lets it sleep anyway
    [InlineData(-1, false, 100, 40, 33, -1)] // without players: the main thread may not have had its turn since
    public void The_chunk_thread_keeps_the_games_pace_while_there_is_work(int game, bool waiting, long now, long progress, int sleep, int expected) =>
        Assert.Equal(expected, ChunkThreadRestPatch.Interval(game, waiting, now, progress, sleep));

    [Theory]
    [InlineData(25, 2)]
    [InlineData(1000, 33)]
    public void The_chunk_thread_rests_when_nothing_moves(long now, int sleep) =>
        Assert.Equal(MagicNum.ChunkThreadTickTime, ChunkThreadRestPatch.Interval(-1, false, now, 0, sleep));

    // Looking ahead

    static List<(int, int)> Rings(int x, int z, int from, int to) =>
        [.. Enumerable.Range(from, to - from + 1).SelectMany(r => ShapeUtil.GetOctagonPoints(x, z, r)).Select(p => (p.X, p.Y))];

    sealed class Asker
    {
        public readonly SavedLandPatch.LookAhead Ahead = new();
        public readonly List<(int, int)> Asked = [];
        public Func<int, int, bool> Ready = (_, _) => true;

        public int Next(int x, int z, int from, int to, int most) => Ahead.Next(x, z, from, to, most, Ready, (a, b) =>
        {
            if (Asked.Contains((a, b))) return false;
            Asked.Add((a, b));
            return true;
        });
    }

    [Fact]
    public void Saved_land_is_asked_for_once_and_in_the_games_order()
    {
        var asker = new Asker();
        var counts = new List<int>();
        while (asker.Next(100, 200, 0, 6, 10) is > 0 and var count) counts.Add(count);

        Assert.Equal(Rings(100, 200, 0, 6).Distinct(), asker.Asked);
        Assert.All(counts.SkipLast(1), c => Assert.Equal(10, c));
    }

    [Fact]
    public void Looking_ahead_stops_at_the_first_ring_with_unfinished_land()
    {
        var asker = new Asker { Ready = (x, z) => (x, z) != (100, 197) };
        for (int i = 0; i < 5; i++) asker.Next(100, 200, 0, 6, 100);
        Assert.Equal(Rings(100, 200, 0, 2).Distinct(), asker.Asked);

        // The game has taken care of ring 3 itself.
        for (int i = 0; i < 5; i++) asker.Next(100, 200, 4, 6, 100);
        Assert.Equal(Rings(100, 200, 0, 2).Concat(Rings(100, 200, 4, 6)).Distinct(), asker.Asked);
    }

    [Fact]
    public void Looking_ahead_starts_over_where_the_player_is_now()
    {
        var asker = new Asker();
        asker.Next(100, 200, 0, 6, 20);
        asker.Asked.Clear();
        while (asker.Next(500, 600, 0, 2, 100) > 0) { }
        Assert.Equal(Rings(500, 600, 0, 2).Distinct(), asker.Asked);
    }

    /// <summary>What was unloaded since the last save is not where the saved land is, and newer than it.</summary>
    [Fact]
    public void Land_that_is_not_saved_yet_counts_as_it_is_now()
    {
        using var files = new SmallWorldFiles();
        using var database = new Vintagestory.Common.GameDatabase(new SmallWorldLayoutTests.NoLog());
        Assert.True(database.OpenConnection(files.At("plain"), 2, true, false));
        static byte[] Column(EnumWorldGenPass pass)
        {
            var column = Vintagestory.Server.ServerMapChunk.CreateNew(null);
            column.CurrentIncompletePass = pass;
            return column.ToBytes();
        }
        static Vintagestory.Common.Database.DbChunk At(int x, byte[] data) => new(new Vintagestory.Common.Database.ChunkPos(x, 0, 7, 0), data);

        Assert.Null(SavedLandPatch.PassOf(database, 1, 7));
        database.SetMapChunks([At(1, Column(EnumWorldGenPass.Terrain)), At(2, Column(EnumWorldGenPass.Done))]);
        Assert.Equal(EnumWorldGenPass.Terrain, SavedLandPatch.PassOf(database, 1, 7));
        database.SetStageMapChunks([At(1, Column(EnumWorldGenPass.Done)), At(3, Column(EnumWorldGenPass.Done))]);
        foreach (int x in new[] { 1, 2, 3 }) Assert.Equal(EnumWorldGenPass.Done, SavedLandPatch.PassOf(database, x, 7));

        database.SetChunks([At(1, [1])]);
        database.SetStageChunks([At(2, [1])]);
        Assert.Equal([true, true, false], new[] { 1, 2, 3 }.Select(x => SavedLandPatch.ChunkExists(database, x, 7)));
        database.SetMapRegions([At(1, [1])]);
        database.SetStageMapRegions([At(2, [1])]);
        Assert.Equal([true, true, false], new[] { 1, 2, 3 }.Select(x => SavedLandPatch.RegionExists(database, x, 7)));
    }

    [Fact]
    public void Queued_columns_for_unpack_ahead_keep_order_skip_loaded_and_respect_limit()
    {
        var requests = new Vintagestory.API.Datastructures.UniqueQueue<Vintagestory.Server.ClientChunkRequest>();
        var gate = new object();
        Assert.Empty(SavedLandPatch.SelectQueued(requests, gate, _ => false, i => (ulong)i, 4));
        foreach (long id in new long[] { 10, 20, 30, 40, 50, 60 }) requests.Enqueue(new() { Index2d = id, ClientId = 1 });
        var picked = SavedLandPatch.SelectQueued(requests, gate, id => id is 20 or 50, id => id == 40 ? null : (ulong)(id * 10), 3);
        // 10 -> 100, 20 skipped (loaded), 30 -> 300, 40 queued then filtered (invalid coord) -> 3 queued total before cap.
        Assert.Equal([100UL, 300UL], picked);
        // Queue itself is untouched (only peeked).
        Assert.Equal(6, requests.Count);
    }
}
