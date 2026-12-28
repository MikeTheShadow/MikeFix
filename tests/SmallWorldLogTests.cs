using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

/// <summary>
/// SQLite reads the log up to the first spot that isn't right and says nothing about what comes after. After a power cut that is as it should be: the
/// rest is the one step that wasn't finished. If whole steps come after it, they were saved, and are damaged now.
/// </summary>
public sealed class SmallWorldLogTests : IDisposable
{
    const int Header = 32, Frame = 24 + 4096;
    readonly SmallWorldFiles files = new();
    public void Dispose() => files.Dispose();

    /// <summary>A world whose last five saves are only in the log.</summary>
    string WithLog(int saves = 5)
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world)) store.Close();
        using (var store = WorldStore.Open(world))
        {
            for (int i = 0; i < saves; i++) store.Save(RecordKind.Chunk, [(i, SmallWorldFiles.Bytes(i, 9000))]);
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        return world;
    }

    [Theory]
    [InlineData(3)]
    [InlineData(17)]
    [InlineData(Header + 5)]
    [InlineData(Header + 20)]
    [InlineData(Header + Frame + 500)]
    public void Damage_before_later_saves_is_found_and_nothing_is_written(long at)
    {
        string world = WithLog();
        SmallWorldFiles.Flip(world + "-wal", at);
        byte[] main = SmallWorldFiles.Read(world), log = SmallWorldFiles.Read(world + "-wal");
        Assert.Equal(Verdict.DamagedLog, WorldCheck.Check(world).Verdict);
        Assert.Equal(Verdict.DamagedLog, Assert.Throws<WorldRefusedException>(() => WorldStore.Open(world)).Result.Verdict);
        Assert.Equal(main, SmallWorldFiles.Read(world));
        Assert.Equal(log, SmallWorldFiles.Read(world + "-wal"));
    }

    /// <summary>SQLite puts a heading in front of what it finds, and that would be all a player gets to see.</summary>
    [Fact]
    public void The_first_problem_says_what_is_wrong()
    {
        string world = files.Make("world"), newer = files.At("newer");
        using (var store = WorldStore.Open(world)) store.Close();
        File.Copy(world, newer);
        using (var store = WorldStore.Open(newer))
        {
            for (int i = 0; i < 40; i++) store.Save(RecordKind.MapRegion, [(i, SmallWorldFiles.Bytes(i, 7000))]);
            Assert.True(store.Close());
        }
        using (var store = WorldStore.Open(newer))
        {
            for (int i = 0; i < 9; i++) store.SavePlayer("p" + i, SmallWorldFiles.Bytes(i, 9000));
            File.Copy(newer + "-wal", world + "-wal");
        }
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.BadLog, result.Verdict);
        Assert.DoesNotContain("***", result.Problems[0]);
        Assert.DoesNotContain("\n", result.Problems[0]);
    }

    /// <summary>Any part of the last step may be missing after a power cut.</summary>
    [Fact]
    public void A_last_step_that_was_cut_off_is_not_damage()
    {
        string world = WithLog();
        byte[] log = SmallWorldFiles.Read(world + "-wal");
        int frames = (log.Length - Header) / Frame;
        int commitBefore = Enumerable.Range(0, frames - 1).Last(i => log.AsSpan(Header + i * Frame + 4, 4).ContainsAnyExcept((byte)0));
        Assert.True(frames - commitBefore > 3);
        for (int lost = commitBefore + 1; lost < frames; lost++)
        {
            var torn = (byte[])log.Clone();
            Array.Clear(torn, Header + lost * Frame, Frame);
            File.WriteAllBytes(world + "-wal", torn);
            Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
            File.WriteAllBytes(world + "-wal", log[..(Header + lost * Frame + 1000)]);
            Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        }
        using var store = WorldStore.Open(world);
        Assert.Null(store.Read(RecordKind.Chunk, 4));
        Assert.Equal(SmallWorldFiles.Bytes(3, 9000), store.Read(RecordKind.Chunk, 3));
    }

    [Fact]
    public void A_first_step_that_was_cut_off_is_not_damage()
    {
        string world = WithLog(1);
        byte[] log = SmallWorldFiles.Read(world + "-wal");
        foreach (int at in new[] { Header + 9, Header + Frame + 700 })
        {
            var torn = (byte[])log.Clone();
            torn[at] ^= 8;
            File.WriteAllBytes(world + "-wal", torn);
            Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        }
        File.WriteAllBytes(world + "-wal", log[..10]);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    /// <summary>After folding without emptying, SQLite writes the log again from its beginning. What is left behind that is old.</summary>
    [Fact]
    public void Old_rests_in_the_log_are_not_damage()
    {
        string world = files.Make("world"), copy = files.At("copy");
        using (var connection = SmallWorldFiles.Connect(world))
        {
            for (int i = 0; i < 12; i++) SmallWorldFiles.AddToTotal(connection, i % 2 == 0 ? 5 : -5);
            SmallWorldFiles.Run(connection, "pragma wal_checkpoint(passive)");
            SmallWorldFiles.AddToTotal(connection, 5);
            SmallWorldFiles.AddToTotal(connection, -5);
            File.Copy(world, copy);
            File.Copy(world + "-wal", copy + "-wal");
        }
        Assert.True(new FileInfo(copy + "-wal").Length > 10 * Frame);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(copy).Verdict);
    }

    /// <summary>One bit in the header says in which order the bytes of all checksums are. SQLite skips the whole log if the header isn't right.</summary>
    [Theory]
    [InlineData(5, 32)]
    // Of a single step only as long as the checksum that connects it with the header is there.
    [InlineData(1, 24)]
    public void No_bit_of_the_header_can_hide_the_log(int saves, int bytes)
    {
        string world = WithLog(saves);
        for (int bit = 0; bit < bytes * 8; bit++)
        {
            SmallWorldFiles.Flip(world + "-wal", bit / 8, 1 << bit % 8);
            Assert.True(Verdict.DamagedLog == WorldCheck.Check(world).Verdict, $"bit {bit}");
            SmallWorldFiles.Flip(world + "-wal", bit / 8, 1 << bit % 8);
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    /// <summary>Some systems make a file longer before they write into it. Zeros fit the checksum of zeros.</summary>
    [Fact]
    public void A_log_of_zeros_is_an_empty_log()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world)) store.Close();
        File.WriteAllBytes(world + "-wal", new byte[Header + 3 * Frame]);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }
}
