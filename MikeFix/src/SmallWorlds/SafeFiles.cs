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

    public static void Flush(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Flush(stream);
    }

    static void Flush(FileStream stream)
    {
        stream.Flush(true);
        if (OperatingSystem.IsMacOS()) FlushHandle((int)stream.SafeFileHandle.DangerousGetHandle(), stream.Name);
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

    /// <summary>Gives a flushed file the name of another, in one step: at every moment there is either the old file or the new one.</summary>
    public static void Replace(string from, string to)
    {
        if (OperatingSystem.IsWindows()) ReplaceOnWindows(from, to);
        else File.Move(from, to, true);
        FlushFolderOf(to);
    }

    const int AccessDenied = 5, SharingViolation = 32;

    /// <summary>A virus scanner or a program that syncs files may hold either of them for a moment.</summary>
    static void ReplaceOnWindows(string from, string to)
    {
        var waited = Stopwatch.StartNew();
        while (!MoveFileExW(from, to, ReplaceExisting | WriteThrough))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is not (AccessDenied or SharingViolation) || waited.Elapsed.TotalSeconds > 10)
            {
                throw new IOException($"Could not replace {to} (error {error})", unchecked((int)0x80070000 | error));
            }
            Thread.Sleep(200);
        }
    }

    static void FlushHandle(int handle, string name)
    {
        // On a Mac, fsync leaves the data in the memory of the drive. Some drives in a network only know fsync, though.
        if (OperatingSystem.IsMacOS() && fcntl(handle, FullFlush) != -1) return;
        if (fsync(handle) != 0) throw new IOException($"Could not flush {name} (error {Marshal.GetLastPInvokeError()})");
    }

    const int FullFlush = 51;
    const int ReplaceExisting = 1, WriteThrough = 8;

    [DllImport("libc", SetLastError = true)] static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] static extern int fsync(int handle);
    [DllImport("libc", SetLastError = true)] static extern int fcntl(int handle, int command);
    [DllImport("libc")] static extern int close(int handle);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool MoveFileExW(string from, string to, int flags);
}
