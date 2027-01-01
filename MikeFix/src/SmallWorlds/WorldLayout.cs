using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MikeFix.SmallWorlds;

internal enum RecordKind { Chunk, MapChunk, MapRegion }

/// <summary>
/// The tables of a small world. The names the game knows are locked: without MikeFix, reading them is an error and writing to them names the mod.
/// An empty table instead would make the game create new land over the old.
/// </summary>
internal static class WorldLayout
{
    /// <summary>1 was for Vintage Story 1.22 and only in test versions.</summary>
    public const int Format = 2;
    public const string LockMessage = "This world was made smaller by the mod MikeFix and can only be opened with it. Nothing was changed.";

    /// <summary>The text isn't JSON, so json(lock) is an error whenever someone reads one of the locked views.</summary>
    public const string Lock = "needs MikeFix";

    /// <summary>Bytes in a row of the list.</summary>
    public const int ListBytes = 32 * 32 / 8;

    static readonly string[] operations = ["insert", "update", "delete"];

    public static string TableOf(RecordKind kind) => kind switch
    {
        RecordKind.Chunk => "mf_chunk",
        RecordKind.MapChunk => "mf_mapchunk",
        RecordKind.MapRegion => "mf_mapregion",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Packed columns, by the position of their map chunk; packed map regions; and what was learned to pack them.</summary>
    public const string Columns = "mf_column", Regions = "mf_region", Tables = "mf_tables";

    /// <summary>Tables also have a number that isn't in their content.</summary>
    public static string NameOfTables(long samples) => $"{Tables}/{samples}";

    const long HeightMask = 511L << 54;

    /// <summary>The map chunk below a chunk.</summary>
    public static long ColumnOf(long position) => position & ~HeightMask;
    public static int HeightOf(long position) => (int)(position >> 54);
    public static long At(long column, int height) => column | (long)height << 54;

    /// <summary>Fills an empty database. The text of these statements is part of the format: <see cref="Unexpected"/> compares it.</summary>
    public static void Create(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        void Run(string sql)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        // Strict, because a number would silently lose its last digits otherwise, and a text could take the place of a number.
        Run($"create table mf_state(id integer primary key check(id=1), format integer not null, writer integer not null check(writer in (0,1)), total integer not null, game integer not null, world blob not null check(length(world)=16), lock text not null check(lock='{Lock}')) strict");
        // Copies of a world share this number. The total has a checksum of it from the start.
        byte[] world = RandomNumberGenerator.GetBytes(16);
        Run($"insert into mf_state values(1,{Format},0,{Sum("mf_state", 1, world)},0,x'{Convert.ToHexString(world)}','{Lock}')");
        // Without this row the views would be empty instead of locked.
        Run("create trigger mf_lock_state_delete before delete on mf_state begin select raise(abort,'mf_state always has one row'); end");
        Run("create trigger mf_lock_state_insert before insert on mf_state begin select raise(abort,'mf_state always has one row'); end");
        Run("create table mf_list(key integer primary key, bits blob not null check(length(bits)=128), sum integer not null) strict");
        // Beside the game's own table of players, which has no room for a checksum.
        Run("create table mf_player(playeruid text primary key not null, sum integer not null) strict");
        foreach (var kind in Enum.GetValues<RecordKind>())
        {
            string table = TableOf(kind), locked = table["mf_".Length..];
            Run($"create table {table}(position integer primary key, data blob, sum integer not null) strict");
            // Also in the condition: otherwise count(*) wouldn't look at it.
            Run($"create view {locked} as select json(lock) as position, json(lock) as data from mf_state where json(lock) is not null");
            foreach (var operation in operations)
            {
                Run($"create trigger mf_lock_{locked}_{operation} instead of {operation} on {locked} begin select raise(abort,'{LockMessage}'); end");
            }
        }

        // What is packed never has to note that something was deleted: a fresh record does.
        foreach (var table in new[] { Columns, Regions }) Run($"create table {table}(position integer primary key, data blob not null, sum integer not null) strict");
        Run($"create table {Tables}(id integer primary key check(id>0), samples integer not null, data blob not null, sum integer not null) strict");

        // As the game makes them.
        Run("CREATE TABLE gamedata (savegameid integer PRIMARY KEY, data BLOB)");
        Run("CREATE TABLE playerdata (playeruid TEXT PRIMARY KEY, data BLOB)");
        foreach (var table in new[] { "gamedata", "playerdata" })
        foreach (var operation in operations)
        {
            Run($"create trigger mf_lock_{table}_{operation} before {operation} on {table} when (select writer from mf_state) is not 1 begin select raise(abort,'{LockMessage}'); end");
        }
        // Where the game puts what it unloads until the next save. It empties them while it opens a world, before any mod is loaded, so that has to work. They are always empty
        // here, see Stage. With a trigger for deleting, SQLite looks for rows instead of writing an empty page over an empty page.
        foreach (var table in Stages)
        {
            Run($"CREATE TABLE {table} (position integer PRIMARY KEY, data BLOB)");
            foreach (var operation in operations) Run($"create trigger mf_lock_{table}_{operation} before {operation} on {table} begin select raise(abort,'{LockMessage}'); end");
        }
        transaction.Commit();
    }

    public static readonly string[] Stages = ["stagechunk", "stagemapchunk", "stagemapregion"];

    /// <summary>Far above the heights, so that there is room if the game ever makes worlds higher.</summary>
    public const int Heights = 512;
    const int MapChunkLayer = 0x10000, MapRegionLayer = 0x10001;

    public static bool FitsList(long key) => key >= 0 && key >> 44 is < Heights or MapChunkLayer or MapRegionLayer;

    /// <summary>
    /// If a record with this position can be saved. A position is x (22 bits), dimension (5), z (22), dimension (5) and height (9); map chunks and
    /// regions have no height.
    /// </summary>
    public static bool Fits(RecordKind kind, long position) => position >= 0 && (kind == RecordKind.Chunk || position >> 54 == 0);

    /// <summary>Where the list notes that this record exists: 32 × 32 records of one height share a row.</summary>
    public static (long key, int bit) InList(RecordKind kind, long position)
    {
        long layer = kind switch
        {
            RecordKind.Chunk => position >> 54,
            RecordKind.MapChunk => MapChunkLayer,
            _ => MapRegionLayer
        };
        long key = position >> 5 & 0x3FFFFF | (position >> 32 & 0x3FFFFF) << 22 | layer << 44;
        return (key, (int)(position & 31 | (position >> 27 & 31) << 5));
    }

    /// <summary>The other way round.</summary>
    public static (RecordKind kind, long position) FromList(long key, int bit)
    {
        long layer = key >> 44;
        long position = bit & 31 | (key & 0x3FFFFF) << 5 | (long)(bit >> 5) << 27 | (key >> 22 & 0x3FFFFF) << 32;
        return layer switch
        {
            MapChunkLayer => (RecordKind.MapChunk, position),
            MapRegionLayer => (RecordKind.MapRegion, position),
            _ => (RecordKind.Chunk, position | layer << 54)
        };
    }

    /// <summary>
    /// Belongs to the content and to its place, so a record that ends up elsewhere is noticed as well. Part of the format: never change it.
    /// </summary>
    public static long Sum(string table, long position, byte[]? data)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] name = Encoding.UTF8.GetBytes(table);
        Span<byte> number = stackalloc byte[8];
        // Its length first, so that no name can look like another name and a place.
        BinaryPrimitives.WriteInt32LittleEndian(number, name.Length);
        hash.AppendData(number[..4]);
        hash.AppendData(name);
        BinaryPrimitives.WriteInt64LittleEndian(number, position);
        hash.AppendData(number);
        hash.AppendData([data == null ? (byte)0 : (byte)1]);
        if (data != null) hash.AppendData(data);
        Span<byte> result = stackalloc byte[32];
        hash.GetHashAndReset(result);
        return BinaryPrimitives.ReadInt64BigEndian(result);
    }

    public static long PlayerSum(string uid, byte[]? data) => Sum("playerdata/" + uid, 0, data);

    static readonly Lazy<SortedDictionary<string, string>> expected = new(() =>
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=false");
        connection.Open();
        Create(connection);
        return Schema(connection, null);
    });

    /// <summary>The first table, view, trigger or index that is missing, additional or different, or null.</summary>
    public static string? Unexpected(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var found = Schema(connection, transaction);
        foreach (var (name, sql) in expected.Value)
        {
            if (!found.TryGetValue(name, out var other)) return $"{name} is missing";
            if (other != sql) return $"{name} is different";
        }
        foreach (var name in found.Keys)
        {
            // Statistics, which some database tools leave behind.
            if (name.StartsWith("table sqlite_stat", StringComparison.Ordinal)) continue;
            if (!expected.Value.ContainsKey(name)) return $"{name} is unknown";
        }
        return null;
    }

    static SortedDictionary<string, string> Schema(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var schema = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "select type, name, coalesce(sql,'') from sqlite_master";
        using var reader = command.ExecuteReader();
        while (reader.Read()) schema[$"{reader.GetString(0)} {reader.GetString(1)}"] = reader.GetString(2);
        return schema;
    }
}
