using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using MikeFix.SmallWorlds.Outside;
using MikeFix.SmallWorlds.Packed;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Land is packed while the world is open. Whatever happens meanwhile, every record comes back as it was saved last.</summary>
public sealed class SmallWorldPackingTests : IDisposable
{
    const int Height = 3;

    readonly SmallWorldFiles files = new();
    /// <summary>What was saved last: null for deleted.</summary>
    readonly Dictionary<(RecordKind kind, long position), byte[]?> saved = [];
    long now = 1_000_000;

    public void Dispose() => files.Dispose();

    static long Column(int i) => 500 + i % 30 | (long)(700 + i / 30) << 27;

    void Save(WorldStore store, RecordKind kind, params (long position, byte[]? data)[] rows)
    {
        store.Save(kind, rows);
        foreach (var (position, data) in rows) saved[(kind, position)] = data;
    }

    void SaveColumn(WorldStore store, int i, int seed, int height = Height)
    {
        var (map, chunks) = PackedSamples.Column(seed, SampleKind.Ordinary, height);
        Save(store, RecordKind.Chunk, chunks.Select((chunk, y) => (WorldLayout.At(Column(i), y), (byte[]?)chunk)).ToArray());
        Save(store, RecordKind.MapChunk, (Column(i), map));
    }

    WorldStore New(int columns, int height = Height)
    {
        var store = WorldStore.CreateNew(files.At("world"), () => now);
        for (int i = 0; i < columns; i++) SaveColumn(store, i, i, height);
        for (int i = 0; i < 3; i++) Save(store, RecordKind.MapRegion, (i, SmallWorldPackedRegionTests.Region(i)));
        store.SavePlayer("a", [1, 2, 3]);
        store.SaveGameData([4, 5]);
        now += 100_000;
        return store;
    }

    WorldStore Open() => WorldStore.Open(files.At("world"), () => now);

    /// <summary>Few columns are enough here, so that the tests are quick.</summary>
    static WorldPacker Packer(WorldStore store, Func<long, bool>? loaded = null) => new(store, loaded ?? (_ => false), _ => false, _ => { }) { LeastToLearn = 10, EnoughToLearn = 20, LearnAgain = 40 };

    static void PackAll(WorldStore store, Func<long, bool>? loaded = null)
    {
        using var packer = Packer(store, loaded);
        while (packer.Step()) { }
    }

    void Compare(WorldStore store)
    {
        foreach (var ((kind, position), data) in saved)
        {
            Assert.Equal(data, store.Read(kind, position));
            Assert.Equal(data != null, store.Exists(kind, position));
        }
        foreach (var kind in Enum.GetValues<RecordKind>()) Assert.Equal(saved.Where(record => record.Key.kind == kind && record.Value != null).Select(record => record.Key.position).Order(), store.Positions(kind).Order());
    }

    /// <summary>Everything there, also after opening again, and in one file that is sound to the last voxel.</summary>
    void CompareAll(WorldStore store)
    {
        Compare(store);
        Assert.True(store.Close());
        var result = WorldCheck.Check(files.At("world"), deep: true);
        Assert.Empty(result.Problems);
        Assert.Equal(Verdict.Sound, result.Verdict);
        using var again = Open();
        Compare(again);
        Assert.Equal([1, 2, 3], again.Player("a"));
        Assert.Equal([4, 5], again.GameData());
    }

    long Rows(string table)
    {
        using var world = SmallWorldFiles.Connect(files.At("world"));
        return (long)SmallWorldFiles.Run(world, $"select count(*) from {table}")!;
    }

    [Fact]
    public void All_land_is_packed_and_comes_back()
    {
        using var store = New(30);
        PackAll(store);
        Assert.Equal((30, 3, 1), (Rows("mf_column"), Rows("mf_region"), Rows("mf_tables")));
        Assert.Equal((0, 0, 0), (Rows("mf_chunk"), Rows("mf_mapchunk"), Rows("mf_mapregion")));
        CompareAll(store);
    }

    [Fact]
    public void What_changes_after_packing_counts_and_is_packed_again()
    {
        using var store = New(12);
        PackAll(store);
        var (map, chunks) = PackedSamples.Column(77, SampleKind.Noise, 2);
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(3), 1), chunks[0]), (WorldLayout.At(Column(4), 0), chunks[1]));
        Save(store, RecordKind.MapChunk, (Column(5), map));
        // One more on top.
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(6), Height), chunks[1]));
        Compare(store);
        Assert.Equal((12, 3), (Rows("mf_column"), Rows("mf_chunk")));
        now += 100_000;
        PackAll(store);
        Assert.Equal((12, 0, 0), (Rows("mf_column"), Rows("mf_chunk"), Rows("mf_mapchunk")));
        CompareAll(store);
    }

    [Fact]
    public void Deleted_land_stays_deleted()
    {
        using var store = New(12);
        PackAll(store);
        // All of one, the highest chunk of another, and a chunk in the middle of a third, which can't be packed any more.
        Save(store, RecordKind.Chunk, Enumerable.Range(0, Height).Select(y => (WorldLayout.At(Column(3), y), (byte[]?)null)).ToArray());
        Save(store, RecordKind.MapChunk, (Column(3), null));
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(4), Height - 1), null), (WorldLayout.At(Column(5), 1), null));
        Save(store, RecordKind.MapRegion, (1, null));
        Compare(store);
        now += 100_000;
        PackAll(store);
        Assert.Equal((11, 1, 0, 0), (Rows("mf_column"), Rows("mf_chunk"), Rows("mf_mapchunk"), Rows("mf_mapregion")));
        Assert.Equal(2, Rows("mf_region"));
        SaveColumn(store, 3, 99);
        CompareAll(store);
    }

    /// <summary>The game also deletes what was never there. That leaves nothing in the file, so nothing may wait for being packed, again and again.</summary>
    [Fact]
    public void Deleting_what_is_not_there_never_keeps_the_packer_busy()
    {
        using var store = New(12);
        PackAll(store);
        for (int i = 0; i < 40; i++) Save(store, RecordKind.Chunk, (WorldLayout.At(Column(i), 9), null));
        for (int i = 0; i < 10; i++) Save(store, RecordKind.MapRegion, (100 + i, null));
        Save(store, RecordKind.MapChunk, (Column(50), null));
        Assert.Empty(store.FreshColumns());
        Assert.Empty(store.FreshRegions());
        // And what is really there is packed as ever, also in the same column.
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(3), 0), PackedSamples.Column(77, SampleKind.Ordinary, 1).chunks[0]));
        now += 100_000;
        PackAll(store);
        Assert.Equal((0, 0, 12), (Rows("mf_chunk"), store.FreshColumns().Count, Rows("mf_column")));
        CompareAll(store);
    }

    /// <summary>Asked again and again by the packer, so it can't be counted each time.</summary>
    [Fact]
    public void The_store_knows_how_many_map_chunks_there_are()
    {
        var store = New(12);
        void Right() => Assert.Equal(store.Positions(RecordKind.MapChunk).Count, store.MapChunks);
        Right();
        Save(store, RecordKind.MapChunk, (Column(3), null), (Column(4), PackedSamples.Column(1, SampleKind.Ordinary, 1).mapChunk), (Column(20), [8, 1]), (Column(21), null));
        Assert.Equal(12, store.MapChunks);
        Right();
        PackAll(store);
        Save(store, RecordKind.MapChunk, (Column(5), null));
        Save(store, RecordKind.MapChunk, (Column(5), null));
        Save(store, RecordKind.MapChunk, (Column(3), [8, 1]));
        Right();
        store.Dispose();
        store = Open();
        using (store) Right();
    }

    /// <summary>What was learned stays in the world forever, so it can't be more and more.</summary>
    [Fact]
    public void Nothing_is_learned_a_third_time()
    {
        using var store = New(12);
        PackAll(store);
        for (int i = 12; i < 90; i++)
        {
            // At first some aren't complete, so each time there is a little more to learn from.
            if (i * 7 % 10 > 3) SaveColumn(store, i, i, 1);
            if (i > 45) SaveColumn(store, i - 34, i, 1);
            else Save(store, RecordKind.MapChunk, (Column(i), [8, 1]));
            if (i % 10 != 9) continue;
            now += 100_000;
            PackAll(store);
        }
        Assert.Equal(2, store.NewestTables());
        CompareAll(store);
    }

    /// <summary>Packing isn't needed. If there is no memory for it, the game goes on saving.</summary>
    [Fact]
    public void Too_little_memory_for_packing_stops_nothing()
    {
        using var store = New(12);
        Assert.False(store.Beside((ref long _) => throw new OutOfMemoryException(), () => Assert.Fail("done")));
        Assert.Equal(Trouble.None, store.State);
        SaveColumn(store, 1, 50);
        now += 100_000;
        PackAll(store);
        Assert.Equal(12, Rows("mf_column"));
        CompareAll(store);
    }

    [Fact]
    public void After_each_failure_it_waits_longer()
    {
        Assert.Equal([5_000, 10_000, 20_000, 600_000, 600_000], new[] { 0, 1, 2, 7, 1000 }.Select(WorldPacker.WaitAfter));
    }

    /// <summary>While something is put in place, the game can't read land. On a slow disk that took up to half of the time.</summary>
    [Theory]
    [InlineData(5, 0, 20)]
    [InlineData(300, 2, 300)]
    [InlineData(130, 100, 900)]
    [InlineData(5_000, 5_000, 45_000)]
    [InlineData(20_000, 20_000, 60_000)]
    public void It_keeps_others_waiting_for_a_tenth_of_the_time_at_most(long work, long held, int rest) => Assert.Equal(rest, WorldPacker.RestAfter(work, held));

    [Fact]
    public void A_step_notes_how_long_it_kept_others_waiting()
    {
        using var store = New(30);
        SaveColumn(store, 1, 50);
        long before = store.HeldBesideMs;
        store.Beside((ref long _) => { System.Threading.Thread.Sleep(60); return false; }, () => { });
        Assert.InRange(store.HeldBesideMs - before, 50, 5_000);
    }

    /// <summary>It takes some seconds, reads hundreds of columns, and was done again after every 32 packed ones.</summary>
    [Fact]
    public void Learning_that_could_not_be_saved_waits_before_the_next_try()
    {
        using var store = New(12);
        object folding = AccessTools.Field(typeof(WorldStore), "folding").GetValue(store)!;
        using var packer = Packer(store);
        using var busy = new ManualResetEventSlim();
        using var over = new ManualResetEventSlim();
        var other = new Thread(() =>
        {
            lock (folding)
            {
                busy.Set();
                over.Wait();
            }
        });
        other.Start();
        busy.Wait();
        try
        {
            for (int i = 0; i < 5; i++) Assert.False(packer.Step());
            Assert.Equal(1, packer.TimesLearned);
        }
        finally
        {
            over.Set();
            other.Join();
        }
        now += 700_000;
        while (packer.Step()) { }
        Assert.Equal(2, packer.TimesLearned);
        Assert.Equal(12, packer.PackedColumns);
        CompareAll(store);
    }

    /// <summary>The look-ahead asks this for hundreds of columns, only to know if they are finished.</summary>
    [Fact]
    public void The_outline_of_a_map_chunk_is_there_wherever_the_map_chunk_is()
    {
        using var store = New(12);
        foreach (int i in Enumerable.Range(0, 12)) Assert.Equal(saved[(RecordKind.MapChunk, Column(i))], store.Outline(Column(i)));
        PackAll(store);
        foreach (int i in Enumerable.Range(0, 12)) Assert.Equal(PackedSamples.WithoutMaps(saved[(RecordKind.MapChunk, Column(i))]!), store.Outline(Column(i)));
        Save(store, RecordKind.MapChunk, (Column(1), [8, 1]), (Column(2), null));
        Assert.Equal([8, 1], store.Outline(Column(1)));
        Assert.Null(store.Outline(Column(2)));
        Assert.Null(store.Outline(Column(500)));
        Assert.Null(store.Outline(-1));
        using (var world = SmallWorldFiles.Connect(files.At("world"))) SmallWorldFiles.Run(world, "delete from mf_column where position=$1", Column(3));
        Assert.Throws<WorldDamagedException>(() => store.Outline(Column(3)));
    }

    /// <summary>Other threads unpack what will be asked for. Only what fits the bytes that are in the file then may count.</summary>
    [Fact]
    public void What_was_unpacked_ahead_is_never_older_than_the_file()
    {
        using var store = New(40);
        PackAll(store);
        long[] all = [.. Enumerable.Range(0, 40).Select(Column)];
        store.Expect([.. all, Column(500), -1], 3);
        Compare(store);
        Assert.InRange(store.TakenFromAhead, 1, 40);

        store.Expect(all, 3);
        store.WaitForAhead();
        // One is changed, one replaced by another packed one, one deleted.
        SaveColumn(store, 3, 99);
        now += 100_000;
        PackAll(store);
        SaveColumn(store, 4, 98);
        Save(store, RecordKind.MapChunk, (Column(5), null));
        Save(store, RecordKind.Chunk, Enumerable.Range(0, Height).Select(y => (WorldLayout.At(Column(5), y), (byte[]?)null)).ToArray());
        Compare(store);
        CompareAll(store);
    }

    [Fact]
    public void What_was_unpacked_from_other_bytes_does_not_count()
    {
        using var format = new ColumnFormat();
        var (one, two) = (PackedSamples.Column(1, SampleKind.Ordinary, 1), PackedSamples.Column(2, SampleKind.Ordinary, 1));
        byte[] first = format.Pack(one.mapChunk, one.chunks, null)!, second = format.Pack(two.mapChunk, two.chunks, null)!;
        using var ahead = new UnpackAhead(1);
        foreach (var (now, fits) in new[] { (first, true), (second, false) })
        {
            ahead.Add(5, first, null, 10);
            ahead.WaitForAll();
            Assert.Equal(fits, ahead.Take(5, now) is { } land && land.mapChunk.AsSpan().SequenceEqual(one.mapChunk));
            Assert.Null(ahead.Take(5, first));
        }
    }

    /// <summary>If a column can't be unpacked, all tables are thrown away and read again, maybe while another thread is using them. That must not end the game.</summary>
    [Fact]
    public void Tables_that_are_thrown_away_meanwhile_do_no_harm()
    {
        var one = PackedSamples.Column(1, SampleKind.Ordinary, 1);
        using var learning = new ColumnLearning();
        for (int seed = 0; seed < 20; seed++)
        {
            var (map, chunks) = PackedSamples.Column(seed, SampleKind.Ordinary, 1);
            learning.Add(map, chunks);
        }
        byte[] saved;
        using (var made = learning.Build(7, 1, System.Threading.CancellationToken.None)) saved = made.Save();
        for (int round = 0; round < 20; round++)
        {
            using var format = new ColumnFormat();
            var tables = ColumnTables.Load(7, saved);
            Assert.NotNull(tables.Dictionary);
            byte[] packed = format.Pack(one.mapChunk, one.chunks, tables)!;
            using var ahead = new UnpackAhead(4);
            for (int i = 0; i < 60; i++) ahead.Add(i, packed, tables, 100);
            tables.Dispose();
            ahead.WaitForAll();
            for (int i = 0; i < 60; i++)
            {
                if (ahead.Take(i, packed) is { } land) Assert.Equal(one.mapChunk, land.mapChunk);
            }
        }
    }

    [Fact]
    public void An_error_while_unpacking_ahead_costs_nothing_but_time()
    {
        using var store = New(12);
        PackAll(store);
        store.FaultAhead = () => throw new InvalidOperationException();
        store.Expect(Enumerable.Range(0, 12).Select(Column), 2);
        Compare(store);
        Assert.Equal(0, store.TakenFromAhead);
    }

    /// <summary>Whoever teleports from place to place asks for much that is never loaded.</summary>
    [Fact]
    public void Only_so_much_is_unpacked_ahead()
    {
        using var store = New(30, 1);
        PackAll(store);
        for (int i = 0; i < 3; i++) store.Expect(Enumerable.Range(0, 30).Select(Column), 2, most: 8);
        store.WaitForAhead();
        Assert.InRange(store.WaitingAhead, 1, 8);
        Compare(store);
    }

    /// <summary>A folding or a copy is going on in the moment something could be put in place.</summary>
    [Fact]
    public void What_could_not_be_put_in_place_is_tried_again()
    {
        using var store = New(12);
        PackAll(store);
        // Can't be packed: a chunk in the middle is missing. Of the packed column, nothing counts any more.
        Save(store, RecordKind.Chunk, Enumerable.Range(0, Height).Select(y => (WorldLayout.At(Column(3), y), y == 1 ? null : (byte[]?)[8, 1])).ToArray());
        Save(store, RecordKind.MapChunk, (Column(3), [8, 1]));
        now += 100_000;
        using (var packer = Packer(store))
        {
            object folding = AccessTools.Field(typeof(WorldStore), "folding").GetValue(store)!;
            using var busy = new ManualResetEventSlim();
            using var over = new ManualResetEventSlim();
            var other = new Thread(() =>
            {
                lock (folding)
                {
                    busy.Set();
                    over.Wait();
                }
            });
            other.Start();
            busy.Wait();
            packer.Step();
            Assert.Equal(12, Rows("mf_column"));
            over.Set();
            other.Join();
            while (packer.Step()) { }
        }
        Assert.Equal(11, Rows("mf_column"));
        CompareAll(store);
    }

    /// <summary>Nothing can be at such a place. That is no sign of damage.</summary>
    [Fact]
    public void A_place_that_can_not_be_is_empty()
    {
        using var store = New(12);
        PackAll(store);
        foreach (var kind in Enum.GetValues<RecordKind>())
        foreach (long position in new[] { -1, Column(3) | long.MinValue, kind == RecordKind.Chunk ? long.MinValue : WorldLayout.At(Column(3), 1) })
        {
            Assert.Null(store.Read(kind, position));
            Assert.False(store.Exists(kind, position));
        }
        Assert.Equal(Trouble.None, store.State);
        CompareAll(store);
    }

    [Fact]
    public void A_column_that_is_replaced_completely_but_can_not_be_packed_leaves_nothing_old()
    {
        using var store = New(12);
        PackAll(store);
        for (int y = 0; y < Height; y++) Save(store, RecordKind.Chunk, (WorldLayout.At(Column(3), y), y == 1 ? null : new byte[] { 1, 2 }));
        Save(store, RecordKind.MapChunk, (Column(3), [8, 1]));
        now += 100_000;
        PackAll(store);
        Assert.Equal((11, 2, 1), (Rows("mf_column"), Rows("mf_chunk"), Rows("mf_mapchunk")));
        CompareAll(store);
    }

    /// <summary>The most dangerous moment there is: the game saves a chunk while its column is being packed.</summary>
    [Fact]
    public void A_save_while_a_column_is_packed_is_never_lost()
    {
        using var store = New(12);
        PackAll(store);
        SaveColumn(store, 1, 101);
        SaveColumn(store, 2, 102);
        now += 100_000;
        using (var packer = Packer(store))
        {
            int times = 0;
            packer.BeforeSwap = () =>
            {
                if (times++ > 0) return;
                Save(store, RecordKind.Chunk, (WorldLayout.At(Column(1), 0), PackedSamples.Column(200, SampleKind.Ordinary, 1).chunks[0]));
                Save(store, RecordKind.MapRegion, (0, SmallWorldPackedRegionTests.Region(9)));
                Save(store, RecordKind.Chunk, (WorldLayout.At(Column(2), 0), null));
            };
            packer.Step();
            Compare(store);
            while (packer.Step()) { }
            Compare(store);
            now += 100_000;
            while (packer.Step()) { }
        }
        CompareAll(store);
    }

    [Fact]
    public void Land_in_use_or_saved_just_now_is_left_alone()
    {
        using var store = New(12);
        PackAll(store, column => column == Column(2));
        Assert.Equal((11, Height), (Rows("mf_column"), Rows("mf_chunk")));
        SaveColumn(store, 5, 55);
        now += 30_000;
        PackAll(store);
        Assert.Equal((12, Height), (Rows("mf_column"), Rows("mf_chunk")));
        now += 40_000;
        PackAll(store);
        Assert.Equal((12, 0), (Rows("mf_column"), Rows("mf_chunk")));
        CompareAll(store);
    }

    [Fact]
    public void Little_land_is_not_packed_yet_and_much_is_learned_from_again()
    {
        using var store = New(9);
        PackAll(store);
        Assert.Equal((0, 0), (Rows("mf_column"), Rows("mf_tables")));
        SaveColumn(store, 9, 9);
        now += 100_000;
        PackAll(store);
        Assert.Equal((10, 1), (Rows("mf_column"), Rows("mf_tables")));
        for (int i = 10; i < 45; i++) SaveColumn(store, i, i);
        now += 100_000;
        PackAll(store);
        Assert.Equal((45, 2), (Rows("mf_column"), Rows("mf_tables")));
        PackAll(store);
        Assert.Equal(2, Rows("mf_tables"));
        // Columns with the old tables and with the new ones.
        using (var world = SmallWorldFiles.Connect(files.At("world")))
        using (var command = world.CreateCommand())
        {
            command.CommandText = "select data from mf_column";
            using var row = command.ExecuteReader();
            var numbers = new HashSet<long>();
            while (row.Read()) numbers.Add(ColumnFormat.Look((byte[])row[0]).tables);
            Assert.Equal([1, 2], numbers.Order());
        }
        CompareAll(store);
    }

    [Fact]
    public void Gaps_and_land_without_a_map_chunk_stay_and_a_map_chunk_alone_is_packed()
    {
        using var store = New(12);
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(20), 0), PackedSamples.Column(1, SampleKind.Air, 1).chunks[0]));
        Save(store, RecordKind.MapChunk, (Column(21), PackedSamples.Column(1, SampleKind.Air, 1).mapChunk));
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(3), 5), PackedSamples.Column(1, SampleKind.Air, 1).chunks[0]));
        now += 100_000;
        PackAll(store);
        Assert.Equal((12, Height + 2, 1), (Rows("mf_column"), Rows("mf_chunk"), Rows("mf_mapchunk")));
        Compare(store);
        // Then the game makes the land above it.
        SaveColumn(store, 21, 5);
        Compare(store);
        now += 100_000;
        PackAll(store);
        Assert.Equal((12, Height + 2, 1), (Rows("mf_column"), Rows("mf_chunk"), Rows("mf_mapchunk")));
        CompareAll(store);
    }

    /// <summary>Records of a mod that writes something else there, or of a later game.</summary>
    [Fact]
    public void Records_of_an_unknown_form_are_kept_byte_for_byte()
    {
        using var store = New(12);
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(3), 0), SmallWorldFiles.Bytes(1, 5000)), (WorldLayout.At(Column(4), 0), []));
        Save(store, RecordKind.MapRegion, (2, SmallWorldFiles.Bytes(2, 5000)));
        now += 100_000;
        PackAll(store);
        Assert.Equal(0, Rows("mf_chunk"));
        CompareAll(store);
    }

    [Fact]
    public void Nothing_is_packed_while_there_is_trouble_and_a_failed_step_changes_nothing()
    {
        using var store = New(12);
        PackAll(store);
        SaveColumn(store, 2, 80);
        now += 100_000;
        using (var packer = Packer(store))
        using (var other = SmallWorldFiles.Connect(files.At("world")))
        {
            packer.BeforeSwap = () => SmallWorldFiles.Run(other, "begin immediate");
            Assert.False(packer.Step());
            Compare(store);
            Assert.Equal(Trouble.None, store.State);
            // A save has to wait now, and nothing is packed as long as it does.
            packer.BeforeSwap = () => Assert.Fail("packed");
            Save(store, RecordKind.Chunk, (WorldLayout.At(Column(1), 0), PackedSamples.Column(5, SampleKind.Air, 1).chunks[0]));
            Assert.Equal(Trouble.Waiting, store.State);
            now += 100_000;
            Assert.False(packer.Step());
            Compare(store);
            SmallWorldFiles.Run(other, "rollback");
        }
        store.Retry();
        now += 100_000;
        PackAll(store);
        Assert.Equal(0, Rows("mf_chunk"));
        CompareAll(store);
    }

    /// <summary>A wrong bit in memory would pass the comparison: what is packed and what is unpacked would both use it.</summary>
    [Fact]
    public void Tables_that_change_in_memory_are_noticed()
    {
        using var store = New(12);
        PackAll(store);
        SaveColumn(store, 2, 80);
        now += 100_000;
        using (var packer = Packer(store))
        {
            packer.BeforeSwap = () => packer.Tables!.Voxels[0][1]++;
            Assert.False(packer.Step());
            Assert.Equal(Height, Rows("mf_chunk"));
            packer.BeforeSwap = null;
            // They are read from the file again.
            Assert.True(packer.Step());
            Assert.Equal(0, Rows("mf_chunk"));
            // Before the packing, so badly that nothing works with them.
            SaveColumn(store, 4, 81);
            now += 100_000;
            foreach (var row in packer.Tables!.Voxels) Array.Fill(row, ushort.MaxValue);
            Assert.False(packer.Step());
            Assert.Equal(Height, Rows("mf_chunk"));
            Assert.True(packer.Step());
            Assert.Equal(0, Rows("mf_chunk"));
        }
        CompareAll(store);
    }

    [Fact]
    public void Folding_copying_and_closing_go_well_with_packing()
    {
        using var store = New(30);
        using (var stop = new CancellationTokenSource())
        {
            var packing = new Thread(() =>
            {
                using var packer = Packer(store);
                while (!stop.IsCancellationRequested) packer.Step();
            });
            packing.Start();
            for (int i = 0; i < 12; i++)
            {
                SaveColumn(store, i, 300 + i);
                now += 100_000;
                if (i % 4 == 1) store.Fold();
                if (i % 4 == 3) store.CopyTo(files.At("copy"));
                Compare(store);
            }
            stop.Cancel();
            packing.Join();
        }
        PackAll(store);
        var copy = WorldCheck.Check(files.At("copy"), deep: true);
        Assert.Equal(Verdict.Sound, copy.Verdict);
        CompareAll(store);
    }

    // ---- damage

    void Spoil(string sql, params object?[] values)
    {
        using var world = SmallWorldFiles.Connect(files.At("world"));
        SmallWorldFiles.Run(world, sql, values);
    }

    IReadOnlyList<string> Problems(bool deep = false)
    {
        var result = WorldCheck.Check(files.At("world"), deep: deep);
        Assert.Equal(Verdict.Damaged, result.Verdict);
        return result.Problems;
    }

    [Theory]
    [InlineData("update mf_column set data=cast(substr(data,1,50)||x'ff'||substr(data,52) as blob) where position=$1", "mf_column {0} is damaged")]
    [InlineData("delete from mf_column where position=$1", "mf_mapchunk {0} is lost")]
    [InlineData("update mf_column set position=position+1000 where position=$1", "mf_column {1} is damaged")]
    [InlineData("update mf_region set data=x'0102' where position=1", "mf_region 1 is damaged")]
    [InlineData("delete from mf_region where position=1", "mf_mapregion 1 is lost")]
    [InlineData("delete from mf_tables", "mf_column {0} needs the tables 1, which are not there")]
    [InlineData("update mf_tables set samples=samples+1", "mf_tables 1 is damaged")]
    [InlineData("update mf_tables set data=cast(substr(data,1,50)||x'ff'||substr(data,52) as blob)", "mf_tables 1 is damaged")]
    public void Every_damage_is_noticed_at_opening(string sql, string problem)
    {
        using (var store = New(12))
        {
            PackAll(store);
            Assert.True(store.Close());
        }
        Spoil(sql, Column(3));
        Assert.Contains(string.Format(problem, Column(3), Column(3) + 1000), Problems());
        Assert.Throws<WorldRefusedException>(Open);
    }

    /// <summary>All checksums fit here. Only somebody who looks inside can see it.</summary>
    [Fact]
    public void Packed_land_that_says_something_else_than_the_list_is_noticed()
    {
        using (var store = New(12))
        {
            PackAll(store);
            Assert.True(store.Close());
        }
        byte[] data;
        long before;
        using (var world = SmallWorldFiles.Connect(files.At("world")))
        {
            data = (byte[])SmallWorldFiles.Run(world, "select data from mf_column where position=$1", Column(3))!;
            before = WorldLayout.Sum("mf_column", Column(3), data);
        }
        byte[] high = data.ToArray();
        // The number of chunks stands in the fourth byte.
        Assert.Equal(Height, high[3]);
        high[3]++;
        Put(high);
        Assert.Contains($"mf_chunk {WorldLayout.At(Column(3), Height)} is not in mf_list", Problems());
        byte[] odd = data.ToArray();
        odd[^30] ^= 1;
        Put(odd);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(files.At("world")).Verdict);
        Assert.Contains(Problems(true), problem => problem.StartsWith($"mf_column {Column(3)} can't be unpacked"));
        // And whoever reads it gets an error, never other land.
        using (var store = Open())
        {
            Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, Column(3)));
            Assert.Equal(Trouble.Damaged, store.State);
        }

        void Put(byte[] bytes)
        {
            using var world = SmallWorldFiles.Connect(files.At("world"));
            long sum = WorldLayout.Sum("mf_column", Column(3), bytes);
            SmallWorldFiles.Run(world, "update mf_column set data=$2, sum=$3 where position=$1", Column(3), bytes, sum);
            SmallWorldFiles.AddToTotal(world, unchecked(sum - before));
            before = sum;
        }
    }

    [Theory]
    [InlineData("delete from mf_column where position=$1")]
    [InlineData("update mf_column set data=x'01' where position=$1")]
    [InlineData("update mf_tables set data=x'01' where $1=$1")]
    public void Damage_while_the_world_is_open_is_an_error_and_never_nothing(string sql)
    {
        using var first = New(12);
        PackAll(first);
        first.Close();
        using var store = Open();
        Spoil(sql, Column(3));
        Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, WorldLayout.At(Column(3), 1)));
        Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.MapChunk, Column(3)));
        Assert.Equal(Trouble.Damaged, store.State);
        using var packer = Packer(store);
        Assert.False(packer.Step());
    }

    [Fact]
    public void Nothing_is_saved_over_a_packed_column_that_is_lost()
    {
        using var first = New(12);
        PackAll(first);
        first.Close();
        using var store = Open();
        Spoil("delete from mf_column where position=$1", Column(3));
        Assert.Throws<WorldDamagedException>(() => store.Save(RecordKind.Chunk, [(Column(3), [1])]));
        Assert.Equal(Trouble.Stopped, store.State);
    }

    // ---- outside of the game

    [Fact]
    public void A_packed_world_becomes_a_normal_one_again()
    {
        using (var store = New(30))
        {
            PackAll(store);
            Save(store, RecordKind.Chunk, (WorldLayout.At(Column(3), 1), PackedSamples.Column(5, SampleKind.Air, 1).chunks[0]), (WorldLayout.At(Column(4), Height - 1), null), (WorldLayout.At(Column(50), 0), [9]));
            Save(store, RecordKind.MapRegion, (7, [7, 7]));
            Assert.True(store.Close());
        }
        Assert.Equal(saved.Values.Count(data => data != null) + 2, Ways.ToNormal(files.At("world")));
        using var normal = SmallWorldFiles.Connect(files.At("world") + Exchange.New);
        foreach (var ((kind, position), data) in saved)
        {
            Assert.Equal(data, SmallWorldFiles.Run(normal, $"select data from {WorldLayout.TableOf(kind)["mf_".Length..]} where position=$1", position));
        }
        Assert.Equal((long)saved.Count(record => record.Key.kind == RecordKind.Chunk && record.Value != null), SmallWorldFiles.Run(normal, "select count(*) from chunk"));
    }

    [Fact]
    public void Damaged_packed_records_come_back_from_a_backup()
    {
        using (var store = New(12))
        {
            PackAll(store);
            store.CopyTo(files.At("backup"));
            Assert.True(store.Close());
        }
        Spoil("update mf_column set data=x'01' where position=$1", Column(3));
        Spoil("update mf_tables set data=x'01'");
        Spoil("update mf_region set data=x'01' where position=2");
        Assert.Equal(3, Ways.Rescue(files.At("world"), files.At("backup")).Count);
        File.Move(files.At("world") + Exchange.New, files.At("world"), true);
        using var again = Open();
        CompareAll(again);
    }

    /// <summary>Before the old world is deleted. The bytes fit their checksum here, so what is done at opening doesn't find it.</summary>
    [Fact]
    public void Land_that_can_not_be_unpacked_is_found_by_the_check_of_an_open_world()
    {
        using (var store = New(40))
        {
            PackAll(store);
            Assert.True(store.Close());
        }
        long column = Column(7), sum, total;
        byte[] data;
        string world = files.At("world");
        using (var file = SmallWorldFiles.Connect(world))
        {
            data = (byte[])SmallWorldFiles.Run(file, "select data from mf_column where position=$1", column)!;
            sum = (long)SmallWorldFiles.Run(file, "select sum from mf_column where position=$1", column)!;
            total = (long)SmallWorldFiles.Run(file, "select total from mf_state")!;
        }
        int found = 0;
        for (int at = data.Length / 2; at < data.Length && found == 0; at += 11)
        {
            var spoiled = data.ToArray();
            spoiled[at] ^= 16;
            long other = WorldLayout.Sum(WorldLayout.Columns, column, spoiled);
            using (var file = SmallWorldFiles.Connect(world))
            {
                SmallWorldFiles.Run(file, "update mf_column set data=$1, sum=$2 where position=$3", spoiled, other, column);
                SmallWorldFiles.Run(file, "update mf_state set total=$1", unchecked(total - sum + other));
            }
            if (WorldCheck.Check(world).Verdict != Verdict.Sound) continue;
            using var store = Open();
            using var small = new SmallWorldConnection(store, new Quiet(), (_, _) => { });
            Assert.Equal(Verdict.Sound, store.Check().Verdict);
            Assert.Equal(Verdict.Damaged, small.CheckAll().Verdict);
            Assert.Equal(Trouble.Damaged, store.State);
            found++;
        }
        Assert.Equal(1, found);
    }

    sealed class Quiet : Vintagestory.API.Common.LoggerBase
    {
        protected override void LogImpl(Vintagestory.API.Common.EnumLogType logType, string format, params object[] args) { }
    }

    [Fact]
    public void Saving_over_a_damaged_packed_column_marks_damage_while_keeping_the_new_save()
    {
        using (var first = New(12))
        {
            PackAll(first);
            Assert.True(first.Close());
        }
        using var store = Open();
        Spoil("update mf_column set data=x'01' where position=$1", Column(3));
        store.Save(RecordKind.Chunk, [(WorldLayout.At(Column(3), 0), [42, 43])]);
        Assert.Equal(Trouble.Damaged, store.State);
        Assert.Equal([42, 43], store.Read(RecordKind.Chunk, WorldLayout.At(Column(3), 0)));
        Assert.False(store.Fold());
    }

    [Fact]
    public void Background_repack_across_two_table_generations_unpacks_and_compares_cleanly()
    {
        using var store = New(12);
        PackAll(store);
        Assert.Equal(1, Rows("mf_tables"));
        // Grow past LearnAgain so table #2 is trained, while column 2 was packed with table #1 and only one of its chunks is modified.
        for (int i = 12; i < 45; i++) SaveColumn(store, i, i);
        Save(store, RecordKind.Chunk, (WorldLayout.At(Column(2), 1), PackedSamples.Column(99, SampleKind.Ordinary, 1).chunks[0]));
        now += 100_000;
        PackAll(store);
        Assert.Equal(2, Rows("mf_tables"));
        Assert.Equal(0, Rows("mf_chunk"));
        CompareAll(store);
    }

    [Fact]
    public void Resetting_unpack_ahead_discards_stale_work_and_keeps_working()
    {
        using var store = New(12);
        PackAll(store);
        store.Expect(Enumerable.Range(0, 12).Select(Column), 2);
        store.WaitForAhead();
        var ahead = (UnpackAhead)AccessTools.Field(typeof(WorldStore), "ahead").GetValue(store)!;
        ahead.Reset();
        Assert.Equal(0, store.WaitingAhead);
        store.Expect(Enumerable.Range(0, 12).Select(Column), 2);
        store.WaitForAhead();
        Compare(store);
        Assert.True(store.TakenFromAhead > 0);
    }
}
