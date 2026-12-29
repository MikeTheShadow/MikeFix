using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Reads the land of a small world: fresh records first, then what is packed. "Nothing" is only ever answered for what the list doesn't have.
/// Changes nothing. Only for one thread at a time.
/// </summary>
/// <param name="command">Gives a statement with its values, ready to run</param>
/// <param name="own">The statements that belong to the reader and are closed with it. Null if somebody else closes them</param>
internal sealed class LandReader(Func<string, object?[], SqliteCommand> command, Dictionary<string, SqliteCommand>? own = null) : IDisposable
{
    /// <summary>The game asks for a column chunk by chunk, and for some columns at once.</summary>
    const int MostKept = 8;

    /// <summary>Gives what was unpacked already from exactly these bytes, or null.</summary>
    public Func<long, byte[], (byte[] mapChunk, byte[][] chunks)?>? Ahead;

    /// <summary>Called when cached tables and unpackers are thrown away and rebuilt.</summary>
    public Action? OnTablesReset;

    readonly LinkedList<(long column, byte[] mapChunk, byte[][] chunks)> kept = [];
    readonly Dictionary<long, ColumnTables> tables = [];
    ColumnFormat format = new();

    public void Dispose()
    {
        // The connection doesn't always know them all: it only finds what the garbage collector hasn't looked at yet. SQLite would keep the world open until later.
        if (own != null)
        {
            foreach (var one in own.Values) one.Dispose();
            own.Clear();
        }
        format.Dispose();
        foreach (var one in tables.Values) one.Dispose();
        tables.Clear();
        kept.Clear();
    }

    SqliteCommand Command(string sql, params object?[] values) => command(sql, values);

    public static byte[]? Blob(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetFieldValue<byte[]>(column);

    // ---- records of the game

    /// <summary>What belongs to the caller: nothing in here refers to it any more.</summary>
    /// <exception cref="WorldDamagedException">If it isn't there, but should be, or isn't what was saved</exception>
    public byte[]? Read(RecordKind kind, long position)
    {
        if (!WorldLayout.Fits(kind, position)) return null;
        var (found, data, _) = Fresh(kind, position);
        if (data != null) return data;
        bool listed = Listed(kind, position);
        // A fresh record without content hides what is packed.
        data = found ? null : FromPacked(kind, position);
        if (data != null == listed) return data;
        throw new WorldDamagedException($"{WorldLayout.TableOf(kind)} {position} {(listed ? "is lost" : "is not in mf_list")}");
    }

    /// <summary>A map chunk, or only what isn't a map in it if it is packed. Nothing for saving.</summary>
    /// <exception cref="WorldDamagedException">If it isn't there, but should be, or isn't what was saved</exception>
    public byte[]? Outline(long column)
    {
        if (!WorldLayout.Fits(RecordKind.MapChunk, column)) return null;
        var (found, data, _) = Fresh(RecordKind.MapChunk, column);
        if (data != null) return data;
        bool listed = Listed(RecordKind.MapChunk, column);
        if (!found && listed && Packed(WorldLayout.Columns, column, out _) is { } packed) data = Opened(column, packed, tables => format.Outline(packed, tables));
        if (data != null == listed) return data;
        throw new WorldDamagedException($"{WorldLayout.TableOf(RecordKind.MapChunk)} {column} {(listed ? "is lost" : "is not in mf_list")}");
    }

    public bool Exists(RecordKind kind, long position)
    {
        if (!WorldLayout.Fits(kind, position)) return false;
        var there = Command($"select data is not null from {WorldLayout.TableOf(kind)} where position=$1", position).ExecuteScalar();
        if (there is 1L) return true;
        if (!Listed(kind, position)) return false;
        if (there == null && Command($"select 1 from {TableOfPacked(kind)} where position=$1", WorldLayout.ColumnOf(position)).ExecuteScalar() != null) return true;
        throw new WorldDamagedException($"{WorldLayout.TableOf(kind)} {position} is lost");
    }

    /// <summary>All positions that hold a record.</summary>
    public HashSet<long> Positions(RecordKind kind)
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
    }

    /// <summary>So that chunks of the same column come one after the other. In the order of their numbers, each column would be unpacked again for each of its heights.</summary>
    public static IEnumerable<long> ColumnByColumn(IEnumerable<long> positions) => positions.OrderBy(WorldLayout.ColumnOf).ThenBy(position => position);

    /// <summary>A record as the game wrote it. Without content, it was deleted.</summary>
    public (bool found, byte[]? data, long sum) Fresh(RecordKind kind, long position)
    {
        string table = WorldLayout.TableOf(kind);
        using var row = Command($"select data, sum from {table} where position=$1", position).ExecuteReader();
        if (!row.Read()) return (false, null, 0);
        var data = Blob(row, 0);
        long sum = row.GetInt64(1);
        return WorldLayout.Sum(table, position, data) == sum ? (true, data, sum) : throw new WorldDamagedException($"{table} {position} is damaged");
    }

    // ---- the list

    public bool Listed(RecordKind kind, long position)
    {
        if (!WorldLayout.Fits(kind, position)) return false;
        var (key, bit) = WorldLayout.InList(kind, position);
        return Bits(key, out _) is { } bits && (bits[bit >> 3] & 1 << (bit & 7)) != 0;
    }

    public byte[]? Bits(long key, out long sum)
    {
        sum = 0;
        using var row = Command("select bits, sum from mf_list where key=$1", key).ExecuteReader();
        if (!row.Read()) return null;
        sum = row.GetInt64(1);
        return CheckedBits(key, Blob(row, 0), sum);
    }

    static byte[] CheckedBits(long key, byte[]? bits, long sum) =>
        bits?.Length == WorldLayout.ListBytes && WorldLayout.Sum("mf_list", key, bits) == sum ? bits : throw new WorldDamagedException($"mf_list {key} is damaged");

    // ---- what is packed

    static string TableOfPacked(RecordKind kind) => kind == RecordKind.MapRegion ? WorldLayout.Regions : WorldLayout.Columns;

    /// <summary>The bytes of a packed column or region, as they were proven. Null if there is none.</summary>
    public byte[]? Packed(string table, long position, out long sum)
    {
        sum = 0;
        using var row = Command($"select data, sum from {table} where position=$1", position).ExecuteReader();
        if (!row.Read()) return null;
        var data = Blob(row, 0);
        sum = row.GetInt64(1);
        return data != null && WorldLayout.Sum(table, position, data) == sum ? data : throw new WorldDamagedException($"{table} {position} is damaged");
    }

    byte[]? FromPacked(RecordKind kind, long position)
    {
        if (kind == RecordKind.MapRegion) return Region(position);
        if (Column(WorldLayout.ColumnOf(position)) is not { } land) return null;
        int height = WorldLayout.HeightOf(position);
        return (byte[]?)(kind == RecordKind.MapChunk ? land.mapChunk : height < land.chunks.Length ? land.chunks[height] : null)?.Clone();
    }

    byte[]? Region(long position)
    {
        if (Packed(WorldLayout.Regions, position, out _) is not { } packed) return null;
        try { return RegionFormat.Unpack(packed); }
        catch (PackedDataException e) { throw new WorldDamagedException($"{WorldLayout.Regions} {position} can't be unpacked: {e.Message}", e); }
    }

    /// <summary>Null if this column isn't packed. Not to be changed: it is kept for the next question.</summary>
    public (byte[] mapChunk, byte[][] chunks)? Column(long column)
    {
        for (var node = kept.First; node != null; node = node.Next)
        {
            if (node.Value.column != column) continue;
            kept.Remove(node);
            kept.AddFirst(node);
            return (node.Value.mapChunk, node.Value.chunks);
        }
        if (Packed(WorldLayout.Columns, column, out _) is not { } packed) return null;
        var (mapChunk, chunks) = Ahead?.Invoke(column, packed) ?? Unpack(column, packed);
        kept.AddFirst((column, mapChunk, chunks));
        if (kept.Count > MostKept) kept.RemoveLast();
        return (mapChunk, chunks);
    }

    /// <summary>After this column has changed.</summary>
    public void Forget(long column)
    {
        for (var node = kept.First; node != null; node = node.Next)
        {
            if (node.Value.column != column) continue;
            kept.Remove(node);
            return;
        }
    }

    public (byte[] mapChunk, byte[][] chunks) Unpack(long column, byte[] packed) => Opened(column, packed, tables => format.Unpack(packed, tables));

    T Opened<T>(long column, byte[] packed, Func<ColumnTables?, T> open)
    {
        for (bool again = false; ; again = true)
        {
            try
            {
                var (_, number, _) = ColumnFormat.Look(packed);
                return open(number == 0 ? null : TablesOf(number));
            }
            catch (PackedDataException e)
            {
                if (again) throw new WorldDamagedException($"{WorldLayout.Columns} {column} can't be unpacked: {e.Message}", e);
                // The bytes are the ones that were proven. So before the world is called damaged, everything that was kept in memory is made anew.
                OnTablesReset?.Invoke();
                format.Dispose();
                format = new();
                foreach (var one in tables.Values) one.Dispose();
                tables.Clear();
            }
        }
    }

    public ColumnTables TablesOf(long number)
    {
        if (!tables.TryGetValue(number, out var found)) tables[number] = found = LoadTables(number, out _) ?? throw new WorldDamagedException($"{WorldLayout.Tables} {number} is lost");
        return found;
    }

    /// <summary>From the file, for the caller alone.</summary>
    /// <param name="samples">From how many columns they were learned</param>
    public ColumnTables? LoadTables(long number, out long samples)
    {
        samples = 0;
        byte[]? data;
        long sum;
        using (var row = Command($"select samples, data, sum from {WorldLayout.Tables} where id=$1", number).ExecuteReader())
        {
            if (!row.Read()) return null;
            samples = row.GetInt64(0);
            data = Blob(row, 1);
            sum = row.GetInt64(2);
        }
        return Tables(number, samples, data, sum) ?? throw new WorldDamagedException($"{WorldLayout.Tables} {number} is damaged");
    }

    /// <summary>Null if they are damaged.</summary>
    public static ColumnTables? Tables(long number, long samples, byte[]? data, long sum)
    {
        if (data == null || WorldLayout.Sum(WorldLayout.NameOfTables(samples), number, data) != sum) return null;
        try { return ColumnTables.Load(number, data); }
        catch (PackedDataException) { return null; }
    }

    /// <summary>The newest ones, or 0.</summary>
    public long NewestTables() => Convert.ToInt64(Command($"select coalesce(max(id), 0) from {WorldLayout.Tables}").ExecuteScalar());

    /// <summary>For a connection that only reads. Has to be closed before the connection.</summary>
    public static LandReader On(SqliteConnection connection, SqliteTransaction transaction)
    {
        var commands = new Dictionary<string, SqliteCommand>();
        return new((sql, values) =>
        {
            if (!commands.TryGetValue(sql, out var command))
            {
                commands[sql] = command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
            }
            command.Parameters.Clear();
            for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
            return command;
        }, commands);
    }
}
