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
    /// <summary>In the names of empty files that only show if two names lead to the same place.</summary>
    public const string Mark = ".same-";

    /// <summary>What a copy is called until it is complete.</summary>
    public const string Unfinished = ".unfinished";

    /// <summary>The file itself, if this is a link to it, also if it is missing. The files that belong to it lie beside the real one.</summary>
    public static string Real(string file)
    {
        string full = Path.GetFullPath(file);
        return new FileInfo(full).LinkTarget != null ? File.ResolveLinkTarget(full, true)?.FullName ?? full : full;
    }

    /// <summary>
    /// SQLite puts the log beside the real file, except on Windows, where it is beside the link. The game opens the world by the link and small worlds by the real file, so
    /// each would miss what the other has in its log.
    /// </summary>
    /// <returns>Null if the world can be used by this name</returns>
    public static string? WhyNotThisLink(string file, bool? windows = null) => (windows ?? OperatingSystem.IsWindows()) && new FileInfo(file).LinkTarget != null
        ? $"{Path.GetFileName(file)} is a link to {Real(file)}, and on Windows small worlds only work without one. A link to the folder instead of the file is fine" : null;

    /// <summary>If both names lead to the same place, also through a linked folder or with other capitals where the system doesn't tell them apart.</summary>
    public static bool IsSame(string one, string other)
    {
        if (string.Equals(one, other, StringComparison.Ordinal)) return true;
        string mark = Mark + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(one + mark, []);
        try { return File.Exists(other + mark); }
        finally { File.Delete(one + mark); }
    }

    /// <summary>For reading, also while the game or this program itself has it open for writing. Windows only allows that if it is asked for.</summary>
    public static FileStream Reading(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    /// <summary>A small text file, also if something else looks into it for a moment.</summary>
    public static string ReadText(string file)
    {
        string text = "";
        Patiently(file, () =>
        {
            using var reader = new StreamReader(Reading(file));
            text = reader.ReadToEnd();
            return true;
        });
        return text;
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
        using var source = Reading(from);
        Copy(source, to);
    }

    public static void Copy(Stream source, string to)
    {
        string unfinished = to + Unfinished;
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
        Replace(unfinished, to);
    }

    /// <summary>Gives a flushed file the name of another, in one step: at every moment there is either the old file or the new one.</summary>
    public static void Replace(string from, string to)
    {
        if (OperatingSystem.IsWindows()) Patiently(to, () => MoveFileExW(from, to, ReplaceExisting | WriteThrough));
        else File.Move(from, to, true);
        FlushFolderOf(to);
    }

    /// <summary>One try, for whoever has to look again before the next. Only for Windows, where a file that is open somewhere can't be replaced.</summary>
    /// <returns>False if something has one of the files open</returns>
    public static bool ReplaceOnce(string from, string to)
    {
        if (MoveFileExW(from, to, ReplaceExisting | WriteThrough)) return true;
        int error = Marshal.GetLastPInvokeError();
        return error is AccessDenied or SharingViolation or LockViolation ? false : throw new IOException($"Could not change {to} (error {error})", unchecked((int)0x80070000 | error));
    }

    /// <summary>Nothing happens if it isn't there.</summary>
    public static void Delete(string file)
    {
        Patiently(file, () =>
        {
            File.Delete(file);
            return true;
        });
    }

    /// <summary>Never over another file.</summary>
    public static void Move(string from, string to)
    {
        Patiently(from, () =>
        {
            File.Move(from, to, false);
            return true;
        });
    }

    /// <summary>For tests, on this thread: a disk that knows no links, as in some USB sticks and networks.</summary>
    [ThreadStatic] internal static bool WithoutLinks;

    /// <summary>For tests, on this thread: what is free on any disk.</summary>
    [ThreadStatic] internal static long? FreeLeft;

    /// <summary>
    /// Gives a file a second name, which takes no room. It stays until the last of its names is deleted. The file isn't opened for it: on Linux and Mac, closing
    /// it again would let go of every lock that this program holds on it.
    /// </summary>
    /// <returns>False if that isn't possible here, whatever the reason. Nothing has changed then</returns>
    public static bool Link(string file, string second)
    {
        if (WithoutLinks || !(OperatingSystem.IsWindows() ? CreateHardLinkW(second, file, 0) : link(file, second) == 0)) return false;
        // Some disks in a network may say yes and make a copy, and later it has to be possible to tell the two apart.
        bool same = false;
        try { same = IsSameFile(file, second); }
        catch (IOException) { }
        if (same) FlushFolderOf(second);
        else Delete(second);
        return same;
    }

    /// <summary>If a file beside this one can have two names.</summary>
    public static bool KnowsLinks(string file)
    {
        string mark = file + Mark + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(mark, []);
            return Link(mark, mark + "-2");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            foreach (var name in new[] { mark + "-2", mark })
            {
                try { Delete(name); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>
    /// If these are two names of one file, and not just the same content. By the number that the disk knows it by, which .NET doesn't tell. The file isn't opened for reading, see <see cref="Link"/>.
    /// </summary>
    /// <exception cref="IOException">If the system doesn't say. That is no answer: what depends on it may delete one of the two</exception>
    public static bool IsSameFile(string one, string other)
    {
        try { return IsSame(NumberOf(one), NumberOf(other)); }
        // An old system. No link is ever made there, because this is asked first.
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Some disks in a network give each file the number 0, or the same one. A file with a second name also says that it has two.</summary>
    internal static bool IsSame((ulong disk, ulong file, uint names)? one, (ulong disk, ulong file, uint names)? other) => one is { file: not 0, names: > 1 } && one == other;

    /// <summary>The disk, the number of the file on it, and how many names it has. Null if there is no file.</summary>
    static (ulong disk, ulong file, uint names)? NumberOf(string file)
    {
        if (!File.Exists(file)) return null;
        int error;
        if (OperatingSystem.IsWindows())
        {
            // No rights asked for, only what is known about the file. That works whoever has it open.
            using var handle = CreateFileW(file, 0, ShareAll, 0, OpenExisting, 0, 0);
            var known = new uint[13];
            if (!handle.IsInvalid && GetFileInformationByHandle(handle, known)) return (known[7], (ulong)known[11] << 32 | known[12], known[10]);
            error = Marshal.GetLastPInvokeError();
            if (error is FileNotFound or PathNotFound) return null;
        }
        else
        {
            var known = new byte[1024];
            bool mac = OperatingSystem.IsMacOS();
            int result = !mac ? statx(CurrentFolder, file, 0, FileNumber, known) : RuntimeInformation.ProcessArchitecture == Architecture.X64 ? stat64(file, known) : stat(file, known);
            if (result == 0 && mac) return (BitConverter.ToUInt32(known, 0), BitConverter.ToUInt64(known, 8), BitConverter.ToUInt16(known, 6));
            // The first field says what the disk has answered.
            if (result == 0) return (BitConverter.ToUInt64(known, 136), (BitConverter.ToUInt32(known, 0) & FileNumber) == FileNumber ? BitConverter.ToUInt64(known, 32) : 0, BitConverter.ToUInt32(known, 16));
            error = Marshal.GetLastPInvokeError();
            if (error == NoSuchFile) return null;
        }
        throw new IOException($"Could not look at {file} (error {error})");
    }

    /// <summary>What is free on the disk of this folder. Null if the system can't say, as for some folders in a network.</summary>
    public static long? FreeSpace(string folder)
    {
        if (FreeLeft != null) return FreeLeft;
        // There, .NET only knows drives with a letter, not a disk that is shown as a folder, and no folders in a network.
        if (OperatingSystem.IsWindows()) return GetDiskFreeSpaceExW(folder, out ulong free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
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
            if (Marshal.GetLastPInvokeError() is var error and not (NotSupported or NotSupportedThere or Invalid or NotForThis)) throw new IOException($"Could not flush {name} (error {error})");
        }
        while (fsync(handle) != 0)
        {
            if (Marshal.GetLastPInvokeError() is var error and not Interrupted) throw new IOException($"Could not flush {name} (error {error})");
        }
    }

    const int FullFlush = 51, NotSupported = 45, NotSupportedThere = 102, Invalid = 22, NotForThis = 25;
    const int ReplaceExisting = 1, WriteThrough = 8;
    const int ShareAll = 7, OpenExisting = 3, FileNotFound = 2, PathNotFound = 3;
    const int CurrentFolder = -100, FileNumber = 0x104, NoSuchFile = 2;

    [DllImport("libc", SetLastError = true)] static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] static extern int fsync(int handle);
    [DllImport("libc", SetLastError = true)] static extern int fcntl(int handle, int command);
    [DllImport("libc")] static extern int close(int handle);
    [DllImport("libc", SetLastError = true)] static extern int link(string file, string second);
    [DllImport("libc", SetLastError = true)] static extern int statx(int folder, string file, int flags, uint wanted, [Out] byte[] known);
    [DllImport("libc", SetLastError = true)] static extern int stat(string file, [Out] byte[] known);
    [DllImport("libc", SetLastError = true, EntryPoint = "stat$INODE64")] static extern int stat64(string file, [Out] byte[] known);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string file, uint rights, int share, nint security, int how, int flags, nint template);
    [DllImport("kernel32", SetLastError = true)] static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, [Out] uint[] known);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool CreateHardLinkW(string second, string file, nint security);
    [DllImport("kernel32", SetLastError = true)] static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle file);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool GetDiskFreeSpaceExW(string folder, out ulong free, out ulong size, out ulong freeForAll);
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool MoveFileExW(string from, string to, int flags);
}
