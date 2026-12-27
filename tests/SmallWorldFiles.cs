using System;
using System.IO;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;

namespace MikeFix.Tests;

/// <summary>A folder for one test, and access to files past everything the mod checks.</summary>
public sealed class SmallWorldFiles : IDisposable
{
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

    public static object? Run(SqliteConnection connection, string sql, params object?[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < values.Length; i++) command.Parameters.AddWithValue("$" + (i + 1), values[i] ?? DBNull.Value);
        return command.ExecuteScalar();
    }
}
