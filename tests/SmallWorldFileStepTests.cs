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
    public void A_second_name_is_the_same_file_and_a_copy_is_not()
    {
        File.WriteAllText(At("file"), "x");
        var time = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(At("file"), time);
        Assert.True(SafeFiles.Link(At("file"), At("second")));
        File.Copy(At("file"), At("copy"));
        Assert.True(SafeFiles.IsSameFile(At("file"), At("second")));
        Assert.False(SafeFiles.IsSameFile(At("file"), At("copy")));
        Assert.False(SafeFiles.IsSameFile(At("file"), At("missing")));
        Assert.False(SafeFiles.IsSameFile(At("missing"), At("file")));
        // The game shows it to the player.
        Assert.Equal(time, File.GetLastWriteTimeUtc(At("file")));
        File.Delete(At("file"));
        Assert.Equal("x", File.ReadAllText(At("second")));
    }

    /// <summary>Some disks in a network give each file the number 0. Two files taken for one could mean that the wrong one is deleted.</summary>
    [Fact]
    public void Only_a_file_with_a_number_and_two_names_is_the_same()
    {
        Assert.True(SafeFiles.IsSame((1, 7, 2), (1, 7, 2)));
        Assert.False(SafeFiles.IsSame((1, 0, 2), (1, 0, 2)));
        Assert.False(SafeFiles.IsSame((1, 7, 1), (1, 7, 1)));
        Assert.False(SafeFiles.IsSame((1, 7, 2), (2, 7, 2)));
        Assert.False(SafeFiles.IsSame((1, 7, 2), null));
    }

    /// <summary>Windows lets nobody read the bytes that SQLite has locked, 1 GB into the file. Nothing is ever kept there.</summary>
    [Theory]
    [InlineData(50_000, 3)]
    [InlineData(65_536, 512)]
    [InlineData(99_700, 512)]
    [InlineData(100_000, 512)]
    [InlineData(200_000, 512)]
    public void Locked_bytes_are_read_before_and_then_left_alone(int at, int length)
    {
        var bytes = Bytes(3, 100_000);
        using var locked = new Locked(bytes, at, length);
        using var around = new AroundLock(locked, at, length);
        locked.IsLocked = true;
        for (int i = 0; i < 2; i++)
        {
            around.Position = 0;
            var read = new MemoryStream();
            around.CopyTo(read, 7001 + i * 60_000);
            Assert.Equal(bytes, read.ToArray());
        }
        if (at < bytes.Length)
        {
            locked.Position = at;
            Assert.Throws<IOException>(() => locked.ReadByte());
        }
    }

    /// <summary>A world that has grown over that spot just before the lock was there. To stop reading there would look like its end, and half a world like a complete copy.</summary>
    [Fact]
    public void A_file_that_grew_over_the_locked_bytes_is_not_read_as_a_shorter_one()
    {
        var file = new MemoryStream();
        file.Write(Bytes(3, 1000));
        using var around = new AroundLock(file, 1200, 100);
        file.Position = 1000;
        file.Write(Bytes(4, 1000));
        around.Position = 0;
        Assert.Throws<IOException>(() => around.CopyTo(Stream.Null));
    }

    sealed class Locked(byte[] bytes, int at, int length) : MemoryStream(bytes)
    {
        public bool IsLocked;
        // The one for spans comes here as well.
        public override int Read(byte[] buffer, int offset, int count) =>
            IsLocked && Position < Math.Min(at + length, Length) && Position + count > at ? throw new IOException("locked") : base.Read(buffer, offset, count);
        public override int ReadByte() => Read(new byte[1], 0, 1);
    }

    [Fact]
    public void A_second_name_never_takes_the_place_of_a_file()
    {
        File.WriteAllText(At("file"), "x");
        File.WriteAllText(At("other"), "other");
        Assert.False(SafeFiles.Link(At("file"), At("other")));
        Assert.Equal("other", File.ReadAllText(At("other")));
    }

    [Fact]
    public void Asking_if_the_disk_knows_links_leaves_nothing_there()
    {
        File.WriteAllText(At("file"), "x");
        Assert.True(SafeFiles.KnowsLinks(At("file")));
        SafeFiles.WithoutLinks = true;
        try
        {
            Assert.False(SafeFiles.KnowsLinks(At("file")));
            Assert.False(SafeFiles.Link(At("file"), At("second")));
        }
        finally { SafeFiles.WithoutLinks = false; }
        Assert.Single(Directory.GetFiles(folder));
        Assert.False(SafeFiles.KnowsLinks(At("missing/file")));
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
