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
    public const int Format = 1;
    public const string LockMessage = "This world was made smaller by the mod MikeFix and can only be opened with it. Nothing was changed.";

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

        Run("create table mf_state(id integer primary key check(id=1), format integer not null, readable_from integer not null, writer integer not null, total integer not null, game integer not null, lock text not null)");
        // The text isn't JSON, so json(lock) is an error whenever someone reads one of the views below.
        Run($"insert into mf_state values(1,{Format},{Format},0,0,0,'needs MikeFix')");
        Run("create table mf_list(key integer primary key, bits blob not null, sum integer not null)");
        // Beside the game's own table of players, which has no room for a checksum.
        Run("create table mf_player(playerid integer primary key, sum integer not null)");
        foreach (var kind in Enum.GetValues<RecordKind>())
        {
            string table = TableOf(kind), locked = table["mf_".Length..];
            Run($"create table {table}(position integer primary key, data blob, sum integer not null)");
            // Also in the condition: otherwise count(*) wouldn't look at it.
            Run($"create view {locked} as select json(lock) as position, json(lock) as data from mf_state where json(lock) is not null");
            foreach (var operation in operations)
            {
                Run($"create trigger mf_lock_{locked}_{operation} instead of {operation} on {locked} begin select raise(abort,'{LockMessage}'); end");
            }
        }

        // As the game makes them.
        Run("CREATE TABLE gamedata (savegameid integer PRIMARY KEY, data BLOB)");
        Run("CREATE TABLE playerdata (playerid integer PRIMARY KEY AUTOINCREMENT, playeruid TEXT, data BLOB)");
        Run("CREATE INDEX index_playeruid on playerdata(playeruid)");
        foreach (var table in new[] { "gamedata", "playerdata" })
        foreach (var operation in operations)
        {
            Run($"create trigger mf_lock_{table}_{operation} before {operation} on {table} when (select writer from mf_state)=0 begin select raise(abort,'{LockMessage}'); end");
        }
        transaction.Commit();
    }

    const int MapChunkLayer = 512, MapRegionLayer = 513;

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
        hash.AppendData(Encoding.UTF8.GetBytes(table));
        Span<byte> place = stackalloc byte[10];
        place[0] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(place[1..], position);
        place[9] = data == null ? (byte)0 : (byte)1;
        hash.AppendData(place);
        if (data != null) hash.AppendData(data);
        Span<byte> result = stackalloc byte[32];
        hash.GetHashAndReset(result);
        return BinaryPrimitives.ReadInt64BigEndian(result);
    }

    public static long PlayerSum(long number, string? uid, byte[]? data) => Sum(uid == null ? "playerdata" : "playerdata/" + uid, number, data);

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
