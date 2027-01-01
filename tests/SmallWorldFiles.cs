using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;

namespace MikeFix.Tests;

/// <summary>A folder for one test, and access to files past everything the mod checks.</summary>
public sealed class SmallWorldFiles : IDisposable
{
    /// <summary>Also while something else has it open, which Windows only allows if both say so.</summary>
    public static byte[] Read(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var all = new byte[stream.Length];
        stream.ReadExactly(all);
        return all;
    }

    public readonly string Folder = Directory.CreateTempSubdirectory("mikefix-world").FullName;
    public void Dispose() => Directory.Delete(Folder, true);
    public string At(string name) => Path.Combine(Folder, name);

    public static byte[] Bytes(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>A connection with the settings the game uses.</summary>
    public static SqliteConnection Connect(string file)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
        return connection;
    }

    /// <summary>Flips one bit.</summary>
    public static void Flip(string file, long at, int bit = 4)
    {
        using var stream = File.Open(file, FileMode.Open);
        stream.Position = at;
        int value = stream.ReadByte();
        stream.Position = at;
        stream.WriteByte((byte)(value ^ bit));
    }

    public static object? Run(SqliteConnection connection, string sql, params object?[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
        return command.ExecuteScalar();
    }

    /// <summary>
    /// A small world written without the class that saves in the game, so that both have to agree on the format: chunks at 20 columns with two heights,
    /// their map chunks, 3 regions, 3 players, game data.
    /// </summary>
    public string Make(string name)
    {
        using (var world = Connect(At(name)))
        {
            Run(world, "pragma journal_mode=wal");
            Fill(world);
        }
        // Once, somebody found an empty world here, and nobody could tell why.
        using (var again = Connect(At(name)))
        {
            if (Run(again, "select count(*) from sqlite_master where name='mf_state'") is not 1L)
                throw new InvalidOperationException($"{name} is empty right after it was made: " + string.Join(", ", Directory.GetFiles(Folder).Select(file => $"{Path.GetFileName(file)} {new FileInfo(file).Length}")));
        }
        return At(name);
    }

    public static long Chunk(int column, int y) => column * 7L | (long)column << 27 | (long)y << 54;

    public static void Fill(SqliteConnection world)
    {
        WorldLayout.Create(world);
        Run(world, "begin");
        Run(world, "update mf_state set writer=1");
        for (int i = 0; i < 20; i++)
        {
            Put(world, RecordKind.Chunk, Chunk(i, 0), Bytes(i, 3000 + i));
            Put(world, RecordKind.Chunk, Chunk(i, 511), Bytes(100 + i, 900));
            Put(world, RecordKind.MapChunk, Chunk(i, 0), Bytes(200 + i, 500));
        }
        for (int i = 0; i < 3; i++) Put(world, RecordKind.MapRegion, i, Bytes(300 + i, 6000));
        for (int i = 1; i <= 3; i++)
        {
            Run(world, "insert into playerdata values($1,$2)", "player" + i, Bytes(400 + i, 700));
            Add(world, "mf_player(playeruid,sum)", WorldLayout.PlayerSum("player" + i, Bytes(400 + i, 700)), "player" + i);
        }
        long game = WorldLayout.Sum("gamedata", 1, Bytes(500, 2000));
        Run(world, "insert into gamedata values(1,$1)", Bytes(500, 2000));
        Run(world, "update mf_state set writer=0, game=$1", game);
        AddToTotal(world, game);
        Run(world, "commit");
    }

    /// <summary>The index the game finds players through leads nowhere for player2, as after a page that never reached the disk.</summary>
    public static void BreakIndexOfPlayers(string world)
    {
        const string index = "sqlite_autoindex_playerdata_1";
        object rules, root;
        using (var connection = Connect(world))
        {
            rules = Run(connection, "select sql from sqlite_master where name='playerdata'")!;
            root = Run(connection, "select rootpage from sqlite_master where name=$1", index)!;
            Run(connection, "pragma writable_schema=on");
            Run(connection, "update sqlite_master set sql='CREATE TABLE playerdata (playeruid TEXT, data BLOB)' where name='playerdata'");
            Run(connection, "delete from sqlite_master where name=$1", index);
        }
        using (var connection = Connect(world))
        {
            Run(connection, "begin; update mf_state set writer=1; update playerdata set rowid=50 where playeruid='player2'; update mf_state set writer=0; commit");
            Run(connection, "pragma writable_schema=on");
            Run(connection, "update sqlite_master set sql=$1 where name='playerdata'", rules);
            Run(connection, "insert into sqlite_master(type, name, tbl_name, rootpage, sql) values('index', $1, 'playerdata', $2, null)", index, root);
        }
    }

    /// <summary>Writes past the rules of a table, as a broken disk can.</summary>
    public static void WriteImpossible(string world, string table, string sql)
    {
        string rules;
        using (var connection = Connect(world))
        {
            rules = (string)Run(connection, "select sql from sqlite_master where name=$1", table)!;
            Run(connection, "pragma writable_schema=on");
            Run(connection, "update sqlite_master set sql=replace(replace(sql, ' not null', ''), ' strict', '') where name=$1", table);
        }
        using (var connection = Connect(world))
        {
            Run(connection, "pragma ignore_check_constraints=on");
            Run(connection, sql);
            Run(connection, "pragma writable_schema=on");
            Run(connection, "update sqlite_master set sql=$2 where name=$1", table, rules);
        }
    }

    static void Put(SqliteConnection world, RecordKind kind, long position, byte[] data)
    {
        string table = WorldLayout.TableOf(kind);
        Run(world, $"insert into {table} values($1,$2,$3)", position, data, WorldLayout.Sum(table, position, data));
        AddToTotal(world, WorldLayout.Sum(table, position, data));
        var (key, bit) = WorldLayout.InList(kind, position);
        var bits = (byte[]?)Run(world, "select bits from mf_list where key=$1", key);
        if (bits != null) AddToTotal(world, unchecked(-WorldLayout.Sum("mf_list", key, bits)));
        bits ??= new byte[128];
        bits[bit >> 3] |= (byte)(1 << (bit & 7));
        Run(world, "delete from mf_list where key=$1", key);
        Run(world, "insert into mf_list values($1,$2,$3)", key, bits, WorldLayout.Sum("mf_list", key, bits));
        AddToTotal(world, WorldLayout.Sum("mf_list", key, bits));
    }

    static void Add(SqliteConnection world, string table, long sum, object id)
    {
        Run(world, $"insert into {table} values($1,$2)", id, sum);
        AddToTotal(world, sum);
    }

    public static void AddToTotal(SqliteConnection world, long sum)
    {
        long total = (long)Run(world, "select total from mf_state")!;
        Run(world, "update mf_state set total=$1", unchecked(total + sum));
    }
}
