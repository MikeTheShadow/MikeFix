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
    readonly List<string> told = [], stopped = [];
    long free = 10_000 * MB;

    string World => files.At("world");
    string Reserve => World + DiskRoom.Name;

    public void Dispose() => files.Dispose();

    DiskRoom Make() => new(World, () => free, told.Add, stopped.Add, 2 * MB);

    [Fact]
    public void The_reserve_is_there_during_the_session_only()
    {
        using (var room = Make())
        {
            Assert.False(File.Exists(Reserve));
            room.Tick();
            Assert.Equal(2 * MB, new FileInfo(Reserve).Length);
            // A disk that packs its files would give back nothing for zeros.
            Assert.True(File.ReadAllBytes(Reserve).Distinct().Count() > 200);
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
    public void Players_hear_of_it_once_and_then_the_server_stops_once()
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
        Assert.Empty(stopped);
        free = 255 * MB;
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.Single(stopped);
    }

    /// <summary>A small server could never be started otherwise.</summary>
    [Fact]
    public void With_little_room_from_the_start_it_is_only_told()
    {
        free = 200 * MB;
        using var room = Make();
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.Single(told);
        Assert.Empty(stopped);
        // And nothing is taken away from that.
        Assert.False(File.Exists(Reserve));
    }

    [Fact]
    public void Not_knowing_how_much_is_free_stops_nobody()
    {
        using var room = new DiskRoom(World, () => throw new IOException("a disk in a network"), told.Add, stopped.Add, 2 * MB);
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.Empty(told);
        Assert.Empty(stopped);
        Assert.True(File.Exists(Reserve));
    }

    [Fact]
    public void A_reserve_that_can_not_be_made_does_no_harm()
    {
        Directory.CreateDirectory(Reserve);
        using var room = Make();
        for (int i = 0; i < 3; i++) room.Tick();
        Assert.False(room.GiveUp());
        Assert.Empty(stopped);
    }
}
