using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace MikeFix.Tests;

/// <summary>
/// Whoever closes a connection of ours has to close its commands first. SQLite keeps the files of a world open until the last statement is gone, and .NET only finds those that nobody
/// has closed if no garbage collection comes at the wrong moment. Then the world was "in use" now and then, or a file changed after somebody had let go of it. With this, every
/// test that leaves one open fails, whatever the garbage collector does.
/// </summary>
static class OpenStatements
{
    const int NoCheckpointOnClose = 1006;

#pragma warning disable CA2255 // Has to be there before the first test
    [ModuleInitializer]
#pragma warning restore CA2255
    public static void Watch() => new Harmony("tests.openstatements").Patch(AccessTools.Method(typeof(SqliteConnection), nameof(SqliteConnection.Close)), prefix: new(typeof(OpenStatements), nameof(Closing)));

    /// <summary>The first statement that is still there on a connection, or null.</summary>
    public static string? On(SqliteConnection connection) => connection.Handle is { } handle && Next(handle.DangerousGetHandle(), 0) is var one && one != 0 ? Marshal.PtrToStringUTF8(Text(one)) : null;

    static void Closing(SqliteConnection __instance)
    {
        // The connections of the game are its own business. Only ours leave the log alone.
        if (__instance.Handle is not { } handle || raw.sqlite3_db_config(handle, NoCheckpointOnClose, -1, out int ours) != raw.SQLITE_OK || ours == 0) return;
        if (On(__instance) is { } sql) throw new InvalidOperationException($"This connection is closed, but nobody has closed: {sql}");
    }

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_next_stmt")] static extern nint Next(nint connection, nint statement);
    [DllImport("e_sqlite3", EntryPoint = "sqlite3_sql")] static extern nint Text(nint statement);
}
