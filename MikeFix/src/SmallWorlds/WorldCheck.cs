using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Packed;
using SQLitePCL;

namespace MikeFix.SmallWorlds;

internal enum Verdict
{
    Sound,
    Damaged,
    /// <summary>
    /// The world file by itself is sound, but not together with the log beside it. That one belongs to another copy, or is damaged itself; then it still
    /// holds what was saved last.
    /// </summary>
    BadLog,
    /// <summary>The log belongs to this world, but is damaged in the middle: whole saves come after a spot that SQLite can't get past.</summary>
    DamagedLog,
    UnknownFormat,
    /// <summary>It can't be read right now: in use, not allowed, missing, or the disk doesn't answer. That says nothing about the world.</summary>
    Unavailable
}

internal sealed record Result(Verdict Verdict, IReadOnlyList<string> Problems);

/// <summary>Reads a whole small world and compares it with its checksums, its list and its total. Changes nothing itself; only SQLite takes
/// back a step that was cut off while the world file itself was being changed.</summary>
internal static class WorldCheck
{
    const int MostProblems = 1000;

    /// <summary>A connection that leaves the log alone when it is closed.</summary>
    /// <param name="wait">How many seconds to wait if someone else is using the world</param>
    /// <param name="stop">Asked all the time. Whatever runs on this connection fails once it says yes</param>
    public static SqliteConnection Open(string path, SqliteOpenMode mode, int wait = 5, Func<bool>? stop = null)
    {
        var connection = OpenSource(Path.GetFullPath(path), mode, wait);
        if (stop != null) raw.sqlite3_progress_handler(connection.Handle!, 1000, _ => stop() ? 1 : 0, null);
        return connection;
    }

    /// <summary>While this thread opens a connection of our own, which has to see the file as it is.</summary>
    [ThreadStatic] internal static bool IsOurs;

    static SqliteConnection OpenSource(string source, SqliteOpenMode mode, int wait)
    {
        var text = new SqliteConnectionStringBuilder { DataSource = source, Mode = mode, Pooling = false, DefaultTimeout = wait };
        var connection = new SqliteConnection(text.ConnectionString);
        try
        {
            IsOurs = true;
            try { connection.Open(); }
            finally { IsOurs = false; }
            NoFoldingOnClose(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "pragma cell_size_check=on";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    const int NoCheckpointOnClose = 1006;

    /// <summary>
    /// SQLite writes the log into the world when the last connection is closed, even a log that doesn't belong to it. This has to be off before anything
    /// is known about the world.
    /// </summary>
    public static void NoFoldingOnClose(SqliteConnection connection)
    {
        if (raw.sqlite3_db_config(connection.Handle!, NoCheckpointOnClose, 1, out int on) != raw.SQLITE_OK || on != 1)
        {
            throw new IOException("SQLite does not leave the log alone when a world is closed");
        }
    }

    public static bool IsSmall(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select exists(select 1 from sqlite_master where name like 'mf\\_%' escape '\\')";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    /// <summary>If the world file by itself, without the log beside it, is a small world.</summary>
    public static bool IsSmallWithoutLog(string path)
    {
        using var connection = OpenWithoutLog(path);
        return IsSmall(connection);
    }

    /// <summary>For reading a world that nobody uses, without leaving anything beside it.</summary>
    public static SqliteConnection OpenWithoutLog(string path) => OpenSource(WithoutLog(SafeFiles.Real(path)), SqliteOpenMode.ReadOnly, 1);

    /// <summary>If SQLite says that the file itself is broken, or isn't a database.</summary>
    public static bool IsDamage(Exception e) =>
        e is SqliteException { SqliteErrorCode: raw.SQLITE_CORRUPT or raw.SQLITE_NOTADB } or SqliteException { SqliteExtendedErrorCode: raw.SQLITE_IOERR_SHORT_READ };

    public static bool IsUnavailable(Exception e) => IsMissingLibrary(e) || !IsDamage(e) && e is IOException or UnauthorizedAccessException or SqliteException
    {
        SqliteErrorCode: raw.SQLITE_PERM or raw.SQLITE_ABORT or raw.SQLITE_INTERRUPT or raw.SQLITE_PROTOCOL or raw.SQLITE_NOLFS or raw.SQLITE_BUSY or raw.SQLITE_LOCKED or raw.SQLITE_NOMEM or raw.SQLITE_READONLY or raw.SQLITE_IOERR or raw.SQLITE_FULL
            or raw.SQLITE_CANTOPEN or raw.SQLITE_AUTH
    };

    /// <param name="deep">Also unpacks all that is packed. Otherwise only its bytes are compared with their checksums: they were proven when they were packed</param>
    public static Result Check(string path, Func<bool>? stop = null, bool deep = false)
    {
        Result result;
        try
        {
            path = SafeFiles.Real(path);
            // A journal is there if a step was cut off that changed the world file itself. SQLite undoes that step, and has to write for it.
            var mode = Length(path + "-journal") > 0 ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly;
            using (var connection = Open(path, mode, stop: stop))
            {
                result = Check(connection, deep);
                if (result.Verdict == Verdict.Sound) return CheckLog(path, connection);
            }
            if (result.Verdict == Verdict.Unavailable || Length(path + "-wal") == 0) return result;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Failed(e);
        }

        return CheckWithoutLog(path).Verdict == Verdict.Sound ? result with { Verdict = Verdict.BadLog } : result;
    }

    /// <summary>Checks the world file as if there were no log beside it.</summary>
    public static Result CheckWithoutLog(string path)
    {
        try
        {
            using var connection = OpenSource(WithoutLog(SafeFiles.Real(path)), SqliteOpenMode.ReadOnly, 5);
            return Check(connection);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Failed(e);
        }
    }

    /// <summary>For a world file that is sound together with its log, as SQLite reads it.</summary>
    public static Result CheckLog(string path, SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "pragma page_size";
        return WorldLog.HasSavesAfterDamage(path, Convert.ToInt32(command.ExecuteScalar()))
            ? new(Verdict.DamagedLog, ["The log is damaged in the middle, and more was saved after that"])
            : new(Verdict.Sound, []);
    }

    /// <summary>The address of a world file for SQLite, as a file that can't change and so has no log.</summary>
    public static string WithoutLog(string fullPath)
    {
        string path = OperatingSystem.IsWindows() ? fullPath.Replace('\\', '/') : fullPath;
        path = path.Replace("%", "%25").Replace("?", "%3F").Replace("#", "%23");
        return (path.StartsWith('/') ? "file://" : "file:///") + path + "?immutable=1";
    }

    static long Length(string file) => new FileInfo(file) is { Exists: true } info ? info.Length : 0;

    internal static Result Failed(Exception e) => new(IsUnavailable(e) ? Verdict.Unavailable : Verdict.Damaged, [IsMissingLibrary(e) ? e.GetBaseException().Message : e.Message]);

    /// <summary>SQLite and zstd come from the game. Without them, nothing can be said about any world.</summary>
    static bool IsMissingLibrary(Exception e) => e.GetBaseException() is DllNotFoundException or BadImageFormatException;

    public static Result Check(SqliteConnection connection, bool deep = false)
    {
        var problems = new List<string>();
        try
        {
            using var transaction = connection.BeginTransaction(deferred: true);
            if (!IsSmall(connection, transaction)) return new(Verdict.UnknownFormat, ["This is not a world that was made smaller"]);
            using var land = deep ? LandReader.On(connection, transaction) : null;
            return new Reading(connection, transaction, problems, land).All();
        }
        // Rows in a broken page can be of any shape, and each shape is an exception of its own.
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // What SQLite can't read comes after what was found before.
            if (IsUnavailable(e)) return Failed(e);
            problems.Add(e.Message);
            return new(Verdict.Damaged, problems);
        }
    }

    /// <param name="land">For unpacking, if that is wanted</param>
    sealed class Reading(SqliteConnection connection, SqliteTransaction transaction, List<string> problems, LandReader? land)
    {
        long total;

        public Result All()
        {
            long expected = 0, game = 0;
            int states = 0;
            // By itself, because in another format the rest may look different.
            foreach (var state in Rows("select format from mf_state"))
            {
                if (state.GetInt64(0) > WorldLayout.Format) return new(Verdict.UnknownFormat, [$"The world has format {state.GetInt64(0)}, and this version of MikeFix only knows {WorldLayout.Format}. Update MikeFix to open it"]);
                if (state.GetInt64(0) == 1) return new(Verdict.UnknownFormat, ["The world was made smaller by a test version of MikeFix for Vintage Story 1.22. Make it a normal one again there first, with /smallworld disable confirm. If it has been open in 1.23 before, that only works with a copy or backup from before: the game itself changes the list of players as soon as it opens a world"]);
                if (state.GetInt64(0) != WorldLayout.Format) Problem($"mf_state has the format {state.GetInt64(0)}");
            }
            foreach (var state in Rows("select writer is 0, total, game, lock, world from mf_state"))
            {
                if (state.GetInt64(0) != 1) Problem("mf_state is half written");
                expected = state.GetInt64(1);
                game = state.GetInt64(2);
                if (state.GetString(3) != WorldLayout.Lock) Problem("mf_state is not locked");
                AddToTotal(WorldLayout.Sum("mf_state", 1, Blob(state, 4)));
                states++;
            }
            if (states != 1) Problem($"mf_state has {states} rows");
            if (WorldLayout.Unexpected(connection, transaction) is { } difference) return new(Verdict.Damaged, [.. problems, difference]);

            foreach (var row in Rows("pragma integrity_check"))
            {
                // One row can hold many lines, below a heading.
                string text = row.GetString(0);
                if (text == "ok") continue;
                if (text.StartsWith("***", StringComparison.Ordinal) && text.Split('\n', 2) is [_, var rest]) text = rest;
                foreach (var line in text.Split('\n')) Problem(line);
            }
            GameData(game);
            Players();
            Records();
            // With a problem before, the total can't be right either.
            if (problems.Count == 0 && total != expected) Problem("The total is wrong: records are lost or come from different times");
            return new(problems.Count == 0 ? Verdict.Sound : Verdict.Damaged, problems);
        }

        IEnumerable<SqliteDataReader> Rows(string sql)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read()) yield return reader;
        }

        void Problem(string text)
        {
            if (problems.Count < MostProblems) problems.Add(text);
        }

        void AddToTotal(long sum) => total = unchecked(total + sum);

        static byte[]? Blob(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetFieldValue<byte[]>(column);

        void GameData(long sum)
        {
            AddToTotal(sum);
            int rows = 0;
            foreach (var row in Rows("select savegameid, data from gamedata"))
            {
                rows++;
                if (row.GetInt64(0) != 1) Problem($"gamedata {row.GetInt64(0)} is unknown");
                else if (WorldLayout.Sum("gamedata", 1, Blob(row, 1)) != sum) Problem("gamedata is damaged");
            }
            if (rows == 0 && sum != 0) Problem("gamedata is lost");
        }

        void Players()
        {
            var sums = new Dictionary<string, long>();
            foreach (var row in Rows("select playeruid, sum from mf_player not indexed"))
            {
                sums[row.GetString(0)] = row.GetInt64(1);
                AddToTotal(row.GetInt64(1));
            }
            // Not through the index: that one has been compared with the table before.
            foreach (var row in Rows("select playeruid, data from playerdata not indexed"))
            {
                if (row.IsDBNull(0)) { Problem("a player has no name"); continue; }
                string uid = row.GetString(0);
                if (!sums.Remove(uid, out long sum)) Problem($"player {uid} has no checksum");
                else if (WorldLayout.PlayerSum(uid, Blob(row, 1)) != sum) Problem($"player {uid} is damaged");
            }
            foreach (string uid in sums.Keys) Problem($"player {uid} is lost");
            foreach (string table in WorldLayout.Stages)
            {
                foreach (var _ in Rows($"select 1 from {table} limit 1")) Problem($"{table} is not empty");
            }
        }

        void Records()
        {
            // Whatever is left in here at the end is missing.
            var list = new Dictionary<long, byte[]>();
            foreach (var row in Rows("select key, bits, sum from mf_list"))
            {
                long key = row.GetInt64(0), sum = row.GetInt64(2);
                byte[]? bits = Blob(row, 1);
                AddToTotal(sum);
                if (bits?.Length != WorldLayout.ListBytes || !WorldLayout.FitsList(key) || WorldLayout.Sum("mf_list", key, bits) != sum) Problem($"mf_list {key} is damaged");
                if (bits?.Length == WorldLayout.ListBytes && WorldLayout.FitsList(key)) list[key] = bits;
            }
            var fresh = new Dictionary<RecordKind, HashSet<long>>();
            foreach (var kind in Enum.GetValues<RecordKind>())
            {
                string table = WorldLayout.TableOf(kind);
                var found = fresh[kind] = [];
                foreach (var row in Rows($"select position, data, sum from {table}"))
                {
                    long position = row.GetInt64(0), sum = row.GetInt64(2);
                    byte[]? data = Blob(row, 1);
                    AddToTotal(sum);
                    found.Add(position);
                    bool fits = WorldLayout.Fits(kind, position);
                    bool sound = WorldLayout.Sum(table, position, data) == sum && fits;
                    if (!sound) Problem($"{table} {position} is damaged");
                    bool listed = fits && Take(list, kind, position);
                    if (sound && listed != (data != null)) Problem(listed ? $"{table} {position} was deleted, but mf_list has it" : $"{table} {position} is not in mf_list");
                }
            }
            Packed(list, fresh);
            foreach (var (key, bits) in list)
            {
                for (int bit = 0; bit < WorldLayout.ListBytes * 8; bit++)
                {
                    if ((bits[bit >> 3] & 1 << (bit & 7)) == 0) continue;
                    var (kind, position) = WorldLayout.FromList(key, bit);
                    Problem($"{WorldLayout.TableOf(kind)} {position} is lost");
                }
            }
        }

        void Packed(Dictionary<long, byte[]> list, Dictionary<RecordKind, HashSet<long>> fresh)
        {
            var known = new HashSet<long>();
            foreach (var row in Rows($"select id, samples, data, sum from {WorldLayout.Tables}"))
            {
                long number = row.GetInt64(0), sum = row.GetInt64(3);
                AddToTotal(sum);
                using var tables = LandReader.Tables(number, row.GetInt64(1), Blob(row, 2), sum);
                if (tables == null) Problem($"{WorldLayout.Tables} {number} is damaged");
                known.Add(number);
            }
            foreach (var row in Rows($"select position, data, sum from {WorldLayout.Columns}"))
            {
                long column = row.GetInt64(0), sum = row.GetInt64(2);
                byte[]? data = Blob(row, 1);
                AddToTotal(sum);
                int height = 0;
                bool fits = WorldLayout.Fits(RecordKind.MapChunk, column);
                bool readable = false;
                if (data == null || WorldLayout.Sum(WorldLayout.Columns, column, data) != sum || !fits) Problem($"{WorldLayout.Columns} {column} is damaged");
                else
                {
                    try
                    {
                        (_, long tables, height) = ColumnFormat.Look(data);
                        readable = true;
                        if (tables != 0 && !known.Contains(tables)) Problem($"{WorldLayout.Columns} {column} needs the tables {tables}, which are not there");
                        else land?.Unpack(column, data);
                    }
                    catch (PackedDataException e) { Problem($"{WorldLayout.Columns} {column} is damaged: {e.Message}"); }
                    catch (WorldDamagedException e) { Problem(e.Message); }
                }
                if (fits)
                {
                    if (!fresh[RecordKind.MapChunk].Contains(column)) Hold(RecordKind.MapChunk, column, readable);
                    // If it can't be read, one line is enough: what it held isn't lost on top of that.
                    for (int y = 0; y < (readable ? Math.Min(height, WorldLayout.Heights) : WorldLayout.Heights); y++)
                    {
                        long position = WorldLayout.At(column, y);
                        if (!fresh[RecordKind.Chunk].Contains(position)) Hold(RecordKind.Chunk, position, readable);
                    }
                }
                if (height > WorldLayout.Heights) Problem($"{WorldLayout.Columns} {column} is higher than any world");
            }
            foreach (var row in Rows($"select position, data, sum from {WorldLayout.Regions}"))
            {
                long region = row.GetInt64(0), sum = row.GetInt64(2);
                byte[]? data = Blob(row, 1);
                AddToTotal(sum);
                bool fits = WorldLayout.Fits(RecordKind.MapRegion, region);
                bool readable = data != null && WorldLayout.Sum(WorldLayout.Regions, region, data) == sum && fits;
                if (!readable) Problem($"{WorldLayout.Regions} {region} is damaged");
                else if (land != null)
                {
                    try { RegionFormat.Unpack(data); }
                    catch (PackedDataException e) { Problem($"{WorldLayout.Regions} {region} can't be unpacked: {e.Message}"); }
                }
                if (fits && !fresh[RecordKind.MapRegion].Contains(region)) Hold(RecordKind.MapRegion, region, readable);
            }

            void Hold(RecordKind kind, long position, bool expected)
            {
                if (!Take(list, kind, position) && expected) Problem($"{WorldLayout.TableOf(kind)} {position} is not in mf_list");
            }
        }

        static bool Take(Dictionary<long, byte[]> list, RecordKind kind, long position)
        {
            var (key, bit) = WorldLayout.InList(kind, position);
            if (!list.TryGetValue(key, out var bits) || (bits[bit >> 3] & 1 << (bit & 7)) == 0) return false;
            bits[bit >> 3] &= (byte)~(1 << (bit & 7));
            return true;
        }
    }
}
