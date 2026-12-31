using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>The way in: a small world from one of the game. The game's file is only read.</summary>
internal static partial class Ways
{
    const int ColumnsAtOnce = 256, RegionsAtOnce = 16, ComparedAtOnce = 64;

    /// <summary>As many as help, and one core for the rest of the computer.</summary>
    static int Threads => Math.Clamp(Environment.ProcessorCount - 1, 1, 12);

    /// <summary>Why this world can't be made smaller, or null. The game may have it open. Doesn't look for damage.</summary>
    /// <param name="quick">Without looking at each record. That is done in any case before anything is made</param>
    public static string? WhyNotSmall(string world, bool quick = false)
    {
        try
        {
            using var plain = WorldCheck.Open(SafeFiles.Real(world), SqliteOpenMode.ReadOnly);
            using var state = plain.BeginTransaction(deferred: true);
            return WhyNotSmall(plain, state, quick);
        }
        catch (SqliteException e)
        {
            return $"The world can't be read: {e.Message}";
        }
    }

    /// <summary>If there is no room for it, how much is needed. Otherwise null.</summary>
    /// <param name="toSmall">Otherwise it becomes a normal one, which is never smaller than the small one. How big exactly is only known once it is looked into</param>
    public static string? NoRoomToChange(string world, bool toSmall, Func<string, long?>? freeOn = null)
    {
        world = SafeFiles.Real(world);
        long size = Size(world) + Size(world + "-wal");
        return NoRoom(world, toSmall ? AsSmall(size) : size, freeOn ?? SafeFiles.FreeSpace);
    }

    /// <summary>Real worlds became 12 to 20 % of what they were. If one doesn't, that is noticed while it is made, before the disk is full.</summary>
    static long AsSmall(long size) => size / 4 + Spare;

    /// <summary>What stays free on the disk while a world is made small. Others write there as well.</summary>
    const long Spare = 64L << 20;

    static string? WhyNotSmall(SqliteConnection plain, SqliteTransaction state, bool quick)
    {
        if (WorldCheck.IsSmall(plain, state)) return "This world is small already";
        // Another mod or another version of the game may keep something in there that nobody would find again.
        var expected = theirTables.ToDictionary(sql => sql.Split(' ')[2]);
        foreach (var row in Rows(plain, state, "select name, coalesce(sql,'') from sqlite_master where name not like 'sqlite\\_%' escape '\\'"))
        {
            string name = (string)row[0];
            if (!expected.Remove(name, out var sql)) return $"There is something in the world file that MikeFix doesn't know: {name}";
            if (sql != (string)row[1]) return $"The table {name} in the world file is not as this version of the game makes it";
        }
        if (expected.Count > 0) return $"The table {expected.Keys.First()} is missing in the world file";
        if (Rows(plain, state, "select savegameid from gamedata").Select(row => (long)row[0]).ToList() is not [1]) return "The table gamedata doesn't have exactly the one row of the game";
        if (Rows(plain, state, "select 1 from gamedata where typeof(data)<>'blob'").Any()) return "The one row of gamedata is empty";
        if (Rows(plain, state, "select playerid from playerdata where typeof(playeruid)<>'text' or typeof(data)<>'blob'").FirstOrDefault() is { } odd) return $"The player number {odd[0]} has no name or no content";
        if (Rows(plain, state, "select playeruid from playerdata group by playeruid having count(*)>1").FirstOrDefault() is { } twice) return $"The player {twice[0]} is in the world twice";
        if (quick) return null;
        foreach (var kind in Enum.GetValues<RecordKind>())
        {
            string outside = kind == RecordKind.Chunk ? "position<0" : $"position<0 or position>={1L << 54}";
            if (Rows(plain, state, $"select position from {TheirTable(kind)} where typeof(data)<>'blob' or {outside}").FirstOrDefault() is { } row) return $"The record {TheirTable(kind)} {row[0]} has no content or a place that can't be";
        }
        return null;
    }

    /// <summary>A small world with exactly the same content.</summary>
    /// <param name="note">Told how far it is</param>
    /// <param name="stop">Leaves everything as it was, with an <see cref="OperationCanceledException"/></param>
    /// <param name="freeOn">For tests</param>
    /// <returns>How many records are in it. All have been compared</returns>
    public static int ToSmall(string world, Action<string>? note = null, CancellationToken stop = default, Func<string, long?>? freeOn = null) => Prepare(world, AsSmall, null, world =>
    {
        string unfinished = world + Exchange.New + SafeFiles.Unfinished;
        using var plain = WorldCheck.Open(world, SqliteOpenMode.ReadOnly);
        // One state of it from the first row to the last comparison.
        using var state = plain.BeginTransaction(deferred: true);
        if (WhyNotSmall(plain, state, quick: false) is { } why) throw new NotPossibleException(why);
        // What is damaged now would be damaged for good, with checksums that say it is sound.
        if (Rows(plain, state, "pragma integrity_check").Select(row => (string)row[0]).ToList() is not ["ok"] and var problems) throw new NotPossibleException($"The world is damaged: {problems[0].Split('\n')[^1]}");
        stop.ThrowIfCancellationRequested();
        long least = ToExchange(world) + Spare;
        void Room()
        {
            if ((freeOn ?? SafeFiles.FreeSpace)(Path.GetDirectoryName(world)!) is { } free && free < least)
                throw new NotPossibleException($"This world doesn't get as small as others, and there is no room for that: only {Report.Readable(free)} are left free on its disk");
        }
        using (var small = WorldCheck.Open(unfinished, SqliteOpenMode.ReadWriteCreate))
        {
            // It counts only once it is flushed as a whole and compared.
            Run(small, null, "pragma journal_mode=memory");
            Run(small, null, "pragma synchronous=off");
            WorldLayout.Create(small);
            using var step = small.BeginTransaction();
            using (var filling = new Filling(plain, state, small, step, note, stop, Room)) filling.All();
            Room();
            step.Commit();
        }
        SafeFiles.Flush(unfinished);
        if (WorldCheck.Check(unfinished) is { Verdict: not Verdict.Sound } result) throw new IOException($"The new file is not sound ({result.Problems[0]}). Look at the disk");
        int records;
        // As the game will read it.
        using (var made = WorldCheck.Open(unfinished, SqliteOpenMode.ReadOnly))
        using (var madeState = made.BeginTransaction(deferred: true)) records = Compare(world, plain, state, unfinished, made, madeState, note, stop);
        SafeFiles.Replace(unfinished, world + Exchange.New);
        return records;
    }, freeOn);

    /// <summary>Runs on several threads and throws what went wrong first, as it was.</summary>
    static void OnThreads<T>(IEnumerable<T> work, CancellationToken stop, Func<Action<T>> start)
    {
        var failed = new ConcurrentQueue<System.Runtime.ExceptionServices.ExceptionDispatchInfo>();
        Parallel.ForEach(work, new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = stop }, () => (Action<T>?)null, (one, loop, _, mine) =>
        {
            try { (mine ??= start())(one); }
            catch (Exception e)
            {
                failed.Enqueue(System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e));
                loop.Stop();
            }
            return mine;
        }, _ => { });
        if (failed.TryDequeue(out var first)) first.Throw();
    }

    /// <summary>Tells every tenth of the way. From one thread at a time.</summary>
    sealed class Progress(Action<string>? note, string what, long all)
    {
        long done, told;

        public void Add(int more)
        {
            done += more;
            if (note == null || done * 10 / all == told) return;
            told = done * 10 / all;
            note($"{what}: {told * 10} %");
        }
    }

    /// <summary>Writes the content of a world of the game into an empty small one.</summary>
    sealed class Filling(SqliteConnection plain, SqliteTransaction state, SqliteConnection small, SqliteTransaction step, Action<string>? note, CancellationToken stop, Action room) : IDisposable
    {
        readonly Dictionary<long, byte[]> list = [];
        long total, unseen;

        /// <summary>However the land or what mods keep is made up, there is never much written without looking at the room.</summary>
        void Written(int bytes)
        {
            if ((unseen += bytes) < Spare / 4) return;
            unseen = 0;
            room();
        }

        public void All()
        {
            Run(small, step, "update mf_state set writer=1");
            total = (long)Rows(small, step, "select total from mf_state").Single()[0];
            Land();
            Regions();
            foreach (var (key, bits) in list.OrderBy(row => row.Key)) Add("mf_list(key, bits, sum)", key, bits, WorldLayout.Sum("mf_list", key, bits));
            foreach (var row in Rows(plain, state, "select playerid, playeruid, data from playerdata order by 1"))
            {
                Run(small, step, "insert into playerdata values($1,$2,$3)", row);
                long sum = WorldLayout.PlayerSum((long)row[0], (string)row[1], (byte[])row[2]);
                Run(small, step, "insert into mf_player(playerid, sum) values($1,$2)", row[0], sum);
                total = unchecked(total + sum);
                Written(((byte[])row[2]).Length);
            }
            var data = (byte[])Rows(plain, state, "select data from gamedata").Single()[0];
            Run(small, step, "insert into gamedata values(1,$1)", data);
            long game = WorldLayout.Sum("gamedata", 1, data);
            total = unchecked(total + game);
            // The number for the next player, also if the last one was deleted.
            Run(small, step, "delete from sqlite_sequence");
            foreach (var row in Rows(plain, state, "select name, seq from sqlite_sequence")) Run(small, step, "insert into sqlite_sequence values($1,$2)", row);
            Run(small, step, "update mf_state set total=$1, game=$2, writer=0", total, game);
        }

        readonly Dictionary<string, SqliteCommand> commands = [];

        /// <summary>Before the connections are closed, see <see cref="LandReader.Dispose"/>.</summary>
        public void Dispose()
        {
            foreach (var one in commands.Values) one.Dispose();
            foreach (var one in reading.Values) one.Dispose();
        }

        void Add(string table, long place, byte[] data, long sum)
        {
            if (!commands.TryGetValue(table, out var command))
            {
                commands[table] = command = small.CreateCommand();
                command.Transaction = step;
                command.CommandText = $"insert into {table} values($1,$2,$3)";
            }
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$1", place);
            command.Parameters.AddWithValue("$2", data);
            command.Parameters.AddWithValue("$3", sum);
            command.ExecuteNonQuery();
            total = unchecked(total + sum);
            Written(data.Length);
        }

        void Add(string table, long position, byte[] data) => Add(table + "(position, data, sum)", position, data, WorldLayout.Sum(table, position, data));

        void Fresh(RecordKind kind, long position, byte[] data) => Add(WorldLayout.TableOf(kind), position, data);

        void List(RecordKind kind, long position)
        {
            var (key, bit) = WorldLayout.InList(kind, position);
            if (!list.TryGetValue(key, out var bits)) list[key] = bits = new byte[WorldLayout.ListBytes];
            bits[bit >> 3] |= (byte)(1 << (bit & 7));
        }

        readonly Dictionary<RecordKind, SqliteCommand> reading = [];

        byte[] Read(RecordKind kind, long position)
        {
            if (!reading.TryGetValue(kind, out var command))
            {
                reading[kind] = command = plain.CreateCommand();
                command.Transaction = state;
                command.CommandText = $"select data from {TheirTable(kind)} where position=$1";
            }
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$1", position);
            return (byte[])command.ExecuteScalar()!;
        }

        IEnumerable<long> Positions(RecordKind kind) => Rows(plain, state, $"select position from {TheirTable(kind)} order by 1").Select(row => (long)row[0]);

        void Land()
        {
            var heights = new Dictionary<long, SortedSet<int>>();
            foreach (long position in Positions(RecordKind.Chunk))
            {
                List(RecordKind.Chunk, position);
                long column = WorldLayout.ColumnOf(position);
                if (!heights.TryGetValue(column, out var here)) heights[column] = here = [];
                here.Add(WorldLayout.HeightOf(position));
            }
            var complete = new List<long>();
            foreach (long column in Positions(RecordKind.MapChunk))
            {
                List(RecordKind.MapChunk, column);
                // At the edge of what was explored, nothing is above the map chunk yet.
                if (!heights.TryGetValue(column, out var here) || here.Max == here.Count - 1) complete.Add(column);
                else Fresh(RecordKind.MapChunk, column, Read(RecordKind.MapChunk, column));
            }
            (byte[] mapChunk, byte[][] chunks) Whole(long column) =>
                (Read(RecordKind.MapChunk, column), [.. (heights.GetValueOrDefault(column) ?? []).Select(height => Read(RecordKind.Chunk, WorldLayout.At(column, height)))]);

            using var tables = Learn(complete.Where(heights.ContainsKey).ToList(), Whole);
            ulong sum = tables?.Sum() ?? 0;
            var formats = new ConcurrentBag<ColumnFormat>();
            try
            {
                var progress = new Progress(note, "Packing", complete.Count);
                foreach (var part in complete.Chunk(ColumnsAtOnce))
                {
                    room();
                    var land = part.Select(Whole).ToArray();
                    var packed = new byte[]?[part.Length];
                    OnThreads(Enumerable.Range(0, part.Length), stop, () => i =>
                    {
                        if (!formats.TryTake(out var format)) format = new();
                        try { packed[i] = format.Pack(land[i].mapChunk, land[i].chunks, tables); }
                        finally { formats.Add(format); }
                    });
                    // Both the packing and its proof use the tables, so a bit that flipped in them would only be noticed at the comparison in the end.
                    if (tables != null && tables.Sum() != sum) throw new IOException("What was learned about the world has changed in memory. This can be a sign of bad memory in this computer");
                    for (int i = 0; i < part.Length; i++)
                    {
                        if (packed[i] != null) Add(WorldLayout.Columns, part[i], packed[i]!);
                        else
                        {
                            Fresh(RecordKind.MapChunk, part[i], land[i].mapChunk);
                            for (int y = 0; y < land[i].chunks.Length; y++) Fresh(RecordKind.Chunk, WorldLayout.At(part[i], y), land[i].chunks[y]);
                        }
                    }
                    progress.Add(part.Length);
                }
            }
            finally
            {
                foreach (var format in formats) format.Dispose();
            }
            foreach (long column in complete) heights.Remove(column);
            foreach (var (column, here) in heights.OrderBy(one => one.Key))
            foreach (int height in here) Fresh(RecordKind.Chunk, WorldLayout.At(column, height), Read(RecordKind.Chunk, WorldLayout.At(column, height)));
        }

        /// <summary>Null if there is too little to learn from.</summary>
        ColumnTables? Learn(List<long> complete, Func<long, (byte[] mapChunk, byte[][] chunks)> whole)
        {
            using var learning = new ColumnLearning();
            foreach (int i in ColumnLearning.Choose(complete.Select(column => ((int)(column & 0x3FFFFF), (int)(column >> 27 & 0x3FFFFF))).ToList()))
            {
                var (mapChunk, chunks) = whole(complete[i]);
                learning.Add(mapChunk, chunks);
            }
            if (learning.Count < WorldPacker.Least) return null;
            byte[] saved;
            using (var learned = learning.Build(1, Threads, stop)) saved = learned.Save();
            long sum = WorldLayout.Sum(WorldLayout.NameOfTables(learning.Count), 1, saved);
            Run(small, step, $"insert into {WorldLayout.Tables}(id, samples, data, sum) values(1,$1,$2,$3)", (long)learning.Count, saved, sum);
            total = unchecked(total + sum);
            // From the bytes, so that what is used is what is there.
            return LandReader.Tables(1, learning.Count, saved, sum) ?? throw new IOException("What was learned about the world can't be read back");
        }

        void Regions()
        {
            foreach (var part in Positions(RecordKind.MapRegion).Chunk(RegionsAtOnce))
            {
                room();
                var regions = part.Select(position => Read(RecordKind.MapRegion, position)).ToArray();
                var packed = new byte[]?[part.Length];
                OnThreads(Enumerable.Range(0, part.Length), stop, () => i => packed[i] = RegionFormat.Pack(regions[i]));
                for (int i = 0; i < part.Length; i++)
                {
                    List(RecordKind.MapRegion, part[i]);
                    if (packed[i] != null) Add(WorldLayout.Regions, part[i], packed[i]!);
                    else Fresh(RecordKind.MapRegion, part[i], regions[i]);
                }
            }
        }
    }

    /// <summary>Compares each record of a world of the game with a small one, whichever was made from the other, on connections of its own.</summary>
    /// <returns>How many there are</returns>
    static int Compare(string plainWorld, SqliteConnection plain, SqliteTransaction plainState, string smallWorld, SqliteConnection small, SqliteTransaction smallState,
        Action<string>? note = null, CancellationToken stop = default)
    {
        const string different = "The new file is not the same", look = "Look at the disk";
        int records = 0;
        var progress = new Progress(note, "Comparing", Math.Max(1, Enum.GetValues<RecordKind>().Sum(kind => (long)Rows(plain, plainState, $"select count(*) from {TheirTable(kind)}").Single()[0])));
        using (var land = LandReader.On(small, smallState))
        using (var readers = new Readers(smallWorld))
        {
            foreach (var kind in Enum.GetValues<RecordKind>())
            {
                var positions = Rows(plain, plainState, $"select position from {TheirTable(kind)}").Select(row => (long)row[0]).ToHashSet();
                if (!positions.SetEquals(land.Positions(kind))) throw new IOException($"{different}: it has other records in {TheirTable(kind)}. {look}");
                var sides = new ConcurrentBag<SqliteConnection>();
                try
                {
                    OnThreads(LandReader.ColumnByColumn(positions).Chunk(ComparedAtOnce), stop, () =>
                    {
                        var theirs = WorldCheck.Open(plainWorld, SqliteOpenMode.ReadOnly);
                        sides.Add(theirs);
                        return part => readers.With(reader =>
                        {
                            using var command = theirs.CreateCommand();
                            command.CommandText = $"select data from {TheirTable(kind)} where position=$1";
                            foreach (long position in part)
                            {
                                command.Parameters.Clear();
                                command.Parameters.AddWithValue("$1", position);
                                // Chunks hold zstd frames of the game, whose bytes may differ across zstd versions or levels while holding the same content.
                                if (command.ExecuteScalar() is not byte[] data || reader.Read(kind, position) is not { } got
                                    || !(kind == RecordKind.Chunk ? RecordContent.Same(data, got) : data.AsSpan().SequenceEqual(got)))
                                    throw new IOException($"{different} ({TheirTable(kind)} {position}). {look}");
                            }
                            Interlocked.Add(ref records, part.Length);
                            lock (progress) progress.Add(part.Length);
                        });
                    });
                }
                finally
                {
                    foreach (var side in sides) side.Dispose();
                }
            }
        }
        foreach (var (sql, _) in sameRows)
        {
            using var other = Rows(small, smallState, sql).GetEnumerator();
            foreach (var row in Rows(plain, plainState, sql))
            {
                if (!other.MoveNext() || !IsSame(row, other.Current)) throw new IOException($"{different} ({sql[..40]}…, {row[0]}). {look}");
                records++;
            }
            if (other.MoveNext()) throw new IOException($"{different}: one has more in it. {look}");
        }
        const string next = "select name, seq from sqlite_sequence order by name";
        if (!Rows(plain, plainState, next).SelectMany(row => row).SequenceEqual(Rows(small, smallState, next).SelectMany(row => row))) throw new IOException($"The new file has another number for the next player. {look}");
        return records;
    }

    /// <summary>Readers of a small world, one for each thread that needs one at the same time.</summary>
    sealed class Readers(string world) : IDisposable
    {
        readonly ConcurrentBag<(SqliteConnection connection, SqliteTransaction state, LandReader land)> free = [];

        public void With(Action<LandReader> work)
        {
            if (!free.TryTake(out var one))
            {
                var connection = WorldCheck.Open(world, SqliteOpenMode.ReadOnly);
                try
                {
                    var state = connection.BeginTransaction(deferred: true);
                    one = (connection, state, LandReader.On(connection, state));
                }
                catch
                {
                    connection.Dispose();
                    throw;
                }
            }
            try { work(one.land); }
            finally { free.Add(one); }
        }

        public void Dispose()
        {
            while (free.TryTake(out var one))
            {
                one.land.Dispose();
                one.state.Dispose();
                one.connection.Dispose();
            }
        }
    }
}
