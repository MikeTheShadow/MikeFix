using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Another world is put in the place of one. Whatever stops it, and whoever opens the world meanwhile, nothing that was ever saved may be lost.</summary>
public abstract class SmallWorldExchange : IDisposable
{
    protected readonly SmallWorldFiles files = new();
    public void Dispose() => files.Dispose();

    protected sealed class Cut : Exception;

    public enum Before { WithoutLog, WithLog, AllInTheLog, DamagedLog, Damaged }
    public enum Between { Nobody, TheGame, SomeonePlays }

    protected string World => files.At("my world.vcdbs");
    protected string NewFile => World + Exchange.New;

    /// <summary>Every record of a world with its log, or null if it can't be read.</summary>
    protected static string? Content(string world)
    {
        if (!File.Exists(world)) return null;
        var lines = new List<string>();
        try
        {
            using var connection = WorldCheck.Open(world, SqliteOpenMode.ReadOnly);
            foreach (var sql in new[] { "select * from mf_state", "select * from mf_chunk order by 1", "select * from mf_mapchunk order by 1", "select * from mf_mapregion order by 1", "select * from mf_list order by 1", "select * from playerdata order by 1", "select * from gamedata" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                using var row = command.ExecuteReader();
                while (row.Read()) lines.Add(string.Join("|", Enumerable.Range(0, row.FieldCount).Select(i => row.GetValue(i) is byte[] bytes ? Convert.ToHexString(bytes) : row.GetValue(i))));
            }
        }
        catch (SqliteException)
        {
            return null;
        }
        return string.Join("\n", lines);
    }

    protected string Make(Before before)
    {
        if (before == Before.AllInTheLog)
        {
            using var store = WorldStore.CreateNew(World);
            for (int i = 0; i < 5; i++) store.Save(RecordKind.Chunk, [(i, SmallWorldFiles.Bytes(i, 5000))]);
            store.SavePlayer("someone", SmallWorldFiles.Bytes(9, 800));
            store.SaveGameData(SmallWorldFiles.Bytes(10, 800));
            return World;
        }
        files.Make("my world.vcdbs");
        if (before == Before.WithoutLog) return World;
        using (var store = WorldStore.Open(World))
        {
            for (int i = 0; i < 5; i++) store.Save(RecordKind.Chunk, [(70 + i, SmallWorldFiles.Bytes(i, 200_000))]);
        }
        if (before == Before.DamagedLog) SmallWorldFiles.Flip(World + "-wal", 32 + 24 + 9000);
        if (before == Before.Damaged)
        {
            using var other = SmallWorldFiles.Connect(World);
            SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        }
        return World;
    }

    protected void MakeNew()
    {
        string other = files.Make("other");
        using (var store = WorldStore.Open(other)) store.SavePlayer("only in the new one", [1, 2, 3]);
        using (var store = WorldStore.Open(other)) store.CopyTo(NewFile);
        foreach (var file in Directory.GetFiles(files.Folder, "other*")) File.Delete(file);
    }

    /// <summary>What the game does with a world file before any mod is loaded, and when it is closed.</summary>
    static void OpenAsTheGame(string world)
    {
        if (!File.Exists(world)) throw new InvalidOperationException("The game would make a new world");
        try
        {
            using var game = SmallWorldFiles.Connect(world);
            foreach (var sql in new[] { "PRAGMA journal_mode=WAL;PRAGMA synchronous=Normal;", "CREATE TABLE IF NOT EXISTS chunk (position integer PRIMARY KEY, data BLOB)", "select data from gamedata" })
            {
                try { SmallWorldFiles.Run(game, sql); }
                catch (SqliteException) { }
            }
        }
        catch (SqliteException) { }
    }

    void Watch(string newOne)
    {
        // The new file may never lie beside a log that isn't its own.
        if (File.Exists(World) && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(World))) == newOne) Assert.Equal(0, new FileInfo(World + "-wal") is { Exists: true } log ? log.Length : 0);
    }

    protected void CutEverywhere(Before before, Between between)
    {
        int first = 0, cuts = 0;
        while (true)
        {
            bool cutFirst = false;
            int second = 0;
            while (true)
            {
                foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
                Make(before);
                MakeNew();
                byte[] file0 = File.ReadAllBytes(World), log0 = File.Exists(World + "-wal") ? File.ReadAllBytes(World + "-wal") : [];
                string? old = Content(World), fresh = Content(NewFile), played = null;
                string newSum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(NewFile)));

                cutFirst = Stopped(first, step => Exchange.Put(World, "before-test", step));
                if (!cutFirst) break;
                Meanwhile();
                bool cutSecond = Stopped(second, step => Exchange.Continue(World, step));
                if (cutSecond)
                {
                    Meanwhile();
                    Exchange.Continue(World);
                }
                cuts++;
                string where = $"cut before step {first}, then {(cutSecond ? second : "never")}";

                Assert.False(File.Exists(World + Exchange.Note), where);
                Assert.Empty(Directory.GetFiles(files.Folder).Where(file => file.Contains(".mikefix-") || file.Contains("unfinished")));
                string? now = Content(World);
                bool same = File.ReadAllBytes(World).AsSpan().SequenceEqual(file0);
                Assert.True(now != null || same, where + ": the world can't be read");
                if (played != null) Assert.True(now == played, where + ": what was played is gone");
                else Assert.True(now == fresh || now == old || same, where + ": neither the old nor the new world");
                if (now == fresh || played != null && played.Contains("new one"))
                {
                    Assert.True(File.Exists(World + ".before-test-1"), where + ": the old world is gone");
                    if (old != null) Assert.True(Content(World + ".before-test-1") == old, where + ": the old world has changed");
                    if (before is Before.DamagedLog && between == Between.Nobody)
                    {
                        Assert.Equal(file0, File.ReadAllBytes(World + ".before-test-1"));
                        Assert.Equal(log0, File.ReadAllBytes(World + ".before-test-1-wal"));
                    }
                }
                if (!cutSecond) break;
                second++;

                bool Stopped(int at, Action<Action> work)
                {
                    int step = 0;
                    try
                    {
                        work(() =>
                        {
                            Watch(newSum);
                            if (step++ == at) throw new Cut();
                        });
                        return false;
                    }
                    catch (Cut)
                    {
                        return true;
                    }
                }

                void Meanwhile()
                {
                    if (between == Between.Nobody) return;
                    OpenAsTheGame(World);
                    if (between != Between.SomeonePlays || WorldCheck.Check(World).Verdict != Verdict.Sound) return;
                    using (var store = WorldStore.Open(World))
                    {
                        store.SavePlayer("played", [7, .. BitConverter.GetBytes(second), (byte)(played == null ? 0 : 1)]);
                        // Killed the first time, closed the second.
                        if (played != null) store.Close();
                    }
                    played = Content(World)!;
                }
            }
            if (!cutFirst) break;
            first++;
        }
        Assert.True(cuts > 30, $"only {cuts} cuts");
        // Not cut off at all.
        Assert.Contains("only in the new one", Content(World)!);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
    }

}

// A class for each, because the tests of one class run one after the other.
public sealed class SmallWorldExchangeWithoutLogTests() : SmallWorldExchangeCuts(Before.WithoutLog);
public sealed class SmallWorldExchangeWithLogTests() : SmallWorldExchangeCuts(Before.WithLog);
public sealed class SmallWorldExchangeAllInTheLogTests() : SmallWorldExchangeCuts(Before.AllInTheLog);
public sealed class SmallWorldExchangeDamagedLogTests() : SmallWorldExchangeCuts(Before.DamagedLog);
public sealed class SmallWorldExchangeDamagedTests() : SmallWorldExchangeCuts(Before.Damaged);

public abstract class SmallWorldExchangeCuts(SmallWorldExchange.Before before) : SmallWorldExchange
{
    [Theory]
    [InlineData(Between.Nobody)]
    [InlineData(Between.TheGame)]
    [InlineData(Between.SomeonePlays)]
    public void Whatever_step_it_is_cut_off_at_nothing_is_lost(Between between) => CutEverywhere(before, between);
}

public sealed class SmallWorldExchangeTests : SmallWorldExchange
{
    [Fact]
    public void A_world_that_is_open_stays()
    {
        Make(Before.WithLog);
        MakeNew();
        using (var store = WorldStore.Open(World))
        {
            Assert.Throws<IOException>(() => Exchange.Put(World, "before-test"));
            store.SavePlayer("still here", [1]);
        }
        Assert.Contains("still here", Content(World)!);
        Assert.False(File.Exists(World + Exchange.Note));
    }

    /// <summary>While the player was thinking about the question, the game was started and closed again.</summary>
    [Fact]
    public void A_world_that_has_changed_since_the_new_one_was_made_stays()
    {
        Make(Before.WithLog);
        var made = Exchange.StateOf(World);
        MakeNew();
        // Only looking is no change.
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
        Assert.Equal(made, Exchange.StateOf(World));
        using (var store = WorldStore.Open(World)) store.SavePlayer("still here", [1]);
        Assert.Throws<IOException>(() => Exchange.Put(World, "before-test", made: made));
        Assert.Contains("still here", Content(World)!);
        Assert.False(File.Exists(World + Exchange.Note));
    }

    /// <summary>The world is opened in the moment before its place is taken.</summary>
    [Fact]
    public void Who_opens_it_at_the_last_moment_keeps_it()
    {
        for (int at = 0; ; at++)
        {
            foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
            Make(Before.WithLog);
            MakeNew();
            int step = 0;
            WorldStore? store = null;
            bool refused = false;
            try
            {
                Exchange.Put(World, "before-test", () =>
                {
                    if (step++ != at) return;
                    try { store = WorldStore.Open(World); }
                    catch (Exception e) when (e is WorldRefusedException or SqliteException or WorldDamagedException) { }
                });
            }
            catch (IOException)
            {
                refused = true;
            }
            if (step <= at) break;
            using (store) store?.SavePlayer("still here", [1]);
            if (store == null) Assert.False(refused);
            else
            {
                Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
                Assert.True(Content(World)!.Contains("still here"), $"opened before step {at}");
            }
        }
    }

    [Fact]
    public void An_old_name_is_never_used_twice()
    {
        Make(Before.WithLog);
        MakeNew();
        File.WriteAllText(World + ".before-test-1-wal", "of someone");
        Exchange.Put(World, "before-test");
        Assert.Equal("of someone", File.ReadAllText(World + ".before-test-1-wal"));
        Assert.True(File.Exists(World + ".before-test-2"));
    }

    [Fact]
    public void Through_a_link_the_real_file_is_exchanged()
    {
        Make(Before.WithLog);
        MakeNew();
        string link = files.At("link.vcdbs");
        File.CreateSymbolicLink(link, World);
        Exchange.Put(link, "before-test");
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Contains("only in the new one", Content(World)!);
    }

    [Fact]
    public void A_world_that_is_gone_is_simply_put_there()
    {
        Make(Before.WithLog);
        MakeNew();
        File.Delete(World);
        Exchange.Put(World, "before-test");
        Assert.Contains("only in the new one", Content(World)!);
        Assert.True(File.Exists(World + ".before-test-1-wal"));
    }

    /// <summary>While the stub was there, the file that was to take its place was lost or damaged. The old world is better than none.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Without_the_new_file_the_old_world_comes_back(bool deleted)
    {
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        int step = 0;
        Assert.Throws<Cut>(() => Exchange.Put(World, "before-test", () =>
        {
            if (File.Exists(World) && new FileInfo(World).Length == 64 && step++ == 1) throw new Cut();
        }));
        if (deleted) File.Delete(NewFile);
        else SmallWorldFiles.Flip(NewFile, 9000);
        Assert.Equal(Exchange.Outcome.PutBack, Exchange.Continue(World));
        Assert.Equal(old, Content(World));
        Assert.False(File.Exists(World + Exchange.Note));
    }

    /// <summary>Somebody helped themselves while the stub was there.</summary>
    [Fact]
    public void What_somebody_else_put_there_is_kept()
    {
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        int step = 0;
        Assert.Throws<Cut>(() => Exchange.Put(World, "before-test", () =>
        {
            if (File.Exists(World) && new FileInfo(World).Length == 64 && step++ == 1) throw new Cut();
        }));
        File.WriteAllText(World, "something of the player");
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.Contains("only in the new one", Content(World)!);
        Assert.Equal(old, Content(World + ".before-test-1"));
        Assert.Contains(Directory.GetFiles(files.Folder), file => new FileInfo(file).Length < 100 && File.ReadAllText(file) == "something of the player");
    }

    /// <summary>They can be as big as the world.</summary>
    [Fact]
    public void Half_finished_files_don_t_stay()
    {
        Make(Before.WithLog);
        var before = Directory.GetFiles(files.Folder).Order().ToArray();
        foreach (var end in new[] { ".mikefix-new", ".mikefix-new.unfinished", ".mikefix-new.unfinished-journal", ".mikefix-work", ".mikefix-work-wal", ".mikefix-work-wal.unfinished", ".mikefix-work.unfinished", ".mikefix-exchange.unfinished", ".mikefix-lock" }) File.WriteAllText(World + end, "x");
        Assert.Equal(Exchange.Outcome.Nothing, Exchange.Continue(World));
        Assert.Equal(before, Directory.GetFiles(files.Folder).Order());
    }

    /// <summary>Otherwise the file that one of them has made could be put in place by the other, which has asked about something else.</summary>
    [Fact]
    public void Only_one_program_at_a_time_works_on_a_world()
    {
        Make(Before.WithLog);
        MakeNew();
        using (Exchange.Alone(World))
        {
            Assert.Throws<IOException>(() => Exchange.Continue(World));
            Assert.Throws<IOException>(() => Exchange.Put(World, "before-test"));
            Assert.True(File.Exists(NewFile));
            Exchange.Put(World, "before-test", alone: true);
        }
        Assert.Contains("only in the new one", Content(World)!);
    }

    [Fact]
    public void Without_a_note_nothing_happens()
    {
        Make(Before.WithLog);
        var before = Directory.GetFiles(files.Folder).Order().ToArray();
        Assert.Equal(Exchange.Outcome.Nothing, Exchange.Continue(World));
        Assert.Equal(before, Directory.GetFiles(files.Folder).Order());
    }
}
