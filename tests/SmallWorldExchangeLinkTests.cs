using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The old world is renamed, not copied: a world of 20 GB doesn't need another 20 GB for a moment.</summary>
public sealed class SmallWorldExchangeLinkTests : SmallWorldExchange
{
    string Witness => files.At("witness");

    /// <summary>The bytes that all files take, each counted once however many names it has.</summary>
    long Taken()
    {
        var counted = new List<string>();
        foreach (var file in Directory.GetFiles(files.Folder)) if (!counted.Any(one => SafeFiles.IsSameFile(one, file))) counted.Add(file);
        return counted.Sum(file => new FileInfo(file).Length);
    }

    [Fact]
    public void The_old_world_is_the_same_file_as_before_and_was_never_there_twice()
    {
        Make(Before.WithLog);
        MakeNew();
        long world = new FileInfo(World).Length, log = new FileInfo(World + "-wal").Length, start = Taken(), most = 0;
        Assert.True(world > 100_000);
        Assert.True(SafeFiles.Link(World, Witness));
        string old = Exchange.Put(World, "before-test", () => most = Math.Max(most, Taken()));
        Assert.True(SafeFiles.IsSameFile(Witness, old));
        // The log is copied, and the notes are small.
        Assert.InRange(most, start, start + log + 5000);
    }

    /// <summary>There may be no room for a copy when the old world has to come back, either.</summary>
    [Theory]
    [InlineData(Before.WithLog)]
    [InlineData(Before.WithoutLog)]
    public void Putting_back_needs_no_room_for_the_world(Before before)
    {
        Make(before);
        MakeNew();
        string old = Content(World)!;
        Assert.True(SafeFiles.Link(World, Witness));
        CutWhen(() => IsStub);
        SmallWorldFiles.Flip(NewFile, 9000);
        Assert.Equal(Exchange.Outcome.PutBack, Exchange.Continue(World));
        Assert.True(SafeFiles.IsSameFile(Witness, World));
        Assert.Equal(old, Content(World));
    }

    /// <summary>It was damaged before all this began, is back, and the game folds its log. That it can't be checked is no reason to look for another one.</summary>
    [Fact]
    public void A_damaged_world_that_is_back_and_was_used_stays()
    {
        int used = 0;
        for (int at = 0; ; at++)
        {
            foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
            Make(Before.Damaged);
            MakeNew();
            string old = Content(World)!;
            CutWhen(() => IsStub && !HasLog);
            File.Delete(NewFile);
            int step = 0;
            bool cut = false;
            try
            {
                Exchange.Continue(World, () =>
                {
                    if (step++ == at) throw new Cut();
                });
            }
            catch (Cut) { cut = true; }
            if (!cut) break;
            if (!IsStub && File.Exists(World))
            {
                used++;
                using var game = SmallWorldFiles.Connect(World);
                SmallWorldFiles.Run(game, "pragma wal_checkpoint(truncate)");
            }
            Exchange.Continue(World);
            Assert.True(old == Content(World), $"cut {at}: the old world isn't back");
            Assert.Equal(["my world.vcdbs"], Directory.GetFiles(files.Folder).Select(Path.GetFileName).Where(name => !name!.EndsWith("-wal") && !name.EndsWith("-shm")));
        }
        Assert.True(used > 1, $"only {used} times");
    }

    /// <summary>On Linux and Mac, closing the file under its second name would let go of the lock on it.</summary>
    [Fact]
    public void Nobody_else_gets_in_until_the_new_world_is_there()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (bool again in new[] { false, true })
        {
            foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
            Make(Before.WithLog);
            MakeNew();
            string number = Number(World);
            int seen = 0;
            var problems = new List<string>();
            // The first step only asks. From the note on, the world is held.
            void Look()
            {
                if (!File.Exists(World + Exchange.Note) || !File.Exists(NewFile)) return;
                seen++;
                // With many locks coming and going, the list can lack a line for a moment. A lock that was let go of never comes back.
                bool locked = false;
                for (int i = 0; i < 50 && !locked; i++)
                {
                    if (i > 0) System.Threading.Thread.Sleep(5);
                    locked = File.ReadAllLines("/proc/locks").Any(line => line.Contains("WRITE") && line.Contains($" {Environment.ProcessId} ") && line.Contains($":{number} "));
                }
                if (!locked) problems.Add($"step {seen}");
            }
            if (again)
            {
                // The second name is there already, and is looked at again.
                CutWhen(() => IsReady);
                int step = 0;
                Exchange.Continue(World, () =>
                {
                    if (step++ > 0) Look();
                });
            }
            else Exchange.Put(World, "before-test", Look);
            Assert.True(seen > 4, $"only {seen} steps");
            Assert.True(problems.Count == 0, $"again {again}: not locked at {string.Join(", ", problems)} of {seen}");
        }
    }

    static string Number(string file)
    {
        using var stat = Process.Start(new ProcessStartInfo("stat", ["-c", "%i", file]) { RedirectStandardOutput = true })!;
        return stat.StandardOutput.ReadToEnd().Trim();
    }

    /// <summary>The user has copied the old world back by hand while the stub was there, but not its log. It looks the same, and is another file.</summary>
    [Fact]
    public void A_copy_of_the_old_world_is_not_taken_for_the_old_world()
    {
        Make(Before.WithLog);
        MakeNew();
        byte[] log = SmallWorldFiles.Read(World + "-wal");
        string old = Content(World)!;
        CutWhen(() => IsStub && !HasLog);
        File.Copy(World + ".mikefix-old", World, true);
        // Nobody has played in it. It would lack the last saves, and the new world has them.
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.Contains("only in the new one", Content(World)!);
        Assert.Equal(old, Content(World + ".before-test-1"));
        Assert.True(IsSomewhere(log));
    }

    public override void Dispose()
    {
        (SafeFiles.WithoutLinks, SafeFiles.FreeLeft) = (false, null);
        base.Dispose();
    }

    /// <summary>
    /// The world waits for the stub, and its log is gone or damaged: by a program, or a disk that lost what it hadn't written. The copy of the log is the last one there is, and it isn't thrown away because
    /// the world without it can be opened as well.
    /// </summary>
    [Theory]
    [MemberData(nameof(Harms))]
    public void Without_its_log_the_world_has_not_been_played_in(string harm, Before before, bool newThere, bool copying)
    {
        SafeFiles.WithoutLinks = copying;
        Make(before);
        MakeNew();
        string old = Content(World)!;
        CutWhen(() => IsReady);
        Harm(World + "-wal", harm);
        // SQLite says nothing about it, and opens the world as it was before the last saves.
        Assert.NotEqual(old, Content(World));
        if (!newThere) File.Delete(NewFile);
        Assert.Equal(newThere ? Exchange.Outcome.Done : Exchange.Outcome.PutBack, Exchange.Continue(World));
        Assert.Equal(old, Content(newThere ? World + ".before-test-1" : World));
        if (newThere) Assert.Contains("only in the new one", Content(World)!);
        // Nobody can have changed the world itself, so no copy of it is needed. The odd log is small.
        Assert.DoesNotContain(Directory.GetFiles(files.Folder, "*.unknown-*"), file => !file.EndsWith("-wal"));
    }

    public static IEnumerable<object[]> Harms() =>
        from harm in new[] { "gone", "damaged", "cut off", "header" } from before in new[] { Before.WithLog, Before.Normal } from newThere in new[] { true, false } from copying in new[] { true, false }
        select new object[] { harm, before, newThere, copying };

    static void Harm(string log, string harm)
    {
        if (harm == "gone") File.Delete(log);
        else if (harm == "damaged") SmallWorldFiles.Flip(log, 32 + 24 + 9000);
        else if (harm == "header") SmallWorldFiles.Flip(log, 17);
        else
        {
            using var file = File.OpenWrite(log);
            file.SetLength(file.Length / 2);
        }
    }

    /// <summary>The game has found the damage, left out the rest of its log and gone on from there. What it saved since then is the world now.</summary>
    [Fact]
    public void A_log_that_was_written_to_after_damage_counts()
    {
        Make(Before.WithLog);
        MakeNew();
        CutWhen(() => IsReady);
        byte[] log = SmallWorldFiles.Read(World + "-wal");
        SmallWorldFiles.Flip(World + "-wal", 32 + 24 + 400_000);
        byte[] before = SmallWorldFiles.Read(World);
        using (var game = WorldCheck.Open(World, SqliteOpenMode.ReadWrite)) SmallWorldFiles.Run(game, "create table played(a)");
        Assert.Equal(before, SmallWorldFiles.Read(World));
        Exchange.Continue(World);
        Assert.Contains(Directory.GetFiles(files.Folder).Where(file => !file.EndsWith("-wal") && !file.EndsWith("-shm")), file =>
        {
            using var one = WorldCheck.Open(file, SqliteOpenMode.ReadOnly);
            return (long)SmallWorldFiles.Run(one, "select count(*) from sqlite_master where name='played'")! == 1;
        });
        // What the game has left out is nowhere else but in the new world, and that may be thrown away.
        Assert.True(IsSomewhere(log));
    }

    /// <summary>The same just after the old world was put back.</summary>
    [Theory]
    [InlineData("damaged", Before.WithLog)]
    [InlineData("damaged", Before.Normal)]
    [InlineData("cut off", Before.Normal)]
    [InlineData("header", Before.Normal)]
    public void A_log_that_is_damaged_right_after_putting_back_is_replaced(string harm, Before before)
    {
        Make(before);
        MakeNew();
        string old = Content(World)!;
        CutWhen(() => IsStub && !HasLog);
        File.Delete(NewFile);
        Assert.Throws<Cut>(() => Exchange.Continue(World, () =>
        {
            if (!IsStub && HasLog) throw new Cut();
        }));
        Harm(World + "-wal", harm);
        Assert.NotEqual(old, Content(World));
        Assert.Equal(Exchange.Outcome.PutBack, Exchange.Continue(World));
        Assert.Equal(old, Content(World));
    }

    [Fact]
    public void Without_links_and_room_for_a_copy_nothing_is_written()
    {
        Make(Before.WithLog);
        MakeNew();
        var before = Exchange.StateOf(World);
        (SafeFiles.WithoutLinks, SafeFiles.FreeLeft) = (true, new FileInfo(World).Length);
        bool copied = false;
        Assert.Contains("free", Assert.ThrowsAny<IOException>(() => Exchange.Put(World, "before-test", () => copied |= File.Exists(World + ".mikefix-old"))).Message);
        Assert.False(copied);
        Assert.Equal(before, Exchange.StateOf(World));
        Assert.False(File.Exists(World + Exchange.Note));
    }

    /// <summary>Such disks don't replace a file in one step for sure, either. There was room for a copy, so the old world stays aside until the other is complete.</summary>
    [Fact]
    public void Without_links_the_old_world_stays_aside_until_it_is_back()
    {
        SafeFiles.WithoutLinks = true;
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        CutWhen(() => IsStub);
        File.Delete(NewFile);
        bool both = false;
        Assert.Equal(Exchange.Outcome.PutBack, Exchange.Continue(World, () =>
        {
            if (File.ReadAllText(World + Exchange.Note).Contains("\nback\n")) return;
            Assert.True(File.Exists(World + ".mikefix-old"));
            both |= !IsStub;
        }));
        Assert.True(both);
        Assert.Equal(old, Content(World));
    }

    /// <summary>It can be as big as a world, and there may be room for one.</summary>
    [Fact]
    public void What_somebody_put_there_is_copied_only_once()
    {
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        CutWhen(() => IsStub && !HasLog);
        File.WriteAllText(World, "something of the player");
        File.Delete(NewFile);
        Assert.Equal(Exchange.Outcome.PutBack, Exchange.Continue(World));
        Assert.Equal(old, Content(World));
        Assert.Single(Directory.GetFiles(files.Folder, "*.unknown-*"));
    }

    /// <summary>A backup that is exactly the world as it is, put in its place, and the last step fails.</summary>
    [Fact]
    public void Two_equal_worlds_are_not_mixed_up()
    {
        Make(Before.WithoutLog);
        File.Copy(World, NewFile);
        Assert.Throws<IOException>(() => Exchange.Put(World, "before-test", () =>
        {
            if (!File.Exists(NewFile) && !IsStub) throw new IOException("a virus scanner");
        }));
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.True(File.Exists(World + ".before-test-1"));
    }
}
