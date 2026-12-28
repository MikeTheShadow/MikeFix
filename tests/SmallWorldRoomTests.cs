using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

/// <summary>What is done before the disk is full. That it is full in fact is tried on a small disk, not here.</summary>
public sealed class SmallWorldRoomTests : IDisposable
{
    const long MB = 1 << 20;
    readonly SmallWorldFiles files = new();
    readonly List<string> told = [];
    long free = 10_000 * MB;

    string World => files.At("world");
    string Reserve => World + DiskRoom.Name;

    public void Dispose() => files.Dispose();

    DiskRoom Make() => new(World, () => free, told.Add, 2 * MB);

    [Fact]
    public void The_reserve_is_there_during_the_session_only()
    {
        using (var room = Make())
        {
            Assert.False(File.Exists(Reserve));
            room.Tick();
            Assert.Equal(2 * MB, new FileInfo(Reserve).Length);
            // A disk that packs its files would give back nothing for zeros.
            Assert.True(SmallWorldFiles.Read(Reserve).Distinct().Count() > 200);
        }
        Assert.Empty(Directory.GetFiles(files.Folder));
    }

    [Fact]
    public void It_can_be_given_up_once()
    {
        using var room = Make();
        room.Tick();
        Assert.True(room.GiveUp());
        Assert.False(File.Exists(Reserve));
        Assert.False(room.GiveUp());
        // It would take the room again that the last saves need.
        room.Tick();
        Assert.False(File.Exists(Reserve));
    }

    /// <summary>A half made one, or one of a session that was killed.</summary>
    [Theory]
    [InlineData(100)]
    [InlineData(2 * MB)]
    public void What_was_left_behind_is_used_or_made_again(long size)
    {
        File.WriteAllBytes(Reserve, new byte[size]);
        using var room = Make();
        room.Tick();
        Assert.Equal(2 * MB, new FileInfo(Reserve).Length);
    }

    [Fact]
    public void Players_hear_of_it_once()
    {
        using var room = Make();
        room.Tick();
        free = 500 * MB;
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.Contains("500 MB", Assert.Single(told));
        // Around the limit, not every change is news.
        free = 520 * MB;
        room.Tick();
        free = 510 * MB;
        room.Tick();
        Assert.Single(told);
        free = 5000 * MB;
        room.Tick();
        free = 400 * MB;
        room.Tick();
        Assert.Equal(2, told.Count);
    }

    /// <summary>It would only take away from that.</summary>
    [Fact]
    public void With_little_room_from_the_start_there_is_no_reserve()
    {
        free = 200 * MB;
        using var room = Make();
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.Single(told);
        Assert.False(File.Exists(Reserve));
    }

    [Fact]
    public void Not_knowing_how_much_is_free_stops_nobody()
    {
        using var room = new DiskRoom(World, () => throw new IOException("a disk in a network"), told.Add, 2 * MB);
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.Empty(told);
        Assert.True(File.Exists(Reserve));
    }

    [Fact]
    public void A_reserve_that_can_not_be_made_does_no_harm()
    {
        Directory.CreateDirectory(Reserve);
        using var room = Make();
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.False(room.GiveUp());
    }

    /// <summary>The player was told that there is little room, and has made some.</summary>
    [Fact]
    public void Once_there_is_room_the_reserve_is_made()
    {
        free = 200 * MB;
        using var room = Make();
        room.Tick();
        Assert.False(File.Exists(Reserve));
        free = 20_000 * MB;
        room.Tick();
        Assert.True(File.Exists(Reserve));
    }

    /// <summary>Some disks keep the same block only once. Then giving up the reserve would free next to nothing.</summary>
    [Fact]
    public void No_part_of_the_reserve_is_there_twice()
    {
        // What a session that was killed has left behind can be anything, also only zeros.
        File.WriteAllBytes(Reserve, new byte[2 * MB]);
        using var room = Make();
        room.Tick();
        var blocks = SmallWorldFiles.Read(Reserve).Chunk(4096).Select(Convert.ToHexString).ToList();
        Assert.Equal(512, blocks.Count);
        Assert.Equal(512, blocks.Distinct().Count());
    }

    /// <summary>Some disks only notice at flushing that there is no room. But a flush can fail for other reasons, too.</summary>
    [Theory]
    [InlineData(13, 13, null, true)]
    [InlineData(10, 778, null, true)]
    [InlineData(10, 1034, 1000L, true)]
    [InlineData(10, 1290, 1000L, true)]
    [InlineData(10, 1034, 1L << 40, false)]
    [InlineData(10, 1034, null, false)]
    [InlineData(5, 5, 1000L, false)]
    [InlineData(0, 0, 1000L, true)]
    [InlineData(0, 0, 1L << 40, false)]
    public void What_a_full_disk_looks_like(int code, int extended, long? free, bool full) =>
        Assert.Equal(full, WorldStore.IsFull(code == 0 ? new IOException("no room") : new Microsoft.Data.Sqlite.SqliteException("", code, extended), () => free));
}
