using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Mods with a connection of their own to a small world, as GhostChunks has one.</summary>
[Collection("config")]
public sealed class SmallWorldOtherReadersTests : IDisposable
{
    sealed class Lines : LoggerBase
    {
        public readonly List<string> All = [];
        protected override void LogImpl(EnumLogType logType, string format, params object[] args)
        {
            lock (All) All.Add(logType + ": " + string.Format(format, args));
        }
    }

    static readonly string[] tables = ["chunk", "mapchunk", "mapregion"];
    const int Columns = 40, Height = 3;

    readonly SmallWorldFiles files = new();
    readonly Lines log = new();
    readonly SortedDictionary<long, byte[]>[] saved = [[], [], []];
    long now = 1_000_000;

    public void Dispose()
    {
        RecordTables.Reading = null;
        SqliteConnection.ClearAllPools();
        files.Dispose();
    }

    static long Column(int i) => 500 + i % 30 | (long)(700 + i / 30) << 27;

    void Save(WorldStore store, RecordKind kind, long position, byte[]? data)
    {
        store.Save(kind, [(position, data)]);
        if (data == null) saved[(int)kind].Remove(position);
        else saved[(int)kind][position] = data;
    }

    void SaveColumn(WorldStore store, int i, int seed)
    {
        var (map, chunks) = PackedSamples.Column(seed, SampleKind.Ordinary, Height);
        for (int y = 0; y < chunks.Length; y++) Save(store, RecordKind.Chunk, WorldLayout.At(Column(i), y), chunks[y]);
        Save(store, RecordKind.MapChunk, Column(i), map);
    }

    static WorldPacker Packer(WorldStore store) => new(store, _ => false, _ => false, _ => { }) { LeastToLearn = 10, EnoughToLearn = 20, LearnAgain = 40 };

    /// <summary>Most of it packed, some fresh, one deleted, one empty.</summary>
    WorldStore Make(string name = "world")
    {
        var store = WorldStore.CreateNew(files.At(name), () => now);
        for (int i = 0; i < Columns; i++) SaveColumn(store, i, i);
        for (int i = 0; i < 3; i++) Save(store, RecordKind.MapRegion, i, SmallWorldPackedRegionTests.Region(i));
        now += 100_000;
        using (var packer = Packer(store)) while (packer.Step()) { }
        SaveColumn(store, 3, 1003);
        Save(store, RecordKind.Chunk, WorldLayout.At(Column(5), 1), null);
        Save(store, RecordKind.Chunk, WorldLayout.At(Column(6), 1), []);
        return store;
    }

    static SqliteConnection Connect(string file, bool pooling = false, SqliteOpenMode mode = SqliteOpenMode.ReadOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = mode, Pooling = pooling }.ConnectionString);
        connection.Open();
        return connection;
    }

    static List<(long position, string? data)> Ask(SqliteConnection connection, string sql, params (string name, object value)[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        using var reader = command.ExecuteReader();
        var rows = new List<(long, string?)>();
        while (reader.Read()) rows.Add((reader.GetInt64(0), reader.FieldCount < 2 || reader.IsDBNull(1) ? null : Convert.ToHexString(reader.GetFieldValue<byte[]>(1))));
        return rows;
    }

    static object? One(SqliteConnection connection, string sql) => SmallWorldFiles.Run(connection, sql);

    /// <summary>.NET keeps connections for the next one who asks, with all that was added to them.</summary>
    [Fact]
    public void A_kept_connection_reads_the_normal_world_that_came_after()
    {
        string path;
        using (var store = Make())
        using (OtherReaders.Start(store, log))
        {
            path = store.Path;
            using var other = Connect(path, pooling: true);
            Assert.NotEmpty(Ask(other, "select position from mapchunk"));
        }
        foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
        using (var normal = SmallWorldFiles.Connect(path))
        {
            One(normal, "create table mapchunk (position integer primary key, data blob)");
            One(normal, "insert into mapchunk values(77, x'01')");
        }
        using var again = Connect(path, pooling: true);
        Assert.Equal([(77L, (string?)null)], Ask(again, "select position from mapchunk"));
    }

    [Fact]
    public void A_kept_connection_that_lacks_a_table_gets_it()
    {
        using var store = Make();
        using var readers = OtherReaders.Start(store, log);
        using (var first = Connect(store.Path, pooling: true)) One(first, "drop table temp.mapregion");
        using var again = Connect(store.Path, pooling: true);
        Assert.Equal(3, Ask(again, "select position from mapregion").Count);
    }

    [Fact]
    public void Tables_made_by_hand_without_a_world_are_refused()
    {
        using var store = Make();
        using var readers = OtherReaders.Start(store, log);
        using var other = Connect(store.Path);
        Assert.Throws<SqliteException>(() => One(other, "create virtual table temp.x using mf_records()"));
    }

    [Fact]
    public void They_read_the_same_as_in_a_normal_world()
    {
        using var store = Make();
        using var readers = OtherReaders.Start(store, log);
        // The game's own tables, with the same content.
        using var normal = SmallWorldFiles.Connect(files.At("normal"));
        for (int kind = 0; kind < 3; kind++)
        {
            One(normal, $"create table {tables[kind]} (position integer primary key, data blob)");
            foreach (var (position, data) in saved[kind]) SmallWorldFiles.Run(normal, $"insert into {tables[kind]} values($1,$2)", position, data);
        }
        using var small = Connect(store.Path);
        Assert.True(log.All.Count == 1 && log.All[0].Contains("Lets "), string.Join("\n", log.All));
        foreach (var (table, kind) in tables.Select((table, kind) => (table, kind)))
        {
            foreach (var (position, data) in saved[kind]) Assert.Equal([(1L, (string?)Convert.ToHexString(data))], Ask(small, $"SELECT 1, data FROM {table} WHERE position = @p", ("@p", position)));
            long middle = saved[kind].Keys.ElementAt(saved[kind].Count / 2);
            string[] questions =
            [
                $"select position, data from {table} order by position", $"select data is null, data from {table} order by position desc", $"select count(*) from {table}", $"select max(position) from {table}",
                $"select position, data from {table} where position > {middle} order by position limit 5", $"select position from {table} where position >= {middle} order by position", $"select position from {table} where position < {middle} order by position",
                $"select position from {table} where position > {middle} and position <= {middle + 40} order by position", $"select position, data from {table} where position in ({middle}, -5, 77, {middle + 1}) order by position",
                $"select position from {table} where position = {middle}.5", $"select position from {table} where position = '{middle}'", $"select position from {table} where position > 'a'", $"select position from {table} where position = null",
                $"select position from {table} where rowid = {middle}", $"select a.position, b.data from {table} a join {table} b on a.position = b.position order by a.position", $"select sum(length(data)) from {table}",
                $"select position from {table} where position = {long.MaxValue} or position = {long.MinValue}", $"select position from {table} where position > {long.MaxValue}",
            ];
            foreach (string question in questions) Assert.Equal(Ask(normal, question), Ask(small, question));
        }
        // Page by page, as GhostChunks does it.
        long after = -1;
        var all = new List<long>();
        while (Ask(small, "SELECT position FROM mapchunk WHERE position > @after ORDER BY position LIMIT @n", ("@after", after), ("@n", 7)) is { Count: > 0 } page)
        {
            all.AddRange(page.Select(row => row.position));
            after = all[^1];
        }
        Assert.Equal(saved[1].Keys, all);
        Assert.Contains(log.All, line => line.StartsWith("Notification: Lets ") && line.EndsWith(" read the small world"));
        Assert.Single(log.All);
    }

    [Fact]
    public void They_can_change_nothing_and_the_file_itself_stays_locked()
    {
        using var store = Make();
        using var readers = OtherReaders.Start(store, log);
        using var other = Connect(store.Path, mode: SqliteOpenMode.ReadWrite);
        long there = saved[0].Keys.First();
        foreach (string change in new[] { $"delete from chunk where position={there}", "update chunk set data=x'00'", "insert into chunk values(1,x'00')", "insert or replace into mapchunk values(1,x'00')", "delete from main.chunk", "select count(*) from main.chunk" })
            Assert.Throws<SqliteException>(() => One(other, change));
        Assert.Equal(saved[0][there], store.Read(RecordKind.Chunk, there));
        Assert.Equal(Verdict.Sound, store.Check(deep: true).Verdict);
        // Nothing of it is in the file.
        Assert.Null(WorldLayout.Unexpected(other, null));
    }

    [Fact]
    public void Without_it_or_after_closing_they_find_it_locked()
    {
        using var store = Make();
        using (var before = Connect(store.Path)) Assert.Throws<SqliteException>(() => One(before, "select data from chunk"));
        var readers = OtherReaders.Start(store, log);
        // Ours has to see the file as it is.
        using (var ours = WorldCheck.Open(store.Path, SqliteOpenMode.ReadOnly)) Assert.Throws<SqliteException>(() => One(ours, "select data from chunk"));
        using var open = Connect(store.Path);
        Assert.NotNull(One(open, "select data from chunk"));
        // Another world is none of our business.
        using (var other = SmallWorldFiles.Connect(files.At("other"))) Assert.Null(One(other, "select 1 from temp.sqlite_master"));
        readers!.Dispose();
        Assert.Contains("closed", Assert.Throws<SqliteException>(() => One(open, "select data from chunk")).Message);
        using (var late = Connect(store.Path)) Assert.Throws<SqliteException>(() => One(late, "select data from chunk"));
    }

    /// <summary>A pool hands out a connection again that already has the tables, perhaps from before the world was closed.</summary>
    [Fact]
    public void A_connection_from_a_pool_works_again_after_the_world_was_opened_again()
    {
        long there;
        using (var store = Make())
        {
            using var readers = OtherReaders.Start(store, log);
            there = saved[0].Keys.First();
            for (int i = 0; i < 3; i++) using (var pooled = Connect(store.Path, pooling: true)) Assert.Equal(saved[0][there], One(pooled, $"select data from chunk where position={there}"));
        }
        using (var store = WorldStore.Open(files.At("world"), () => now))
        {
            using var readers = OtherReaders.Start(store, log);
            Save(store, RecordKind.Chunk, there, [1, 2, 3]);
            using var pooled = Connect(store.Path, pooling: true);
            Assert.Equal(new byte[] { 1, 2, 3 }, One(pooled, $"select data from chunk where position={there}"));
        }
    }

    [Fact]
    public void What_is_saved_or_deleted_meanwhile_counts_at_once()
    {
        using var store = Make();
        using var readers = OtherReaders.Start(store, log);
        using var other = Connect(store.Path);
        using var command = other.CreateCommand();
        command.CommandText = "select position, data from mapchunk where position > -1 order by position";
        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
            // Deleted between two rows: left out, never null.
            Save(store, RecordKind.MapChunk, saved[1].Keys.ElementAt(1), null);
            var rest = new List<long>();
            while (reader.Read())
            {
                Assert.False(reader.IsDBNull(1));
                rest.Add(reader.GetInt64(0));
            }
            Assert.Equal(saved[1].Keys.Skip(1), rest);
        }
        Assert.Equal(saved[1].Keys, Ask(other, "select position from mapchunk order by position").Select(row => row.position));
        Save(store, RecordKind.MapChunk, 12345, [9]);
        Assert.Equal(saved[1].Keys, Ask(other, "select position from mapchunk order by position").Select(row => row.position));
    }

    [Fact]
    public void An_error_while_reading_is_one_of_SQLite_and_the_next_question_works()
    {
        using var store = Make();
        using var readers = OtherReaders.Start(store, log);
        using var other = Connect(store.Path);
        foreach (string question in new[] { $"select data from chunk where position={saved[0].Keys.First()}", "select position, data from chunk", "select count(data) from chunk" })
        {
            RecordTables.Reading = () => throw new InvalidOperationException("planted");
            Assert.Contains("planted", Assert.Throws<SqliteException>(() => One(other, question)).Message);
            RecordTables.Reading = null;
            Assert.NotNull(One(other, question));
        }
    }

    /// <summary>Several readers with connections of their own, while the game saves, land is packed, memory is cleaned up, and at last the world is closed under them.</summary>
    [Fact]
    public void Many_at_once_beside_saving_and_packing_until_the_world_is_closed()
    {
        var store = Make();
        var readers = OtherReaders.Start(store, log);
        // One record always goes through the same few contents, each of which is whole.
        long busy = WorldLayout.At(Column(7), 0);
        var contents = Enumerable.Range(0, 4).Select(i => PackedSamples.Column(2000 + i, SampleKind.Ordinary, Height).chunks[0]).ToArray();
        store.Save(RecordKind.Chunk, [(busy, contents[0])]);
        var still = saved[0].Where(record => record.Key != busy).ToArray();
        bool closing = false, stop = false;
        int read = 0, refused = 0;
        // Threads of their own: those of the pool may all be busy with other tests.
        var threads = Enumerable.Range(0, 4).Select(n => Task.Factory.StartNew(() =>
        {
            var random = new Random(n);
            while (!Volatile.Read(ref stop))
            {
                bool mayFail = Volatile.Read(ref closing);
                try
                {
                    using var other = Connect(store.Path);
                    for (int i = 0; i < 50 && !Volatile.Read(ref stop); i++)
                    {
                        mayFail = Volatile.Read(ref closing);
                        var (position, data) = still[random.Next(still.Length)];
                        Assert.Equal(data, One(other, $"select data from chunk where position={position}"));
                        Assert.Contains((byte[])One(other, $"select data from chunk where position={busy}")!, contents);
                        if (i % 10 == 0) Assert.Equal((long)saved[1].Count, One(other, "select count(*) from mapchunk"));
                        Interlocked.Increment(ref read);
                    }
                }
                catch (SqliteException) when (mayFail || Volatile.Read(ref closing)) { Interlocked.Increment(ref refused); }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        using (var packer = Packer(store))
        {
            var time = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; time.ElapsedMilliseconds < 3000 || Volatile.Read(ref read) <= 100 && time.ElapsedMilliseconds < 60_000 && !threads.Any(thread => thread.IsFaulted); i++)
            {
                store.Save(RecordKind.Chunk, [(busy, contents[i % 4])]);
                Interlocked.Add(ref now, 100_000);
                packer.Step();
                if (i % 5 == 0) GC.Collect();
            }
        }
        Volatile.Write(ref closing, true);
        readers!.Dispose();
        store.Close();
        SpinWait.SpinUntil(() => Volatile.Read(ref refused) > 8, 30_000);
        Volatile.Write(ref stop, true);
        Task.WaitAll(threads);
        Assert.True(read > 100, $"only {read} rounds");
        Assert.True(refused > 0);
        using var again = WorldStore.Open(files.At("world"));
        Assert.Equal(Verdict.Sound, again.Check(deep: true).Verdict);
    }
}
