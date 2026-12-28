using System;
using System.IO;
using System.Threading.Tasks;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

public sealed class SmallWorldFileStepTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("mikefix-steps").FullName;
    public void Dispose() => Directory.Delete(folder, true);
    string At(string name) => Path.Combine(folder, name);

    static byte[] Bytes(int seed, int length)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [Fact]
    public void A_copy_has_the_same_bytes_and_leaves_nothing_unfinished()
    {
        var bytes = Bytes(1, 3_000_001);
        File.WriteAllBytes(At("from"), bytes);
        SafeFiles.Copy(At("from"), At("to"));
        Assert.Equal(bytes, SmallWorldFiles.Read(At("to")));
        Assert.Equal(bytes, SmallWorldFiles.Read(At("from")));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void A_copy_that_fails_leaves_the_old_file_alone()
    {
        File.WriteAllText(At("to"), "old");
        Assert.Throws<FileNotFoundException>(() => SafeFiles.Copy(At("missing"), At("to")));
        Assert.Equal("old", File.ReadAllText(At("to")));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public void Replacing_takes_the_new_file_and_removes_its_old_name()
    {
        File.WriteAllText(At("old"), "old");
        File.WriteAllText(At("new"), "new");
        SafeFiles.Replace(At("new"), At("old"));
        Assert.Equal("new", File.ReadAllText(At("old")));
        Assert.False(File.Exists(At("new")));
    }

    [Fact]
    public void A_name_without_a_folder_works() => SafeFiles.FlushFolderOf("mikefix-no-such-file");

    [Fact]
    public void Flushing_a_missing_file_or_folder_is_an_error()
    {
        Assert.Throws<FileNotFoundException>(() => SafeFiles.Flush(At("missing")));
        if (!OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => SafeFiles.FlushFolderOf(At("missing/file")));
    }

    /// <summary>A handle left open after each flush would add up over a long session.</summary>
    [Fact]
    public void Flushing_leaves_no_handle_open()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(At("file"), "x");
        for (int i = 0; i < 300; i++)
        {
            SafeFiles.Flush(At("file"));
            SafeFiles.FlushFolderOf(At("file"));
        }
        int open = 0;
        foreach (var handle in Directory.GetFiles("/proc/self/fd"))
        {
            // Other tests run beside this one and close files of theirs meanwhile.
            try { if (File.ResolveLinkTarget(handle, false)?.FullName.StartsWith(folder) == true) open++; }
            catch (IOException) { }
        }
        Assert.Equal(0, open);
    }
}
