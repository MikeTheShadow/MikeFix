using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>Why something can't be done, in words for the player. Nothing has been changed.</summary>
internal sealed class NotPossibleException(string message) : Exception(message);

/// <param name="Kept">Saves of the log that are in the new file</param>
/// <param name="Bytes">Of the log, that are not</param>
internal sealed record Loss(int Kept, long Bytes);

/// <summary>
/// The ways out for a world that doesn't open any more, or that shall be a normal one again. Each makes a complete, checked file beside the world, with
/// <see cref="Exchange.New"/> behind the name, for <see cref="Exchange.Put"/>. The world, its log and the backups are only read.
/// </summary>
internal static partial class Ways
{
    /// <param name="backup">A copy of the world, or an old one that was kept with its log (also the normal world from before converting)</param>
    public static void Restore(string world, string backup) => Prepare(world, size => size, backup = SafeFiles.Real(backup), world =>
    {
        if (!File.Exists(backup)) throw new NotPossibleException($"There is no file {backup}");
        if (SafeFiles.IsSame(world, backup)) throw new NotPossibleException("That is the world itself, not a backup of it");
        var result = WorldCheck.Check(backup);
        if (result.Verdict == Verdict.Sound)
        {
            WorldStore.CopyChecked(backup, world + Exchange.New);
            return true;
        }
        if (result.Verdict == Verdict.UnknownFormat && IsSoundNormal(backup))
        {
            CopyNormalChecked(backup, world + Exchange.New);
            return true;
        }
        throw new NotPossibleException($"This backup can't be used, it is not sound: {result.Problems[0]}");
    });

    /// <summary>A normal world of the game, as kept beside a small world from before converting. Never mistakes a small world of a newer format for a normal one.</summary>
    static bool IsSoundNormal(string path)
    {
        if (Size(path + "-journal") > 0) return false;
        try
        {
            if (WorldCheck.IsSmallWithoutLog(path)) return false;
            using var connection = WorldCheck.Open(path, SqliteOpenMode.ReadOnly, 5);
            if (WorldCheck.IsSmall(connection)) return false;
            if (Convert.ToInt64(Rows(connection, null, "select count(*) from sqlite_master where type='table' and name in ('chunk', 'mapchunk', 'mapregion', 'gamedata', 'playerdata')").Single()[0]) != 5) return false;
            if (WorldLog.HasSavesAfterDamage(path, Convert.ToInt32(Rows(connection, null, "pragma page_size").Single()[0]))) return false;
            return Rows(connection, null, "pragma integrity_check").Select(row => (string)row[0]).ToList() is ["ok"];
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Copies a normal world with its log into one file, checks it with SQLite, and gives it its name only if it is sound.</summary>
    static void CopyNormalChecked(string from, string target)
    {
        string unfinished = target + SafeFiles.Unfinished;
        foreach (var end in new[] { "", "-journal", "-wal", "-shm" }) SafeFiles.Delete(unfinished + end);
        try
        {
            using (var own = WorldCheck.Open(from, SqliteOpenMode.ReadOnly, 5))
            using (var copy = own.CreateCommand())
            {
                copy.CommandTimeout = 0;
                copy.CommandText = "vacuum into $1";
                copy.Parameters.AddWithValue("$1", unfinished);
                copy.ExecuteNonQuery();
            }
            SafeFiles.Flush(unfinished);
            if (!IsSoundNormal(unfinished)) throw new WorldDamagedException("The copy of the normal world is not sound");
            SafeFiles.Replace(unfinished, target);
        }
        catch (Exception e)
        {
            try
            {
                foreach (var end in new[] { "", "-journal", "-wal", "-shm" }) SafeFiles.Delete(unfinished + end);
            }
            catch (Exception other) when (other is IOException or UnauthorizedAccessException) { }
            if (WorldCheck.IsDamage(e)) throw new WorldDamagedException(e.Message, e);
            if (e is SqliteException) throw new IOException(e.Message, e);
            throw;
        }
    }

    /// <summary>The world with the saves of its log up to the damage, or without that log if it doesn't belong there.</summary>
    public static Loss WithoutRest(string world) => Prepare(world, size => size * 2, null, world =>
    {
        var result = WorldCheck.Check(world);
        if (result.Verdict == Verdict.Sound) throw new NotPossibleException("The world and its log are sound. There is nothing to leave out");
        if (result.Verdict == Verdict.Unavailable) throw new IOException(result.Problems[0]);
        long length = new FileInfo(world + "-wal") is { Exists: true } log ? log.Length : 0;
        if (length > 0 && result.Verdict is Verdict.BadLog or Verdict.DamagedLog or Verdict.Damaged)
        {
            SafeFiles.Copy(world, world + Exchange.Work);
            var part = WorldLog.SoundPart(world, PageSize(world + Exchange.Work));
            foreach (var (header, end, steps) in part.Steps > 0 ? new[] { part, default } : [default])
            {
                if (steps > 0) CopyStart(world + "-wal", header!, end, world + Exchange.Work + "-wal");
                else RemoveWork(world, "-wal", "-shm");
                if (WorldCheck.Check(world + Exchange.Work).Verdict != Verdict.Sound) continue;
                WorldStore.CopyChecked(world + Exchange.Work, world + Exchange.New);
                return new Loss(steps, Math.Max(0, length - (steps > 0 ? end : WorldLog.HeaderBytes)));
            }
        }
        throw new NotPossibleException($"The world itself is damaged, so leaving out a part of the log doesn't help ({result.Problems[0]}). Use a backup");
    });

    static void CopyStart(string log, byte[] header, long end, string target)
    {
        using var from = SafeFiles.Reading(log);
        using var to = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
        to.Write(header);
        from.Position = header.Length;
        var part = new byte[1 << 20];
        for (long left = end - header.Length; left > 0;)
        {
            int read = from.Read(part, 0, (int)Math.Min(left, part.Length));
            if (read == 0) throw new EndOfStreamException($"{log} has become shorter");
            to.Write(part, 0, read);
            left -= read;
        }
    }

    // ---- a normal world

    // Word for word as the game makes them.
    static readonly string[] theirTables =
    [
        "CREATE TABLE chunk (position integer PRIMARY KEY, data BLOB)",
        "CREATE TABLE mapchunk (position integer PRIMARY KEY, data BLOB)",
        "CREATE TABLE mapregion (position integer PRIMARY KEY, data BLOB)",
        "CREATE TABLE gamedata (savegameid integer PRIMARY KEY, data BLOB)",
        "CREATE TABLE playerdata (playerid integer PRIMARY KEY AUTOINCREMENT, playeruid TEXT, data BLOB)",
        "CREATE INDEX index_playeruid on playerdata(playeruid)"
    ];

    /// <summary>What has to be the same in both, besides the land.</summary>
    static readonly (string select, string insert)[] sameRows =
    [
        ("select savegameid, data from gamedata order by 1", "insert into gamedata values($1,$2)"),
        ("select playerid, playeruid, data from playerdata order by 1", "insert into playerdata values($1,$2,$3)")
    ];

    /// <summary>A file as the game makes it, without anything of MikeFix. Works with every version of the game.</summary>
    /// <returns>How many records are in it. All have been compared</returns>
    /// <param name="freeOn">What is free on the disk of a folder, if not what the system says</param>
    /// <param name="note">Told how far it is</param>
    /// <param name="stop">Leaves everything as it was, with an <see cref="OperationCanceledException"/></param>
    public static int ToNormal(string world, Func<string, long?>? freeOn = null, Action<string>? note = null, CancellationToken stop = default) => Prepare(world, size => size, null, world =>
    {
        var result = WorldCheck.Check(world);
        if (result.Verdict == Verdict.Unavailable) throw new IOException(result.Problems[0]);
        if (result.Verdict is Verdict.BadLog or Verdict.DamagedLog) throw new NotPossibleException($"The log beside the world is damaged or belongs to another copy ({result.Problems[0]}). Use without-rest first");
        if (result.Verdict != Verdict.Sound) throw new NotPossibleException($"The world has to be sound for this, and it is not: {result.Problems[0]}");

        string unfinished = world + Exchange.New + SafeFiles.Unfinished;
        int records = 0;
        using (var small = WorldCheck.Open(world, SqliteOpenMode.ReadOnly))
        // One state of it from the first row to the last comparison.
        using (var state = small.BeginTransaction(deferred: true))
        using (var land = LandReader.On(small, state))
        {
            if (NoRoom(world, SizeAsNormal(small, state, land, Size(world) + Size(world + "-wal")), freeOn ?? SafeFiles.FreeSpace) is { } why) throw new NotPossibleException(why);
            using (var normal = WorldCheck.Open(unfinished, SqliteOpenMode.ReadWriteCreate))
            {
                // It counts only once it is flushed as a whole and compared.
                Run(normal, null, "pragma journal_mode=memory");
                Run(normal, null, "pragma synchronous=off");
                using var step = normal.BeginTransaction();
                foreach (var table in theirTables) Run(normal, step, table);
                using var readers = new Readers(world);
                var positions = Enum.GetValues<RecordKind>().ToDictionary(kind => kind, land.Positions);
                var progress = new Progress(note, "Unpacking", Math.Max(1, positions.Values.Sum(all => (long)all.Count)));
                foreach (var kind in Enum.GetValues<RecordKind>())
                {
                    using var write = normal.CreateCommand();
                    write.Transaction = step;
                    write.CommandText = $"insert into {TheirTable(kind)} values($1,$2)";
                    foreach (var part in LandReader.ColumnByColumn(positions[kind]).Chunk(ComparedAtOnce * Threads * 4))
                    {
                        var data = new byte[]?[part.Length];
                        // Pieces of neighbours, so that a column isn't unpacked on several threads.
                        OnThreads(Enumerable.Range(0, (part.Length + ComparedAtOnce - 1) / ComparedAtOnce), stop, () => piece => readers.With(reader =>
                        {
                            for (int i = piece * ComparedAtOnce; i < Math.Min(part.Length, (piece + 1) * ComparedAtOnce); i++) data[i] = reader.Read(kind, part[i]);
                        }));
                        for (int i = 0; i < part.Length; i++)
                        {
                            write.Parameters.Clear();
                            write.Parameters.AddWithValue("$1", part[i]);
                            write.Parameters.AddWithValue("$2", data[i]);
                            write.ExecuteNonQuery();
                        }
                        progress.Add(part.Length);
                    }
                }
                foreach (var (from, insert) in sameRows)
                {
                    using var write = normal.CreateCommand();
                    write.Transaction = step;
                    write.CommandText = insert;
                    foreach (var row in Rows(small, state, from))
                    {
                        write.Parameters.Clear();
                        for (int i = 0; i < row.Length; i++) write.Parameters.AddWithValue("$" + (i + 1), row[i]);
                        write.ExecuteNonQuery();
                    }
                }
                // The number for the next player, also if the last one was deleted.
                Run(normal, step, "delete from sqlite_sequence");
                foreach (var row in Rows(small, state, "select name, seq from sqlite_sequence")) Run(normal, step, "insert into sqlite_sequence values($1,$2)", row);
                step.Commit();
            }
            SafeFiles.Flush(unfinished);

            using var again = WorldCheck.Open(unfinished, SqliteOpenMode.ReadOnly);
            if (Rows(again, null, "pragma integrity_check").Select(row => (string)row[0]).ToList() is not ["ok"]) throw new IOException("The new file is damaged. Look at the disk");
            using var stateAgain = again.BeginTransaction(deferred: true);
            // Unpacked once more for this, by readers that have nothing in memory from the first time.
            records = Compare(unfinished, again, stateAgain, world, small, state, note, stop);
        }
        SafeFiles.Replace(unfinished, world + Exchange.New);
        return records;
    });

    static string TheirTable(RecordKind kind) => WorldLayout.TableOf(kind)["mf_".Length..];

    static bool IsSame(object[] one, object[] other) =>
        one.Length == other.Length && one.Zip(other).All(pair => pair is (byte[] a, byte[] b) ? a.AsSpan().SequenceEqual(b) : pair.First.Equals(pair.Second));

    // ---- damaged records

    /// <summary>
    /// Takes damaged records from a backup, but only if they are exactly what was saved last: the checksum of the content is stored apart from it, and
    /// the total says if those checksums can be trusted. So nothing older gets into the world.
    /// </summary>
    /// <returns>What was replaced</returns>
    public static IReadOnlyList<string> Rescue(string world, string backup) => Prepare(world, size => size * 2, null, world =>
    {
        backup = SafeFiles.Real(backup);
        var result = WorldCheck.Check(world);
        if (result.Verdict == Verdict.Sound) throw new NotPossibleException("The world is sound. There is nothing to replace");
        if (result.Verdict == Verdict.Unavailable) throw new IOException(result.Problems[0]);
        if (result.Verdict is Verdict.BadLog or Verdict.DamagedLog) throw new NotPossibleException("Here the log is what is damaged. Use without-rest");
        // SQLite would write behind the last sound save, over all that comes after the damage.
        if (WorldLog.HasSavesAfterDamage(world, PageSize(world))) throw new NotPossibleException("The log is damaged as well, and holds saves that would be lost. Restore a backup as a whole");
        if (WorldCheck.Check(backup) is { Verdict: not Verdict.Sound } other) throw new NotPossibleException($"This backup can't be used, it is not sound: {other.Problems[0]}");

        SafeFiles.Copy(world, world + Exchange.Work);
        if (new FileInfo(world + "-wal") is { Exists: true, Length: > 0 }) SafeFiles.Copy(world + "-wal", world + Exchange.Work + "-wal");
        var replaced = new List<string>();
        var missing = new List<string>();
        using (var from = WorldCheck.Open(backup, SqliteOpenMode.ReadOnly))
        using (var to = WorldCheck.Open(world + Exchange.Work, SqliteOpenMode.ReadWrite))
        using (var step = to.BeginTransaction())
        {
            var state = Rows(to, step, "select total, game, world from mf_state").Single();
            long total = unchecked(WorldLayout.Sum("mf_state", 1, state[2] as byte[]) + (long)state[1]);
            foreach (var table in new[] { "mf_chunk", "mf_mapchunk", "mf_mapregion", "mf_list", "mf_player", WorldLayout.Columns, WorldLayout.Regions, WorldLayout.Tables })
            foreach (var row in Rows(to, step, $"select sum from {table}")) total = unchecked(total + (long)row[0]);
            if (total != (long)state[0]) throw new NotPossibleException("Checksums or whole records are missing in this world, so nobody can say which content would be the right one. Use a backup");

            Run(to, step, "update mf_state set writer=1");
            foreach (var (table, key, content) in new[] { ("mf_chunk", "position", "data"), ("mf_mapchunk", "position", "data"), ("mf_mapregion", "position", "data"), ("mf_list", "key", "bits"), (WorldLayout.Columns, "position", "data"), (WorldLayout.Regions, "position", "data") })
            {
                foreach (var row in Rows(to, step, $"select {key}, sum, {content} from {table}").Where(row => WorldLayout.Sum(table, (long)row[0], row[2] as byte[]) != (long)row[1]).ToList())
                {
                    var found = Rows(from, null, $"select {content} from {table} where {key}=$1", row[0]).FirstOrDefault();
                    if (Note($"{table} {row[0]}", found != null && WorldLayout.Sum(table, (long)row[0], found[0] as byte[]) == (long)row[1])) Run(to, step, $"update {table} set {content}=$2 where {key}=$1", row[0], found![0]);
                }
            }
            foreach (var row in Rows(to, step, $"select id, sum, samples, data from {WorldLayout.Tables}").Where(row => TablesSum(row[0], row[2], row[3]) != (long)row[1]).ToList())
            {
                var found = Rows(from, null, $"select samples, data from {WorldLayout.Tables} where id=$1", row[0]).FirstOrDefault();
                if (Note($"{WorldLayout.Tables} {row[0]}", found != null && TablesSum(row[0], found[0], found[1]) == (long)row[1])) Run(to, step, $"update {WorldLayout.Tables} set samples=$2, data=$3 where id=$1", row[0], found![0], found[1]);
            }
            foreach (var row in Rows(to, step, "select m.playerid, m.sum, p.playeruid, p.data from mf_player m left join playerdata p not indexed on p.playerid=m.playerid").Where(row => PlayerSum(row[0], row[2], row[3]) != (long)row[1]).ToList())
            {
                var found = Rows(from, null, "select playeruid, data from playerdata not indexed where playerid=$1", row[0]).FirstOrDefault();
                if (Note($"player number {row[0]}", found != null && PlayerSum(row[0], found[0], found[1]) == (long)row[1])) Run(to, step, "insert or replace into playerdata values($1,$2,$3)", row[0], found![0], found[1]);
            }
            if (Rows(to, step, "select data from gamedata where savegameid=1").FirstOrDefault() is var game && (long)state[1] != 0 && (game == null || WorldLayout.Sum("gamedata", 1, game[0] as byte[]) != (long)state[1]))
            {
                var found = Rows(from, null, "select data from gamedata where savegameid=1").FirstOrDefault();
                if (Note("gamedata", found != null && WorldLayout.Sum("gamedata", 1, found[0] as byte[]) == (long)state[1])) Run(to, step, "insert or replace into gamedata values(1,$1)", found![0]);
            }
            Run(to, step, "update mf_state set writer=0");
            if (missing.Count > 0) throw new NotPossibleException($"This backup doesn't have what was saved last of: {string.Join(", ", missing.Take(10))}{(missing.Count > 10 ? $" and {missing.Count - 10} more" : "")}. Try another backup, or restore one as a whole");
            step.Commit();
        }
        if (replaced.Count == 0) throw new NotPossibleException($"No single record is damaged, but something else: {result.Problems[0]}. Restore a backup as a whole");
        if (WorldCheck.Check(world + Exchange.Work) is { Verdict: not Verdict.Sound } still) throw new NotPossibleException($"More is damaged than single records: {still.Problems[0]}. Restore a backup as a whole");
        WorldStore.CopyChecked(world + Exchange.Work, world + Exchange.New);
        return (IReadOnlyList<string>)replaced;

        bool Note(string name, bool found)
        {
            (found ? replaced : missing).Add(name);
            return found;
        }
        static long TablesSum(object number, object samples, object data) => WorldLayout.Sum(WorldLayout.NameOfTables((long)samples), (long)number, data as byte[]);
        static long PlayerSum(object number, object uid, object data) => WorldLayout.PlayerSum((long)number, uid as string, data as byte[]);
    });

    // ---- for all of them

    /// <param name="made">How big everything that is made can become, from the size of the source</param>
    /// <param name="source">What the new file is made from. Null for the world itself</param>
    /// <param name="work">Gets the real file, if the world is a link. Its log lies beside that one</param>
    static T Prepare<T>(string world, Func<long, long> made, string? source, Func<string, T> work, Func<string, long?>? freeOn = null)
    {
        world = SafeFiles.Real(world);
        source ??= world;
        if (new FileInfo(world + "-journal") is { Exists: true, Length: > 0 }) throw new NotPossibleException($"{Path.GetFileName(world)}-journal is beside the world: a step was cut off. Open the world once with the game, which undoes it");
        if (Exchange.InUse(world)) throw new NotPossibleException("The world is in use. Close the game or the server first");
        Exchange.RemovePrepared(world);
        if (NoRoom(world, made(Size(source) + Size(source + "-wal")), freeOn ?? SafeFiles.FreeSpace) is { } why) throw new NotPossibleException(why);
        try
        {
            return work(world);
        }
        catch (Exception e)
        {
            Exchange.RemovePrepared(world);
            if (e is WorldDamagedException || WorldCheck.IsDamage(e) || e is InvalidCastException or InvalidOperationException) throw new NotPossibleException($"Too much is damaged for this: {e.Message}");
            if (e is SqliteException) throw new IOException(e.Message, e);
            throw;
        }
        finally
        {
            RemoveWork(world, "", "-wal", "-shm", "-journal");
        }
    }

    /// <summary>How big a normal world will be, from some of what is packed.</summary>
    static long SizeAsNormal(SqliteConnection small, SqliteTransaction state, LandReader land, long size)
    {
        // What isn't packed stays as it is. Some more, because pages are never full.
        return size + More(WorldLayout.Columns, 100, column => land.Column(column) is { } one ? one.mapChunk.Length + one.chunks.Sum(chunk => (long)chunk.Length) : 0)
            + More(WorldLayout.Regions, 10, region => land.Read(RecordKind.MapRegion, region)?.Length ?? 0);

        long More(string table, int looked, Func<long, long> opened)
        {
            var all = Rows(small, state, $"select position, length(data) from {table}").Select(row => (position: (long)row[0], packed: (long)row[1])).ToList();
            // Neighbours are alike, so they are taken from all over the world.
            var some = all.Where((_, i) => i % Math.Max(1, all.Count / looked) == 0).ToList();
            return some.Count == 0 ? 0 : (long)(all.Sum(one => one.packed) * Math.Max(0, some.Sum(one => opened(one.position)) * 1.1 / some.Sum(one => one.packed) - 1));
        }
    }

    /// <summary>For the new file, and a copy of the old one where it can't just get another name. Null if there is enough.</summary>
    /// <param name="made">How big the new file and all that is needed to make it can become</param>
    static string? NoRoom(string world, long made, Func<string, long?> freeOn)
    {
        long need = made + ToExchange(world);
        long free = freeOn(Path.GetDirectoryName(world)!) ?? long.MaxValue;
        return free < need ? $"This needs {Report.Readable(need)} free on the disk of the world, and there are only {Report.Readable(free)}" : null;
    }

    /// <summary>What is needed beside the new file until it is in place.</summary>
    static long ToExchange(string world) => (SafeFiles.KnowsLinks(world) ? 0 : Size(world)) + Size(world + "-wal") * 2 + (16L << 20);

    static long Size(string file) => Report.Size(file);

    static void RemoveWork(string world, params string[] ends)
    {
        foreach (var end in ends) SafeFiles.Delete(world + Exchange.Work + end);
    }

    static int PageSize(string world)
    {
        using var file = SafeFiles.Reading(world);
        var start = new byte[18];
        file.ReadExactly(start);
        // 65536 doesn't fit in there and is written as 1.
        return (start[16] << 8 | start[17]) is var size && size == 1 ? 65536 : size;
    }

    static void Run(SqliteConnection connection, SqliteTransaction? step, string sql, params object[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = step;
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i]);
        command.ExecuteNonQuery();
    }

    static IEnumerable<object[]> Rows(SqliteConnection connection, SqliteTransaction? step, string sql, params object[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = step;
        command.CommandTimeout = 0;
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i]);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            yield return row;
        }
    }
}
