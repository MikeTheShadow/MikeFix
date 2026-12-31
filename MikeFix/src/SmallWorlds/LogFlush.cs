using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Stands between one connection and the flushing of its log, so that it can be done under a lock.
///
/// Folding flushes the log first, and that can take seconds if the disk is dying. If it fails while a save is half written, the system may forget that half,
/// and tell only the one that flushed. SQLite has no lock against that: folding and saving are allowed at the same time.
///
/// Every open file of SQLite begins with a pointer to a table of functions (sqlite3_io_methods, part of its public interface). The file of this one log gets
/// a copy of that table, in which only the function for flushing is another one. No other connection notices.
/// </summary>
internal sealed class LogFlush : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Sync(nint file, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FileControl(nint database, nint name, int what, nint answer);

    // SQLITE_FCNTL_JOURNAL_POINTER; and SQLITE_IOERR_FSYNC.
    const int LogOfConnection = 28, Failed = 1034;
    // SQLITE_FCNTL_FILE_POINTER
    const int WorldOfConnection = 7;
    // The table: a version number, then xClose, xRead, xWrite, xTruncate, xSync, and so on.
    const int SyncAt = 5, SharedAt = 13;

    static readonly Lazy<FileControl?> control = new(Find);

    readonly nint file, before;
    nint table;
    // The table only holds its address, which doesn't keep it.
    readonly Sync sync;

    LogFlush(nint file, nint before, int length, Func<Func<int>, int> around)
    {
        this.file = file;
        this.before = before;
        var functions = new nint[length];
        Marshal.Copy(before, functions, 0, length);
        var real = Marshal.GetDelegateForFunctionPointer<Sync>(functions[SyncAt]);
        sync = (its, flags) =>
        {
            // Nothing may be thrown through SQLite.
            try { return around(() => real(its, flags)); }
            catch (Exception) { return Failed; }
        };
        functions[SyncAt] = Marshal.GetFunctionPointerForDelegate(sync);
        table = Marshal.AllocHGlobal(length * nint.Size);
        Marshal.Copy(functions, 0, table, length);
        Marshal.WriteIntPtr(file, table);
    }

    /// <param name="connection">Has to have read from the log already, or it isn't open yet</param>
    /// <param name="around">Gets the flushing, and gives back its result. 0 is success</param>
    /// <returns>Null if that isn't possible with this SQLite</returns>
    public static LogFlush? Take(SqliteConnection connection, Func<Func<int>, int> around)
    {
        var (file, table, length) = FileOf(connection, LogOfConnection);
        return length == 0 ? null : new LogFlush(file, table, length, around);
    }

    /// <summary>An open file of SQLite and its functions. The length is 0 if that isn't possible with this SQLite.</summary>
    static (nint file, nint table, int length) FileOf(SqliteConnection connection, int which)
    {
        if (control.Value == null || connection.Handle == null) return default;
        nint answer = Marshal.AllocHGlobal(nint.Size);
        try
        {
            Marshal.WriteIntPtr(answer, 0);
            if (control.Value(connection.Handle.DangerousGetHandle(), 0, which, answer) != 0) return default;
            nint file = Marshal.ReadIntPtr(answer), table = file == 0 ? 0 : Marshal.ReadIntPtr(file);
            if (table == 0) return default;
            int length = Marshal.ReadInt32(table) switch { 1 => 13, 2 => 17, 3 => 19, _ => 0 };
            return length == 0 || Marshal.ReadIntPtr(table, SyncAt * nint.Size) == 0 ? default : (file, table, length);
        }
        finally { Marshal.FreeHGlobal(answer); }
    }

    /// <summary>Flushes the world file. Not by opening it once more: on Linux and macOS, closing any file takes away all locks that this program has on it.</summary>
    /// <returns>Null if that isn't possible with this SQLite</returns>
    public static bool? FlushWorld(SqliteConnection connection)
    {
        var (file, table, length) = FileOf(connection, WorldOfConnection);
        // 3: SQLITE_SYNC_FULL
        return length == 0 ? null : Marshal.GetDelegateForFunctionPointer<Sync>(Marshal.ReadIntPtr(table, SyncAt * nint.Size))(file, 3) == 0;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SharedMemory(nint file, int part, int size, int extend, out nint memory);

    /// <summary>
    /// Makes SQLite forget how much of the log it has folded already. Then everything is read from the log again, and folded again. That number is part of the
    /// documented format of the memory that all connections share (nBackfill, at 96). SQLite itself sets it to 0 when it opens a world after a crash.
    /// No step may be under way, and no folding.
    /// </summary>
    /// <returns>If it was possible</returns>
    public static bool ForgetFolded(SqliteConnection connection)
    {
        const int PartSize = 32768, Version = 3007000, Folded = 96;
        var (file, table, length) = FileOf(connection, WorldOfConnection);
        nint function = length <= SharedAt ? 0 : Marshal.ReadIntPtr(table, SharedAt * nint.Size);
        if (function == 0 || Marshal.GetDelegateForFunctionPointer<SharedMemory>(function)(file, 0, PartSize, 0, out nint memory) != 0 || memory == 0) return false;
        if (Marshal.ReadInt32(memory) != Version) return false;
        Marshal.WriteInt32(memory, Folded, 0);
        Thread.MemoryBarrier();
        return true;
    }

    /// <summary>
    /// From the library that the game's SQLite uses. Another mod may have brought one of its own, which knows nothing of this connection. So it isn't looked for
    /// among all that is loaded, but in the way in which .NET finds it for the assembly that calls it.
    /// </summary>
    internal static nint? Sqlite()
    {
        try
        {
            var caller = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == "SQLitePCLRaw.provider.e_sqlite3");
            return caller != null && NativeLibrary.TryLoad("e_sqlite3", caller, null, out nint library) ? library : null;
        }
        catch (Exception) { return null; }
    }

    static FileControl? Find() =>
        Sqlite() is { } library && NativeLibrary.TryGetExport(library, "sqlite3_file_control", out nint function) ? Marshal.GetDelegateForFunctionPointer<FileControl>(function) : null;

    /// <summary>Before the connection is closed.</summary>
    public void Dispose()
    {
        if (table == 0) return;
        Marshal.WriteIntPtr(file, before);
        Marshal.FreeHGlobal(table);
        table = 0;
        GC.KeepAlive(sync);
    }
}
