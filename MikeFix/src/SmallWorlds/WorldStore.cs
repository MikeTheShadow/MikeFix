using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace MikeFix.SmallWorlds;

internal enum Trouble
{
    None,
    /// <summary>Saves wait in memory, because the file can't be written right now.</summary>
    Waiting,
    /// <summary>They have waited for more than a minute. The server has to stop; saves still wait in their order and are tried until the end.</summary>
    Lasting,
    /// <summary>The disk is full. The server has to stop: there is some room for its last saves, or none.</summary>
    Full,
    /// <summary>Something that was saved before is damaged. New saves still go into the log, but nothing older is changed any more.</summary>
    Damaged,
    /// <summary>Writing itself found damage. Nothing is written any more.</summary>
    Stopped
}

internal sealed class WorldDamagedException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class WorldRefusedException(Result result) : Exception(string.Join("\n", result.Problems.Take(20)))
{
    public Result Result => result;
}

/// <summary>
/// Reads and saves the records of a small world. Every call that saves is one step: after a crash all of it is there or nothing, and everything from the
/// calls before. "Nothing" is only ever answered for what was never saved or was deleted.
/// </summary>
internal sealed class WorldStore : IDisposable
{
    const long LongestWait = 60_000, PauseBetweenTries = 5_000;

    readonly object gate = new();
    readonly SqliteConnection connection;
    readonly Func<long> clock;
    readonly Dictionary<string, SqliteCommand> commands = [];

    /// <summary>All players in the world, so that one who can't be found any more is not taken for a new one.</summary>
    readonly HashSet<string> players = [];

    /// <summary>Calls that aren't in the file yet, oldest first.</summary>
    readonly LinkedList<Call> waiting = [];
    readonly Queue<(Trouble, string)> news = [];
    SqliteTransaction? transaction;
    long waitingSince, lastTry, lastSave, steps;
    Trouble writing, reading, disk;
    bool closed, telling;

    /// <summary>
    /// Called once, when the disk is full. True if there is more room now. From then on nothing is folded, which would need room as well: the log stays
    /// beside the world.
    /// </summary>
    public Func<bool>? MakeRoom;

    /// <summary>Called without any lock, after the state has changed, with the reason.</summary>
    public event Action<Trouble, string>? Changed;

    public string Path { get; }

    readonly IDisposable alone;

    public Trouble State
    {
        get { lock (gate) return Current; }
    }

    Trouble Current => writing == Trouble.Stopped ? writing : reading == Trouble.Damaged ? reading : disk == Trouble.Full ? disk : writing;

    WorldStore(string path, IDisposable alone, SqliteConnection connection, Func<long>? clock)
    {
        Path = path;
        this.alone = alone;
        this.connection = connection;
        this.clock = clock ?? (() => Environment.TickCount64);
        // First of all: the next step already changes the file.
        SetSafe(connection);
        Pragma(connection, "journal_mode", "wal", "wal");
        Number = (byte[])Command("select world from mf_state").ExecuteScalar()!;
        using var names = Command("select playeruid from playerdata where playeruid is not null").ExecuteReader();
        while (names.Read()) players.Add(names.GetString(0));
        // The log has its name now, and nothing is saved before that name is on the disk. SQLite flushes the folder too, but doesn't say if that failed.
        SafeFiles.FlushFolderOf(path);
    }

    /// <summary>A new, empty world. A file that is there already stays as it is.</summary>
    public static WorldStore CreateNew(string path, Func<long>? clock = null)
    {
        path = System.IO.Path.GetFullPath(path);
        foreach (var file in new[] { path, path + "-wal", path + "-journal" })
        {
            // SQLite would apply what is left of another world to the new one.
            if (File.Exists(file)) throw new IOException($"{file} exists already");
        }
        var alone = Exchange.Alone(path);
        SqliteConnection? connection = null;
        try
        {
            connection = WorldCheck.Open(path, SqliteOpenMode.ReadWriteCreate, 1);
            WorldLayout.Create(connection);
            return new WorldStore(path, alone, connection, clock);
        }
        catch
        {
            connection?.Dispose();
            alone.Dispose();
            throw;
        }
    }

    /// <summary>Checks all of the world, and opens it only if it is sound. Until then nothing is written.</summary>
    public static WorldStore Open(string path, Func<long>? clock = null)
    {
        SqliteConnection? connection = null;
        IDisposable? alone = null;
        try
        {
            path = SafeFiles.Real(path);
            alone = Exchange.Alone(path);
            connection = WorldCheck.Open(path, SqliteOpenMode.ReadWrite, 1);
            var result = WorldCheck.Check(connection);
            // Looks at the log separately, too.
            if (result.Verdict is Verdict.Damaged or Verdict.UnknownFormat) result = WorldCheck.Check(path) is { Verdict: not Verdict.Sound } closer ? closer : result;
            else if (result.Verdict == Verdict.Sound) result = WorldCheck.CheckLog(path, connection);
            if (result.Verdict != Verdict.Sound) throw new WorldRefusedException(result);
            // SQLite opens a file that may not be changed without a word, and would only fail at the first save.
            if (raw.sqlite3_db_readonly(connection.Handle!, "main") != 0) throw new UnauthorizedAccessException($"{path} is read-only");
            using (var writing = connection.BeginTransaction(deferred: false)) WorldLog.WriteAgain(path);
            return new WorldStore(path, alone, connection, clock);
        }
        catch (Exception e)
        {
            connection?.Dispose();
            alone?.Dispose();
            if (WorldCheck.IsUnavailable(e)) throw new WorldRefusedException(new(Verdict.Unavailable, [e.Message]));
            throw;
        }
    }

    /// <summary>Lets go of the files without folding the log. What still waits is lost.</summary>
    public void Dispose()
    {
        lock (folding)
        lock (gate)
        {
            closed = true;
            foreach (var command in commands.Values) command.Dispose();
            commands.Clear();
            connection.Dispose();
            alone.Dispose();
        }
    }

    // ---- folding: what is in the log goes into the world file

    /// <summary>From this size on, the log should be folded.</summary>
    public const long FoldAbove = 64L << 20;

    /// <summary>Held while folding, copying and closing: a copy needs the state of its beginning, which folding would take away.</summary>
    readonly object folding = new();

    public long LogSize => new FileInfo(Path + "-wal") is { Exists: true } log ? log.Length : 0;

    /// <summary>How often something was saved since the world was opened.</summary>
    public long Steps { get { lock (gate) return steps; } }

    /// <summary>When something was saved last, on the clock of this store.</summary>
    public long LastSave { get { lock (gate) return lastSave; } }

    /// <summary>The number that all copies of this world share.</summary>
    public byte[] Number { get; }

    /// <summary>Two copies of a world with the same total have the same content.</summary>
    public long Total => Locked(() => Convert.ToInt64(Command("select total from mf_state").ExecuteScalar()));

    /// <summary>Calls that aren't in the file. After closing: that never got into it.</summary>
    public int Unsaved
    {
        get { lock (gate) return waiting.Count; }
    }

    /// <summary>
    /// Folds the log. False if this isn't the moment for it: a copy is being made, someone reads an older state, saves wait, or something is damaged.
    /// The log simply stays then, with everything in it.
    /// </summary>
    public bool Fold()
    {
        if (!Monitor.TryEnter(folding)) return false;
        try
        {
            return FoldAlone();
        }
        finally
        {
            Monitor.Exit(folding);
            Tell();
        }
    }

    bool FoldAlone()
    {
        try
        {
            if (!Locked(() => MayFold)) return false;
            try
            {
                // The long part, on a connection of its own, so that saves go on.
                using var own = WorldCheck.Open(Path, SqliteOpenMode.ReadWrite, 1);
                SetSafe(own);
                if (!FoldBesideSaves(own)) return false;
            }
            catch (Exception e) when (WorldCheck.IsUnavailable(e))
            {
                try { Retry(); }
                catch (WorldDamagedException) { }
                return false;
            }
            return Locked(() => MayFold && Empty());
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (SqliteException e)
        {
            StopWriting(e);
            return false;
        }
    }

    bool MayFold => waiting.Count == 0 && !logUnsure && Current == Trouble.None;

    /// <summary>
    /// The first thing that folding does is to flush the log. If that fails while a save is being written, the system may forget the half that is there, and
    /// flushing it for the save then succeeds nevertheless. Linux tells everybody who has the file open, but not every system does. So no save is written in
    /// that moment. All that was saved before is flushed already, so it is a short one.
    /// </summary>
    bool FoldBesideSaves(SqliteConnection own)
    {
        using var begins = new ManualResetEventSlim();
        Task<bool>? folding = null;
        bool begun = Locked(() =>
        {
            if (!MayFold) return false;
            folding = Task.Factory.StartNew(() =>
            {
                begins.Set();
                try
                {
                    // The rest is done while the game waits, so it has to be short.
                    return Checkpoint(own, "passive", out long left) && left <= MostLeft;
                }
                catch
                {
                    // At once, before anything else: if that moment was longer, a save may be about to end.
                    logUnsure = true;
                    throw;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            begins.Wait();
            Task.WaitAny([folding], FlushMs);
            return true;
        });
        return begun && folding!.GetAwaiter().GetResult();
    }

    const int FlushMs = 50;

    /// <summary>Folding could not flush the log, or not fold it. Until the log was written again, nothing counts as saved.</summary>
    volatile bool logUnsure;

    void WriteLogAgain()
    {
        logUnsure = false;
        try
        {
            using var alone = connection.BeginTransaction(deferred: false);
            WorldLog.WriteAgain(Path);
        }
        catch
        {
            logUnsure = true;
            throw;
        }
    }

    /// <summary>The short rest: what was saved in the meantime.</summary>
    bool Empty()
    {
        try
        {
            return Checkpoint(connection, "truncate", out long left) && left == 0;
        }
        catch (Exception e) when (WorldCheck.IsUnavailable(e))
        {
            return false;
        }
    }

    /// <summary>Pages of the log, 4 KB each.</summary>
    const long MostLeft = 2000;

    /// <param name="left">Pages of the log that aren't in the world file yet</param>
    static bool Checkpoint(SqliteConnection connection, string how, out long left)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"pragma wal_checkpoint({how})";
        using var row = command.ExecuteReader();
        left = long.MaxValue;
        if (!row.Read() || row.GetInt64(0) != 0) return false;
        left = row.GetInt64(1) - row.GetInt64(2);
        return true;
    }

    void StopWriting(Exception e)
    {
        try
        {
            Locked(() =>
            {
                Set(ref writing, Trouble.Stopped, e.Message);
                return true;
            });
        }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// The normal end: everything is saved, and the world is one file. If that isn't possible, everything saved is in the log and stays there.
    /// Later saves throw.
    /// </summary>
    /// <param name="patience">How long to keep trying if the file is in use. 10 seconds if not given</param>
    /// <returns>If the world is one complete file now</returns>
    public bool Close(TimeSpan? patience = null)
    {
        try
        {
            // Before waiting for a copy that is being made: that can take minutes, and the program may be ended meanwhile.
            try { Retry(); }
            catch (Exception e) when (e is WorldDamagedException or ObjectDisposedException) { }
            return CloseAlone(patience ?? TimeSpan.FromSeconds(10));
        }
        finally
        {
            Tell();
        }
    }

    bool CloseAlone(TimeSpan limit)
    {
        lock (folding)
        lock (gate)
        {
            if (closed) return closedWell;
            var time = Stopwatch.StartNew();
            try
            {
                while (true)
                {
                    if (writing != Trouble.Stopped && (logUnsure || waiting.Count > 0)) WriteAll();
                    if (logUnsure || waiting.Count > 0 ? writing == Trouble.Stopped : Current != Trouble.None || Empty()) break;
                    if (time.Elapsed >= limit) break;
                    Thread.Sleep(100);
                }
                if (MayFold && LogSize == 0)
                {
                    using var command = connection.CreateCommand();
                    command.CommandText = "pragma journal_mode=delete";
                    closedWell = command.ExecuteScalar() as string == "delete";
                }
            }
            catch (Exception)
            {
                // What was saved is in the log.
            }
            Dispose();
            try
            {
                SafeFiles.FlushFolderOf(Path);
            }
            catch (IOException) { }
            return closedWell;
        }
    }

    bool closedWell;

    /// <summary>
    /// A complete copy in one file, while the game goes on. It is read back and checked before it takes the place of an older one.
    /// </summary>
    /// <param name="stop">If the copy should be given up. Then it fails, and nothing is left of it</param>
    public void CopyTo(string file, Func<bool>? stop = null)
    {
        try
        {
            CopyAlone(file, stop);
        }
        catch (WorldDamagedException)
        {
            // Is it the world, or only the copy?
            Check(stop);
            throw;
        }
    }

    void CopyAlone(string file, Func<bool>? stop)
    {
        string target = SafeFiles.Real(file);
        foreach (var end in new[] { "-wal", "-shm", "-journal" })
        {
            if (target.EndsWith(end, StringComparison.OrdinalIgnoreCase)) throw new IOException($"A copy can't have a name that ends with {end}: SQLite uses those for the files beside a world");
        }
        if (SafeFiles.IsSame(target, Path)) throw new IOException("A world can't be copied onto itself");
        foreach (var beside in new[] { "-wal", "-journal" })
        {
            // SQLite would apply it to the new copy.
            if (new FileInfo(target + beside) is { Exists: true, Length: > 0 }) throw new IOException($"{target} has a file {beside} beside it, which holds the newest part of that copy. Choose another name");
        }
        lock (folding)
        {
            if (!Locked(() => MayFold)) throw new IOException("The world can't be copied right now: saves are waiting, or it is damaged");
            // When there is trouble, the room it takes may be needed for the last saves.
            CopyChecked(Path, target, () => stop?.Invoke() == true || Current != Trouble.None);
        }
    }

    /// <summary>Copies a world with its log into one file, reads that back, and gives it its name only if it is sound.</summary>
    public static void CopyChecked(string from, string target, Func<bool>? stop = null)
    {
        string unfinished = target + SafeFiles.Unfinished;
        Remove(unfinished);
        try
        {
            using (var own = WorldCheck.Open(from, SqliteOpenMode.ReadOnly, 5, stop))
            using (var copy = own.CreateCommand())
            {
                copy.CommandTimeout = 0;
                copy.CommandText = "vacuum into $1";
                copy.Parameters.AddWithValue("$1", unfinished);
                copy.ExecuteNonQuery();
            }
            // Writing it all to a slow disk can take minutes, and can't be stopped.
            if (stop?.Invoke() == true) throw new IOException("The copy was given up");
            SafeFiles.Flush(unfinished);
            var result = WorldCheck.Check(unfinished, stop);
            if (result.Verdict == Verdict.Unavailable) throw new IOException(result.Problems[0]);
            if (result.Verdict != Verdict.Sound) throw new WorldDamagedException("The copy is not sound: " + string.Join("; ", result.Problems.Take(5)));
            SafeFiles.Replace(unfinished, target);
        }
        catch (Exception e)
        {
            try { Remove(unfinished); }
            catch (Exception other) when (other is IOException or UnauthorizedAccessException) { }
            if (WorldCheck.IsDamage(e)) throw new WorldDamagedException(e.Message, e);
            if (e is SqliteException) throw new IOException(e.Message, e);
            throw;
        }
    }

    /// <summary>Checks the world while it is in use. If something is damaged, nothing is folded from then on.</summary>
    public Result Check(Func<bool>? stop = null)
    {
        try
        {
            lock (folding)
            {
                Locked(() => true);
                Result result;
                // Not the log by itself: it grows while this reads.
                using (var own = WorldCheck.Open(Path, SqliteOpenMode.ReadOnly, stop: stop)) result = WorldCheck.Check(own);
                if (result.Verdict is Verdict.Damaged or Verdict.UnknownFormat) Locked(() =>
                {
                    Set(ref reading, Trouble.Damaged, result.Problems[0]);
                    return true;
                });
                return result;
            }
        }
        catch (Exception e) when (WorldCheck.IsUnavailable(e))
        {
            return new(Verdict.Unavailable, [e.Message]);
        }
        finally
        {
            Tell();
        }
    }

    static void Remove(string unfinished)
    {
        foreach (var file in new[] { unfinished, unfinished + "-journal", unfinished + "-wal", unfinished + "-shm" }) File.Delete(file);
    }

    /// <summary>Every step is on the disk, not only on its way there, when it is finished. And the log is only folded when the store says so.</summary>
    static void SetSafe(SqliteConnection connection)
    {
        Pragma(connection, "synchronous", "full", "2");
        Pragma(connection, "fullfsync", "on", "1");
        Pragma(connection, "checkpoint_fullfsync", "on", "1");
        Pragma(connection, "wal_autocheckpoint", "0", "0");
    }

    static void Pragma(SqliteConnection connection, string name, string value, string expected)
    {
        using (var set = connection.CreateCommand())
        {
            set.CommandText = $"pragma {name}={value}";
            set.ExecuteNonQuery();
        }
        using var get = connection.CreateCommand();
        get.CommandText = $"pragma {name}";
        string? found = get.ExecuteScalar()?.ToString();
        if (found != expected) throw new IOException($"SQLite keeps {name} at {found} instead of {expected}");
    }

    /// <summary>Statements are used again and again. Only one runs at a time, and its reader is closed before the next.</summary>
    SqliteCommand Command(string sql, params object?[] values)
    {
        if (!commands.TryGetValue(sql, out var command))
        {
            command = connection.CreateCommand();
            command.CommandText = sql;
            commands[sql] = command;
        }
        command.Transaction = transaction;
        command.Parameters.Clear();
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
        return command;
    }

    /// <summary>Runs with the lock, and tells about changes of the state afterwards.</summary>
    T Locked<T>(Func<T> work)
    {
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(closed, this);
                return work();
            }
        }
        finally
        {
            // Otherwise whoever holds that lock does it as soon as it is free.
            if (!Monitor.IsEntered(folding)) Tell();
        }
    }

    /// <summary>Only one thread tells at a time, so that the last thing told is how it is.</summary>
    void Tell()
    {
        while (true)
        {
            (Trouble trouble, string why) next;
            lock (gate)
            {
                // Without anybody who listens, it is kept for later.
                if (telling || Changed == null || !news.TryDequeue(out next)) return;
                telling = true;
            }
            try { Changed?.Invoke(next.trouble, next.why); }
            // What was saved is saved, whatever happens to those who listen.
            catch (Exception) { }
            finally
            {
                lock (gate) telling = false;
            }
        }
    }

    void Set(ref Trouble part, Trouble value, string why)
    {
        var before = Current;
        part = value;
        if (Current != before) news.Enqueue((Current, why));
    }

    // ---- reading

    /// <summary>Null only if it was never saved, or deleted.</summary>
    public byte[]? Read(RecordKind kind, long position) => Locked(() =>
    {
        foreach (var call in NewestFirst())
        {
            if (call is Records records && records.Kind == kind && records.Rows.TryGetValue(position, out var data)) return Own(data);
        }
        return Reading(() =>
        {
            string table = WorldLayout.TableOf(kind);
            using (var row = Command($"select data, sum from {table} where position=$1", position).ExecuteReader())
            {
                if (row.Read())
                {
                    var data = Blob(row, 0);
                    if (WorldLayout.Sum(table, position, data) != row.GetInt64(1)) throw new WorldDamagedException($"{table} {position} is damaged");
                    if (data != null) return data;
                }
            }
            return Listed(kind, position) ? throw new WorldDamagedException($"{table} {position} is lost") : null;
        });
    });

    public bool Exists(RecordKind kind, long position) => Locked(() =>
    {
        foreach (var call in NewestFirst())
        {
            if (call is Records records && records.Kind == kind && records.Rows.TryGetValue(position, out var data)) return data != null;
        }
        return Reading(() =>
        {
            string table = WorldLayout.TableOf(kind);
            bool there = Command($"select 1 from {table} where position=$1 and data is not null", position).ExecuteScalar() != null;
            if (!there && Listed(kind, position)) throw new WorldDamagedException($"{table} {position} is lost");
            return there;
        });
    });

    /// <summary>All positions that hold a record.</summary>
    public IReadOnlyCollection<long> Positions(RecordKind kind) => Locked(() =>
    {
        var found = Reading(() =>
        {
            var positions = new HashSet<long>();
            using var row = Command("select key, bits, sum from mf_list").ExecuteReader();
            while (row.Read())
            {
                long key = row.GetInt64(0);
                byte[] bits = CheckedBits(key, Blob(row, 1), row.GetInt64(2));
                for (int bit = 0; bit < WorldLayout.ListBytes * 8; bit++)
                {
                    if ((bits[bit >> 3] & 1 << (bit & 7)) == 0) continue;
                    var (other, position) = WorldLayout.FromList(key, bit);
                    if (other != kind) break;
                    positions.Add(position);
                }
            }
            return positions;
        });
        foreach (var call in waiting)
        {
            if (call is not Records records || records.Kind != kind) continue;
            foreach (var (position, data) in records.Rows)
            {
                if (data != null) found.Add(position);
                else found.Remove(position);
            }
        }
        return found;
    });

    /// <summary>Null only for a player who has never been here, or was deleted.</summary>
    public byte[]? Player(string uid) => uid == null ? throw new ArgumentNullException(nameof(uid)) : Locked(() =>
    {
        foreach (var call in NewestFirst())
        {
            if (call is PlayerCall player && player.Uid == uid) return Own(player.Data);
        }
        return Reading(() =>
        {
            using var row = Command("select playerid, data, (select sum from mf_player m where m.playerid=p.playerid) from playerdata p where playeruid=$1 order by playerid limit 1", uid).ExecuteReader();
            if (!row.Read()) return players.Contains(uid) ? throw new WorldDamagedException($"player {uid} is lost") : null;
            var data = Blob(row, 1);
            if (row.IsDBNull(2) || WorldLayout.PlayerSum(row.GetInt64(0), uid, data) != row.GetInt64(2)) throw new WorldDamagedException($"player {uid} is damaged");
            return data;
        });
    });

    public byte[]? GameData() => Locked(() =>
    {
        foreach (var call in NewestFirst())
        {
            if (call is GameCall game) return Own(game.Data);
        }
        return Reading(() =>
        {
            long sum = Convert.ToInt64(Command("select game from mf_state").ExecuteScalar() ?? throw new WorldDamagedException("mf_state is lost"));
            using var row = Command("select data from gamedata where savegameid=1").ExecuteReader();
            if (!row.Read()) return sum == 0 ? null : throw new WorldDamagedException("gamedata is lost");
            var data = Blob(row, 0);
            return WorldLayout.Sum("gamedata", 1, data) == sum ? data : throw new WorldDamagedException("gamedata is damaged");
        });
    });

    /// <summary>The game may change what it gets, and this is still to be written.</summary>
    static byte[]? Own(byte[]? data) => (byte[]?)data?.Clone();

    IEnumerable<Call> NewestFirst()
    {
        for (var node = waiting.Last; node != null; node = node.Previous) yield return node.Value;
    }

    /// <summary>Any answer but the right one has to be an error, never "nothing".</summary>
    T Reading<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception e) when (!WorldCheck.IsUnavailable(e) && e is not OutOfMemoryException)
        {
            Set(ref reading, Trouble.Damaged, e.Message);
            if (e is WorldDamagedException) throw;
            throw new WorldDamagedException(e.Message, e);
        }
    }

    static byte[]? Blob(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetFieldValue<byte[]>(column);

    bool Listed(RecordKind kind, long position)
    {
        if (!WorldLayout.Fits(kind, position)) return false;
        var (key, bit) = WorldLayout.InList(kind, position);
        return Bits(key) is { } bits && (bits[bit >> 3] & 1 << (bit & 7)) != 0;
    }

    byte[]? Bits(long key) => Bits(key, out _);

    byte[]? Bits(long key, out long sum)
    {
        sum = 0;
        using var row = Command("select bits, sum from mf_list where key=$1", key).ExecuteReader();
        if (!row.Read()) return null;
        sum = row.GetInt64(1);
        return CheckedBits(key, Blob(row, 0), sum);
    }

    static byte[] CheckedBits(long key, byte[]? bits, long sum) =>
        bits?.Length == WorldLayout.ListBytes && WorldLayout.Sum("mf_list", key, bits) == sum ? bits : throw new WorldDamagedException($"mf_list {key} is damaged");

    // ---- saving

    /// <summary>One call of the game that saves. It gets into the file completely or not at all.</summary>
    abstract record Call;

    sealed record Records(RecordKind Kind, Dictionary<long, byte[]?> Rows) : Call;

    sealed record PlayerCall(string Uid, byte[]? Data) : Call;

    sealed record GameCall(byte[] Data) : Call;

    /// <param name="rows">Positions with their new content. Null deletes the record</param>
    public void Save(RecordKind kind, IReadOnlyList<(long position, byte[]? data)> rows)
    {
        var last = new Dictionary<long, byte[]?>(rows.Count);
        foreach (var (position, data) in rows)
        {
            if (!WorldLayout.Fits(kind, position)) throw new ArgumentException($"{WorldLayout.TableOf(kind)} can't hold the position {position}", nameof(rows));
            last[position] = data;
        }
        if (last.Count > 0) Save(new Records(kind, last));
    }

    /// <param name="data">Null deletes the player</param>
    public void SavePlayer(string uid, byte[]? data)
    {
        ArgumentNullException.ThrowIfNull(uid);
        Save(new PlayerCall(uid, data));
    }

    public void SaveGameData(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Save(new GameCall(data));
    }

    /// <summary>Tries again to write what waits.</summary>
    public void Retry() => Locked(() =>
    {
        if ((logUnsure || waiting.Count > 0) && writing != Trouble.Stopped) WriteAll();
        return true;
    });

    void Save(Call call) => Locked(() =>
    {
        lastSave = clock();
        if (writing == Trouble.Stopped) throw new WorldDamagedException("The world is damaged, and nothing is saved any more");
        var node = waiting.AddLast(call);
        // Behind others that wait, not every call tries again: each try can take a second.
        try
        {
            if (waiting.Count == 1 || clock() - lastTry >= PauseBetweenTries) WriteAll();
            if (waiting.Count > 0) node.Value = Copy(call);
        }
        catch
        {
            // The game is told that this one isn't saved.
            if (node.List != null) waiting.Remove(node);
            throw;
        }
        return true;
    });

    /// <summary>What waits needs its own copy: the game may use its arrays for something else.</summary>
    static Call Copy(Call call) => call switch
    {
        Records records => records with { Rows = records.Rows.ToDictionary(row => row.Key, row => Own(row.Value)) },
        PlayerCall player => player with { Data = Own(player.Data) },
        GameCall game => new GameCall((byte[])game.Data.Clone()),
        _ => call
    };

    void WriteAll()
    {
        while (logUnsure || waiting.Count > 0)
        {
            try
            {
                if (logUnsure) WriteLogAgain();
                if (waiting.First is not { } first) break;
                Write(first.Value);
                steps++;
                // While this was written, folding may have failed to flush it.
                if (logUnsure) WriteLogAgain();
                waiting.RemoveFirst();
            }
            catch (Exception e) when (WorldCheck.IsUnavailable(e))
            {
                lastTry = clock();
                if (IsFull(e, () => SafeFiles.FreeSpace(System.IO.Path.GetDirectoryName(Path)!)) && WasFull(e.Message)) continue;
                if (writing == Trouble.None)
                {
                    waitingSince = lastTry;
                    Set(ref writing, Trouble.Waiting, e.Message);
                }
                else if (lastTry - waitingSince > LongestWait) Set(ref writing, Trouble.Lasting, e.Message);
                return;
            }
            catch (Exception e)
            {
                // Not only damage: after any error nobody thought of, the safest is to leave the file as it is.
                Set(ref writing, Trouble.Stopped, e.Message);
                throw e as WorldDamagedException ?? new WorldDamagedException(e.Message, e);
            }
        }
        Set(ref writing, Trouble.None, "Everything is saved again");
    }

    /// <returns>If there is room now, so that trying again makes sense</returns>
    internal bool WasFull(string why)
    {
        if (MakeRoom == null || madeRoom) return false;
        madeRoom = MakeRoom();
        Set(ref disk, Trouble.Full, why);
        return madeRoom;
    }

    bool madeRoom;

    /// <summary>
    /// A limit for one user looks like a write that failed. If it was something else, stopping is right as well. Some disks only notice at flushing that they
    /// are full; but that can also fail for a moment, so then it depends on what is free.
    /// </summary>
    internal static bool IsFull(Exception e, Func<long?> free) => e is SqliteException { SqliteErrorCode: raw.SQLITE_FULL } or SqliteException { SqliteExtendedErrorCode: raw.SQLITE_IOERR_WRITE or raw.SQLITE_IOERR_SHMSIZE }
        || e is SqliteException { SqliteExtendedErrorCode: raw.SQLITE_IOERR_FSYNC or raw.SQLITE_IOERR_DIR_FSYNC } && free() is < 64L << 20;

    void Write(Call call)
    {
        // Takes the right to write at once, so that nothing read below can be out of date.
        using var step = connection.BeginTransaction(deferred: false);
        transaction = step;
        try
        {
            long total = Convert.ToInt64(Command("select total from mf_state").ExecuteScalar() ?? throw new WorldDamagedException("mf_state is lost"));
            switch (call)
            {
                case Records records: Write(records, ref total); break;
                case PlayerCall player: Write(player, ref total); break;
                case GameCall game: Write(game, ref total); break;
            }
            Change("update mf_state set total=$1, writer=0", total);
            step.Commit();
        }
        finally
        {
            transaction = null;
        }
        if (call is PlayerCall { Data: null } gone) players.Remove(gone.Uid);
        else if (call is PlayerCall saved) players.Add(saved.Uid);
    }

    void Change(string sql, params object?[] values)
    {
        int rows = Command(sql, values).ExecuteNonQuery();
        if (rows != 1) throw new WorldDamagedException($"{rows} rows instead of one: {sql}");
    }

    void Write(Records records, ref long total)
    {
        string table = WorldLayout.TableOf(records.Kind);
        var lists = new Dictionary<long, (byte[] bits, long? sum)>();
        foreach (var (position, data) in records.Rows)
        {
            var old = Command($"select sum from {table} where position=$1", position).ExecuteScalar();
            var (key, bit) = WorldLayout.InList(records.Kind, position);
            if (!lists.TryGetValue(key, out var list))
            {
                var bits = Bits(key, out long sum);
                lists[key] = list = bits == null ? (new byte[WorldLayout.ListBytes], null) : (bits, sum);
            }
            if (old == null)
            {
                // A new record in its place would hide what is wrong.
                if ((list.bits[bit >> 3] & 1 << (bit & 7)) != 0) throw new WorldDamagedException($"{table} {position} is lost");
                // Deleting what isn't there leaves no trace.
                if (data == null) continue;
            }
            else if (old is not long) throw new WorldDamagedException($"{table} {position} has no checksum");

            long own = WorldLayout.Sum(table, position, data);
            Change($"insert or replace into {table}(position, data, sum) values($1,$2,$3)", position, data, own);
            total = unchecked(total + own - (old is long before ? before : 0));
            if (data != null) list.bits[bit >> 3] |= (byte)(1 << (bit & 7));
            else list.bits[bit >> 3] &= (byte)~(1 << (bit & 7));
        }
        foreach (var (key, (bits, old)) in lists)
        {
            long sum = WorldLayout.Sum("mf_list", key, bits);
            if (sum == old || old == null && !bits.AsSpan().ContainsAnyExcept((byte)0)) continue;
            Change("insert or replace into mf_list(key, bits, sum) values($1,$2,$3)", key, bits, sum);
            total = unchecked(total + sum - (old ?? 0));
        }
    }

    void Write(PlayerCall player, ref long total)
    {
        Change("update mf_state set writer=1");
        var rows = new List<(long number, long sum)>();
        using (var row = Command("select playerid, (select sum from mf_player m where m.playerid=p.playerid), data from playerdata p where playeruid=$1", player.Uid).ExecuteReader())
        {
            while (row.Read())
            {
                if (row.IsDBNull(1)) throw new WorldDamagedException($"player {player.Uid} has no checksum");
                // If the index is broken, this is the row of someone else.
                if (WorldLayout.PlayerSum(row.GetInt64(0), player.Uid, Blob(row, 2)) != row.GetInt64(1)) throw new WorldDamagedException($"player {player.Uid} is damaged");
                rows.Add((row.GetInt64(0), row.GetInt64(1)));
            }
        }
        if (rows.Count == 0)
        {
            // Also if the step was in the file already, although its end had failed.
            if (player.Data == null) return;
            // Another number for someone who is here already would hide what is wrong.
            if (players.Contains(player.Uid)) throw new WorldDamagedException($"player {player.Uid} is lost");
            Change("insert into playerdata(playeruid, data) values($1,$2)", player.Uid, player.Data);
            long number = Convert.ToInt64(Command("select last_insert_rowid()").ExecuteScalar());
            long sum = WorldLayout.PlayerSum(number, player.Uid, player.Data);
            Change("insert into mf_player(playerid, sum) values($1,$2)", number, sum);
            total = unchecked(total + sum);
            return;
        }
        foreach (var (number, old) in rows)
        {
            total = unchecked(total - old);
            if (player.Data == null)
            {
                Change("delete from playerdata where playerid=$1", number);
                Change("delete from mf_player where playerid=$1", number);
                continue;
            }
            long sum = WorldLayout.PlayerSum(number, player.Uid, player.Data);
            Change("update playerdata set data=$2 where playerid=$1", number, player.Data);
            Change("update mf_player set sum=$2 where playerid=$1", number, sum);
            total = unchecked(total + sum);
        }
    }

    void Write(GameCall game, ref long total)
    {
        long old = Convert.ToInt64(Command("select game from mf_state").ExecuteScalar());
        long sum = WorldLayout.Sum("gamedata", 1, game.Data);
        Change("update mf_state set writer=1, game=$1", sum);
        Change("insert or replace into gamedata(savegameid, data) values(1,$1)", game.Data);
        total = unchecked(total + sum - old);
    }
}
