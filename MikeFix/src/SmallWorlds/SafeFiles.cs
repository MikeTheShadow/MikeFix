using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace MikeFix.SmallWorlds;

/// <summary>
/// File steps that are finished when they return, also if the power goes off right after. A new file is flushed before it gets its name,
/// and the folder is flushed after a name has changed.
/// </summary>
internal static class SafeFiles
{
    /// <summary>What a copy is called until it is complete.</summary>
    public const string Unfinished = ".unfinished";

    /// <summary>The file itself, if this is a link to it. The files that belong to it lie beside the real one.</summary>
    public static string Real(string file)
    {
        string full = Path.GetFullPath(file);
        return File.Exists(full) ? File.ResolveLinkTarget(full, true)?.FullName ?? full : full;
    }

    /// <summary>If both names lead to the same place, also through a linked folder or with other capitals where the system doesn't tell them apart.</summary>
    public static bool IsSame(string one, string other)
    {
        if (string.Equals(one, other, StringComparison.Ordinal)) return true;
        string mark = ".same-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(one + mark, []);
        try { return File.Exists(other + mark); }
        finally { File.Delete(one + mark); }
    }

    public static void Flush(string file)
    {
        Patiently(file, () =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            Flush(stream);
            return true;
        });
    }

    /// <summary>On Windows, a virus scanner or a program that syncs files may hold a new file for a moment.</summary>
    static void Patiently(string file, Func<bool> step)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            int error;
            try
            {
                if (step()) return;
                error = Marshal.GetLastPInvokeError();
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && (e is IOException or UnauthorizedAccessException) && waited.Elapsed.TotalSeconds <= 10)
            {
                error = e.HResult & 0xFFFF;
                if (error is not (AccessDenied or SharingViolation or LockViolation)) throw;
            }
            if (error is not (AccessDenied or SharingViolation or LockViolation) || waited.Elapsed.TotalSeconds > 10)
            {
                throw new IOException($"Could not change {file} (error {error})", unchecked((int)0x80070000 | error));
            }
            Thread.Sleep(200);
        }
    }

    public static void Flush(FileStream stream)
    {
        // Not Flush(true): .NET says nothing if that fails, and the system reports such an error only once.
        stream.Flush();
        if (!OperatingSystem.IsWindows()) FlushHandle((int)stream.SafeFileHandle.DangerousGetHandle(), stream.Name);
        else if (!FlushFileBuffers(stream.SafeFileHandle)) throw new IOException($"Could not flush {stream.Name} (error {Marshal.GetLastPInvokeError()})");
        GC.KeepAlive(stream);
    }

    /// <summary>Makes new, changed and removed names in the folder of this file last. Windows writes those down by itself, in order.</summary>
    public static void FlushFolderOf(string file)
    {
        if (OperatingSystem.IsWindows()) return;
        string folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        int handle = open(folder, 0);
        if (handle < 0) throw new IOException($"Could not open the folder {folder} (error {Marshal.GetLastPInvokeError()})");
        try { FlushHandle(handle, folder); }
        finally { close(handle); }
    }

    /// <summary>A flushed copy, which only gets its name once it is complete.</summary>
    public static void Copy(string from, string to)
    {
        string unfinished = to + Unfinished;
        using (var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            try
            {
                // Not File.Copy: that may share the blocks of both files on the disk, and then one bad spot would hit both.
                using var target = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 0);
                source.CopyTo(target, 1 << 20);
                Flush(target);
            }
            catch
            {
                try { File.Delete(unfinished); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }
        Replace(unfinished, to);
    }

    /// <summary>A second name for the same file, or a copy on a disk that doesn't know that. The other name must be free.</summary>
    public static void LinkOrCopy(string from, string to)
    {
        if (File.Exists(to)) throw new IOException($"{to} exists already");
        if (OperatingSystem.IsWindows() ? CreateHardLinkW(to, from, 0) : link(from, to) == 0) FlushFolderOf(to);
        else Copy(from, to);
    }

    /// <summary>Gives a flushed file the name of another, in one step: at every moment there is either the old file or the new one.</summary>
    public static void Replace(string from, string to)
    {
        if (OperatingSystem.IsWindows()) Patiently(to, () => MoveFileExW(from, to, ReplaceExisting | WriteThrough));
        else File.Move(from, to, true);
        FlushFolderOf(to);
    }

    const int AccessDenied = 5, SharingViolation = 32, LockViolation = 33, Interrupted = 4;

    static void FlushHandle(int handle, string name)
    {
        // On a Mac, fsync leaves the data in the memory of the drive. Some drives in a network only know fsync, though.
        if (OperatingSystem.IsMacOS())
        {
            int full;
            do full = fcntl(handle, FullFlush);
            while (full == -1 && Marshal.GetLastPInvokeError() == Interrupted);
            if (full != -1) return;
            if (Marshal.GetLastPInvokeError() is var error and not (NotSupported or Invalid or NotForThis)) throw new IOException($"Could not flush {name} (error {error})");
        }
        while (fsync(handle) != 0)
        {
            if (Marshal.GetLastPInvokeError() is var error and not Interrupted) throw new IOException($"Could not flush {name} (error {error})");
        }
    }

    const int FullFlush = 51, NotSupported = 45, Invalid = 22, NotForThis = 25;
    const int ReplaceExisting = 1, WriteThrough = 8;

    [DllImport("libc", SetLastError = true)] static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] static extern int fsync(int handle);
    [DllImport("libc", SetLastError = true)] static extern int fcntl(int handle, int command);
    [DllImport("libc", SetLastError = true)] static extern int link(string from, string to);
    [DllImport("libc")] static extern int close(int handle);
    [DllImport("kernel32", SetLastError = true)] static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle file);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateHardLinkW(string to, string from, nint security);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool MoveFileExW(string from, string to, int flags);
}
