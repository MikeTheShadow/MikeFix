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
    public virtual void Dispose() => files.Dispose();

    protected sealed class Cut : Exception;

    public enum Before { WithoutLog, WithLog, AllInTheLog, DamagedLog, Damaged, Normal, BackToNormal }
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
            var tables = new List<string>();
            using (var names = connection.CreateCommand())
            {
                names.CommandText = "select name from sqlite_master where type='table' and name <> 'sqlite_sequence' order by 1";
                using var name = names.ExecuteReader();
                while (name.Read()) tables.Add(name.GetString(0));
            }
            foreach (var table in tables)
            {
                using var command = connection.CreateCommand();
                command.CommandText = $"select * from {table} order by 1";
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
        if (before == Before.Normal)
        {
            // As the game leaves it when it is killed.
            using var game = WorldCheck.Open(World, SqliteOpenMode.ReadWriteCreate);
            foreach (var sql in new[] { "PRAGMA journal_mode=WAL", "PRAGMA synchronous=Normal", "CREATE TABLE chunk (position integer PRIMARY KEY, data BLOB)", "CREATE TABLE gamedata (savegameid integer PRIMARY KEY, data BLOB)",
                "CREATE TABLE playerdata (playerid integer PRIMARY KEY AUTOINCREMENT, playeruid TEXT, data BLOB)", "insert into gamedata values(1, randomblob(900))", "PRAGMA wal_checkpoint(truncate)",
                "insert into chunk with recursive n(i) as (select 1 union all select i+1 from n where i<40) select i, randomblob(5000) from n" }) SmallWorldFiles.Run(game, sql);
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

    protected void MakeNew(Before before = Before.WithLog)
    {
        if (before == Before.BackToNormal)
        {
            MikeFix.SmallWorlds.Outside.Ways.ToNormal(World);
            using var normal = SmallWorldFiles.Connect(NewFile);
            SmallWorldFiles.Run(normal, "insert into playerdata(playeruid, data) values('only in the new one', x'01')");
            return;
        }
        string other = files.Make("other");
        using (var store = WorldStore.Open(other)) store.SavePlayer("only in the new one", [1, 2, 3]);
        using (var store = WorldStore.Open(other)) store.CopyTo(NewFile);
        foreach (var file in Directory.GetFiles(files.Folder, "other*")) File.Delete(file);
    }

    /// <summary>What the game does with a world file before any mod is loaded, and when it is closed.</summary>
    protected static void OpenAsTheGame(string world)
    {
        if (!File.Exists(world)) throw new InvalidOperationException("The game would make a new world");
        try
        {
            using var game = SmallWorldFiles.Connect(world);
            // Locked: it would wait for a while and then give up.
            if (SQLitePCL.raw.sqlite3_exec(game.Handle!, "PRAGMA journal_mode=WAL") == SQLitePCL.raw.SQLITE_BUSY) return;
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
        if (File.Exists(World) && Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(SmallWorldFiles.Read(World))) == newOne) Assert.Equal(0, new FileInfo(World + "-wal") is { Exists: true } log ? log.Length : 0);
    }

    /// <param name="copying">On a disk that knows no links, the old world is copied. Then what the game does with it after the note is complete can't reach the copy</param>
    protected void CutEverywhere(Before before, Between between, bool copying = false)
    {
        SafeFiles.WithoutLinks = copying;
        int first = 0, cuts = 0;
        while (true)
        {
            bool cutFirst = false;
            int second = 0;
            while (true)
            {
                foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
                Make(before);
                MakeNew(before);
                byte[] file0 = SmallWorldFiles.Read(World), log0 = File.Exists(World + "-wal") ? SmallWorldFiles.Read(World + "-wal") : [];
                string? old = Content(World), fresh = Content(NewFile), played = null;
                string newSum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(SmallWorldFiles.Read(NewFile)));

                cutFirst = Stopped(first, step => Exchange.Put(World, "before-test", step));
                if (!cutFirst) break;
                bool complete = File.Exists(World + Exchange.Note) && !File.ReadAllText(World + Exchange.Note).Contains("\nbegun\n");
                // Until the stub takes its place, the world is as much the player's as before.
                bool inPlace = SmallWorldFiles.Read(World).AsSpan().SequenceEqual(file0);
                Meanwhile();
                Exchange.Outcome outcome = default;
                bool cutSecond = Stopped(second, step => outcome = Exchange.Continue(World, step));
                if (cutSecond)
                {
                    Meanwhile();
                    outcome = Exchange.Continue(World);
                }
                cuts++;
                string where = $"cut before step {first}, then {(cutSecond ? second : "never")}";

                Assert.False(File.Exists(World + Exchange.Note), where);
                Assert.Empty(Directory.GetFiles(files.Folder).Where(file => file.Contains(".mikefix-") || file.Contains("unfinished") || file.Contains("NOT FINISHED")));
                string? now = Content(World);
                bool same = SmallWorldFiles.Read(World).AsSpan().SequenceEqual(file0);
                Assert.True(now != null || same, where + ": the world can't be read");
                if (played != null) Assert.True(now == played, where + ": what was played is gone");
                else Assert.True(now == fresh || now == old || same, where + ": neither the old nor the new world");
                bool isNew = now == fresh || played != null && played.Contains("new one");
                // What the player is told has to be true.
                if (outcome != Exchange.Outcome.Nothing) Assert.True(isNew == (outcome == Exchange.Outcome.Done), $"{where}: told {outcome}, but {(isNew ? "the new" : "the old")} world is there");
                if (outcome == Exchange.Outcome.Cleared && complete) Assert.True(same && between == Between.Nobody, where + ": told that nothing has changed");
                if (outcome == Exchange.Outcome.Stayed) Assert.True(between != Between.Nobody && File.Exists(World + ".before-test-1") == copying, where + ": told that it was changed");
                // A second name for the world that is played in would look like a copy that can be deleted or kept, and is neither.
                Assert.All(Directory.GetFiles(files.Folder).Where(file => file != World), file => Assert.False(SafeFiles.IsSameFile(file, World), $"{where}: {file} is the world itself"));
                Assert.All(Directory.GetFiles(files.Folder, "*-wal"), file => Assert.True(File.Exists(file[..^4]), $"{where}: {file} without its world"));
                // From the moment the old world is out of its place, not one byte of its files may be lost, whatever the game does.
                if (complete && (copying || !inPlace || between == Between.Nobody))
                {
                    var all = Directory.GetFiles(files.Folder).Select(File.ReadAllBytes).ToList();
                    Assert.True(all.Any(bytes => bytes.AsSpan().SequenceEqual(file0)), where + ": the old file is gone");
                    Assert.True(log0.Length == 0 || all.Any(bytes => bytes.AsSpan().SequenceEqual(log0)), where + ": the old log is gone");
                }
                if (isNew)
                {
                    Assert.True(File.Exists(World + ".before-test-1"), where + ": the old world is gone");
                    if (old != null) Assert.True(Content(World + ".before-test-1") == old, where + ": the old world has changed");
                    if (before is Before.DamagedLog && between == Between.Nobody)
                    {
                        Assert.Equal(file0, SmallWorldFiles.Read(World + ".before-test-1"));
                        Assert.Equal(log0, SmallWorldFiles.Read(World + ".before-test-1-wal"));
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
                    if (between != Between.SomeonePlays) return;
                    // Killed the first time, closed the second.
                    byte[] progress = [7, .. BitConverter.GetBytes(second), (byte)(played == null ? 0 : 1)];
                    if (Content(World) is { } text && !text.Contains(WorldLayout.Lock))
                    {
                        using var game = played == null ? WorldCheck.Open(World, SqliteOpenMode.ReadWrite) : SmallWorldFiles.Connect(World);
                        SmallWorldFiles.Run(game, $"insert into playerdata(playeruid, data) values('played', x'{Convert.ToHexString(progress)}')");
                    }
                    else if (WorldCheck.Check(World).Verdict == Verdict.Sound)
                    {
                        using var store = WorldStore.Open(World);
                        store.SavePlayer("played", progress);
                        if (played != null) store.Close();
                    }
                    else return;
                    played = Content(World)!;
                }
            }
            if (!cutFirst) break;
            first++;
        }
        Assert.True(cuts > 30, $"only {cuts} cuts");
        // Not cut off at all.
        Assert.Contains("only in the new one", Content(World)!);
        Assert.Equal(before == Before.BackToNormal ? Verdict.UnknownFormat : Verdict.Sound, WorldCheck.Check(World).Verdict);
    }

    /// <summary>Stops an exchange as soon as this is true.</summary>
    protected void CutWhen(Func<bool> now) => Assert.Throws<Cut>(() => Exchange.Put(World, "before-test", () =>
    {
        if (now()) throw new Cut();
    }));

    protected bool IsReady => File.Exists(World + Exchange.Note) && !File.ReadAllText(World + Exchange.Note).Contains("\nbegun\n");
    protected bool IsStub => new FileInfo(World) is { Exists: true, Length: 64 };
    protected bool HasLog => new FileInfo(World + "-wal") is { Exists: true, Length: > 0 };
    protected bool IsSomewhere(byte[] content) => Directory.GetFiles(files.Folder).Any(file => SmallWorldFiles.Read(file).AsSpan().SequenceEqual(content));
}

// A class for each, because the tests of one class run one after the other.
public sealed class SmallWorldExchangeWithoutLogTests() : SmallWorldExchangeCuts(Before.WithoutLog);
public sealed class SmallWorldExchangeWithLogTests() : SmallWorldExchangeCuts(Before.WithLog);
public sealed class SmallWorldExchangeAllInTheLogTests() : SmallWorldExchangeCuts(Before.AllInTheLog);
public sealed class SmallWorldExchangeDamagedLogTests() : SmallWorldExchangeCuts(Before.DamagedLog);
public sealed class SmallWorldExchangeDamagedTests() : SmallWorldExchangeCuts(Before.Damaged);

public sealed class SmallWorldExchangeNormalTests() : SmallWorldExchangeCuts(Before.Normal);
public sealed class SmallWorldExchangeBackToNormalTests() : SmallWorldExchangeCuts(Before.BackToNormal);

public sealed class SmallWorldExchangeCopyingWithLogTests() : SmallWorldExchangeCuts(Before.WithLog, true);
public sealed class SmallWorldExchangeCopyingDamagedLogTests() : SmallWorldExchangeCuts(Before.DamagedLog, true);
public sealed class SmallWorldExchangeCopyingDamagedTests() : SmallWorldExchangeCuts(Before.Damaged, true);
public sealed class SmallWorldExchangeCopyingNormalTests() : SmallWorldExchangeCuts(Before.Normal, true);

public abstract class SmallWorldExchangeCuts(SmallWorldExchange.Before before, bool copying = false) : SmallWorldExchange
{
    [Theory]
    [InlineData(Between.Nobody)]
    [InlineData(Between.TheGame)]
    [InlineData(Between.SomeonePlays)]
    public void Whatever_step_it_is_cut_off_at_nothing_is_lost(Between between) => CutEverywhere(before, between, copying);

    public override void Dispose()
    {
        SafeFiles.WithoutLinks = false;
        base.Dispose();
    }
}

public sealed class SmallWorldExchangePutBackTests : SmallWorldExchange
{
    /// <summary>Putting back is cut off as well, and a server that starts by itself folds the log into the stub.</summary>
    [Theory]
    [InlineData(Before.WithLog, true)]
    [InlineData(Before.WithLog, false)]
    [InlineData(Before.AllInTheLog, true)]
    [InlineData(Before.AllInTheLog, false)]
    [InlineData(Before.DamagedLog, true)]
    [InlineData(Before.DamagedLog, false)]
    [InlineData(Before.Normal, true)]
    public void Putting_back_can_be_cut_off_at_any_step(Before before, bool deleted)
    {
        foreach (bool withoutCut in new[] { false, true })
        foreach (bool game in new[] { false, true })
        for (int at = 0; ; at++)
        {
            foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
            Make(before);
            MakeNew();
            string old = Content(World)!;
            byte[] log = SmallWorldFiles.Read(World + "-wal");
            CutWhen(() => IsStub && !HasLog);
            if (deleted) File.Delete(NewFile);
            else SmallWorldFiles.Flip(NewFile, 9000);
            int step = 0;
            // With the world and its log in place, all is as if there had never been an exchange, and what the game does with a damaged log is its own business. Only a copy of the
            // log can still be there, and the game isn't kept from the world until that is gone: after a power cut it wouldn't be either.
            bool allBack = false;
            Exchange.Outcome outcome = default;
            try
            {
                outcome = Exchange.Continue(World, () =>
                {
                    if (step++ != at) return;
                    allBack = HasLog && SmallWorldFiles.Read(World + "-wal").AsSpan().SequenceEqual(log) && !IsStub && !File.Exists(World + ".mikefix-old");
                    if (game) OpenAsTheGame(World);
                    if (!withoutCut) throw new Cut();
                });
                if (step <= at) break;
            }
            catch (Cut)
            {
                outcome = Exchange.Continue(World);
            }
            string where = $"step {at}, game {game}, without a cut {withoutCut}";
            Assert.True(old == Content(World), where + ": the old world isn't back");
            Assert.True(outcome is Exchange.Outcome.PutBack or Exchange.Outcome.Nothing, $"{where}: told {outcome}");
            Assert.True(before != Before.DamagedLog || allBack || IsSomewhere(log), where + ": the old log is gone");
            Assert.Empty(Directory.GetFiles(files.Folder, "*.mikefix-*"));
        }
    }
}

public sealed class SmallWorldExchangeLastMomentTests : SmallWorldExchange
{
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
            Assert.ThrowsAny<IOException>(() => Exchange.Put(World, "before-test"));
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
        // Neither the time nor the size of a file says for sure that it is the same: some disks only know every other second.
        var written = File.GetLastWriteTimeUtc(World + "-wal");
        SmallWorldFiles.Flip(World + "-wal", 5000);
        File.SetLastWriteTimeUtc(World + "-wal", written);
        Assert.NotEqual(made, Exchange.StateOf(World));
        SmallWorldFiles.Flip(World + "-wal", 5000);
        // Only looking is no change.
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
        Assert.Equal(made, Exchange.StateOf(World));
        using (var store = WorldStore.Open(World)) store.SavePlayer("still here", [1]);
        Assert.ThrowsAny<IOException>(() => Exchange.Put(World, "before-test", made: made));
        Assert.Contains("still here", Content(World)!);
        Assert.False(File.Exists(World + Exchange.Note));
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

    /// <summary>With both new and old lost there is nothing to put back. But a backup can still be restored: it doesn't fail forever.</summary>
    [Fact]
    public void With_nothing_to_put_there_it_says_so_once()
    {
        Make(Before.WithLog);
        MakeNew();
        CutWhen(() => IsStub);
        foreach (var file in Directory.GetFiles(files.Folder, "*.mikefix-*").Where(file => !file.EndsWith(Exchange.Note))) File.Delete(file);
        Assert.ThrowsAny<IOException>(() => Exchange.Continue(World));
        MakeNew();
        Exchange.Put(World, "before-test");
        Assert.Contains("only in the new one", Content(World)!);
    }

    /// <summary>There is no world, only its log. That one holds what was saved last.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("deleted")]
    [InlineData("damaged")]
    public void The_log_of_a_missing_world_is_never_lost(string newFile)
    {
        for (int at = 0; ; at++)
        {
            foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
            Make(Before.WithLog);
            MakeNew();
            File.Delete(World);
            byte[] log = SmallWorldFiles.Read(World + "-wal");
            int step = 0;
            bool cut = false;
            try
            {
                Exchange.Put(World, "before-test", () =>
                {
                    if (step++ == at) throw new Cut();
                });
            }
            catch (Cut)
            {
                cut = true;
            }
            if (!cut) break;
            bool begun = File.Exists(World + Exchange.Note);
            if (newFile == "deleted") File.Delete(NewFile);
            if (newFile == "damaged" && File.Exists(NewFile)) SmallWorldFiles.Flip(NewFile, 9000);
            Exchange.Continue(World);
            Assert.True(IsSomewhere(log), $"cut before step {at}: the log is gone");
            Assert.False(File.Exists(World + Exchange.Note));
            Assert.False(IsStub);
        }
    }

    /// <summary>After the cut, before the stub: a tool puts another file in the place of the world, or writes into the file itself.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_a_tool_did_with_the_world_before_the_stub_is_kept(bool another)
    {
        Make(Before.WithoutLog);
        MakeNew();
        byte[] old = SmallWorldFiles.Read(World);
        CutWhen(() => IsReady);
        if (another) File.Delete(World);
        using (var file = File.OpenWrite(World))
        {
            file.SetLength(0);
            file.Write("something of the player"u8);
        }
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.Contains("only in the new one", Content(World)!);
        Assert.True(IsSomewhere("something of the player"u8.ToArray()));
        // Written over by the tool, it is as gone as it would be without us.
        if (another) Assert.True(IsSomewhere(old));
    }

    [Fact]
    public void A_journal_never_lies_beside_the_new_world()
    {
        Make(Before.WithLog);
        MakeNew();
        CutWhen(() => IsStub);
        File.WriteAllText(World + "-journal", "of something else");
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.False(File.Exists(World + "-journal"));
        Assert.True(IsSomewhere("of something else"u8.ToArray()));
    }

    /// <summary>Not being able to ask is not the same as nobody using it.</summary>
    [Fact]
    public void A_world_that_can_not_be_written_stays()
    {
        if (OperatingSystem.IsWindows()) return;
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        foreach (var file in new[] { World, World + "-wal" }) File.SetUnixFileMode(file, UnixFileMode.UserRead);
        Assert.ThrowsAny<IOException>(() => Exchange.Put(World, "before-test"));
        Assert.Equal(old, Content(World));
        Assert.False(File.Exists(World + Exchange.Note));
    }

    [Fact]
    public void Through_a_link_it_is_finished_while_the_real_file_is_missing()
    {
        Make(Before.WithLog);
        MakeNew();
        string link = files.At("link.vcdbs");
        File.CreateSymbolicLink(link, World);
        CutWhen(() => IsStub);
        File.Delete(World);
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(link));
        Assert.Contains("only in the new one", Content(World)!);
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    /// <summary>The name was free when it began.</summary>
    [Fact]
    public void A_name_that_was_taken_since_then_is_left_alone()
    {
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        CutWhen(() => IsStub);
        File.WriteAllText(World + ".before-test-1", "of the player");
        Directory.CreateDirectory(World + ".before-test-2");
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.Equal("of the player", File.ReadAllText(World + ".before-test-1"));
        Assert.Equal(old, Content(World + ".before-test-3"));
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
            Assert.ThrowsAny<IOException>(() => Exchange.Continue(World));
            Assert.ThrowsAny<IOException>(() => Exchange.Put(World, "before-test"));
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

/// <summary>What others do in between the steps of an exchange.</summary>
public sealed class SmallWorldExchangeMeanwhileTests : SmallWorldExchange
{
    static readonly byte[] theirs = SmallWorldFiles.Bytes(77, 9000);

    void Clear()
    {
        foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
    }

    /// <summary>The game starts, one player joins, and it ends as it should.</summary>
    void Play()
    {
        using var store = WorldStore.Open(World);
        store.SavePlayer("played", [7]);
        store.Close();
    }

    [Fact]
    public void Another_log_beside_the_stub_is_kept()
    {
        Make(Before.WithLog);
        MakeNew();
        CutWhen(() => IsStub && HasLog);
        File.WriteAllBytes(World + "-wal", theirs);
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.True(IsSomewhere(theirs));
        Assert.False(HasLog);
    }

    /// <summary>Each opens the file of the one before in the moment when that one deletes it.</summary>
    [Fact]
    public void However_many_come_at_once_only_one_is_at_work()
    {
        Make(Before.WithoutLog);
        int inside = 0, most = 0, times = 0;
        long end = Environment.TickCount64 + 2000;
        var threads = Enumerable.Range(0, 24).Select(_ => new System.Threading.Thread(() =>
        {
            while (Environment.TickCount64 < end)
            {
                try
                {
                    using var alone = Exchange.Alone(World);
                    int now = System.Threading.Interlocked.Increment(ref inside);
                    if (now > 1) System.Threading.Interlocked.Exchange(ref most, now);
                    System.Threading.Interlocked.Increment(ref times);
                    System.Threading.Thread.Yield();
                    System.Threading.Interlocked.Decrement(ref inside);
                }
                catch (IOException) { }
            }
        })).ToList();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        Assert.True(times > 100, $"only {times} times");
        Assert.True(most == 0, $"{most} at once");
        Assert.False(File.Exists(World + ".mikefix-lock"));
    }

    /// <summary>The one before has deleted its file while it was being opened here, and the next one has made a new one.</summary>
    [Fact]
    public void A_lock_on_a_file_without_a_name_counts_for_nothing()
    {
        if (OperatingSystem.IsWindows()) return;
        string name = files.At("lock");
        using var first = new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.True(Exchange.HasName(first, name));
        File.Delete(name);
        Assert.False(Exchange.HasName(first, name));
        using var second = new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.False(Exchange.HasName(first, name));
        Assert.True(Exchange.HasName(second, name));
    }

    /// <summary>All is back but the log. In that moment someone plays: the old log would then lie beside a newer world.</summary>
    [Fact]
    public void A_log_is_never_put_beside_a_world_that_was_used_since()
    {
        for (int at = 0; ; at++)
        {
            Clear();
            Make(Before.WithLog);
            MakeNew();
            CutWhen(() => IsStub && !HasLog);
            File.Delete(NewFile);
            Assert.Throws<Cut>(() => Exchange.Continue(World, () =>
            {
                if (!IsStub && HasLog) throw new Cut();
            }));
            File.Delete(World + "-wal");
            int step = 0;
            bool played = false;
            try
            {
                Exchange.Continue(World, () =>
                {
                    if (step++ != at) return;
                    try
                    {
                        Play();
                        played = true;
                    }
                    catch (Exception e) when (e is SqliteException or IOException or WorldRefusedException or WorldDamagedException) { }
                });
            }
            catch (IOException) { }
            if (step <= at) break;
            Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
            Assert.True(!played || Content(World)!.Contains("played"), $"played before step {at}");
        }
    }

    /// <summary>The old world is back, and only the copies are left to delete. The power goes off, and then someone plays.</summary>
    [Theory]
    [InlineData(Before.WithLog)]
    [InlineData(Before.DamagedLog)]
    public void Once_the_old_world_is_back_only_copies_are_deleted(Before before)
    {
        int cuts = 0;
        for (int at = 0; ; at++)
        {
            Clear();
            Make(before);
            MakeNew();
            byte[] log = SmallWorldFiles.Read(World + "-wal");
            CutWhen(() => IsStub && !HasLog);
            File.Delete(NewFile);
            int step = 0;
            try
            {
                Exchange.Continue(World, () =>
                {
                    if (!IsStub && HasLog && SmallWorldFiles.Read(World + "-wal").AsSpan().SequenceEqual(log) && step++ == at) throw new Cut();
                });
                break;
            }
            catch (Cut) { }
            cuts++;
            if (before == Before.WithLog) Play();
            else File.AppendAllText(World + "-wal", "changed");
            string now = Convert.ToHexString(SmallWorldFiles.Read(World));
            Exchange.Continue(World);
            Assert.Equal(now, Convert.ToHexString(SmallWorldFiles.Read(World)));
            // No log without its world, and nothing that would stand in the way of the next exchange.
            Assert.All(Directory.GetFiles(files.Folder, "*-wal").Where(file => !file.Contains(".unknown-")), file => Assert.True(File.Exists(file[..^4]), $"cut {at}: {file}"));
            MakeNew();
            Exchange.Put(World, "before-test");
        }
        Assert.True(cuts > 2, $"only {cuts} cuts");
    }

    /// <summary>The only copy of the old world was damaged on the disk. It is put back with its log all the same, and both stay together.</summary>
    [Fact]
    public void A_damaged_old_world_comes_back_with_its_log()
    {
        for (int at = 0; ; at++)
        {
            Clear();
            Make(Before.WithLog);
            MakeNew();
            CutWhen(() => IsStub && !HasLog);
            File.Delete(NewFile);
            for (long i = 4096 + 2000; i < new FileInfo(World + ".mikefix-old").Length; i += 4096) SmallWorldFiles.Flip(World + ".mikefix-old", i);
            byte[] old = SmallWorldFiles.Read(World + ".mikefix-old"), log = SmallWorldFiles.Read(World + ".mikefix-old-wal");
            int step = 0;
            bool cut = false;
            try
            {
                Exchange.Continue(World, () =>
                {
                    if (step++ == at) throw new Cut();
                });
            }
            catch (Cut)
            {
                cut = true;
                Exchange.Continue(World);
            }
            Assert.True(SmallWorldFiles.Read(World).AsSpan().SequenceEqual(old), $"cut {at}: another world");
            Assert.True(HasLog && SmallWorldFiles.Read(World + "-wal").AsSpan().SequenceEqual(log), $"cut {at}: the log isn't there");
            if (!cut) break;
        }
    }

    /// <summary>There was no world, and the game makes one while the new one is on its way.</summary>
    [Fact]
    public void A_world_that_appears_meanwhile_is_kept()
    {
        for (int at = 0; ; at++)
        {
            Clear();
            MakeNew();
            int step = 0;
            bool made = false;
            try
            {
                Exchange.Put(World, "before-test", () =>
                {
                    if (step++ != at || File.Exists(World)) return;
                    File.WriteAllBytes(World, theirs);
                    made = true;
                });
            }
            catch (IOException) { }
            if (step <= at) break;
            Assert.True(!made || IsSomewhere(theirs), $"made before step {at}");
        }
    }

    [Fact]
    public void It_says_where_the_old_world_is_and_that_a_changed_one_stays()
    {
        string Told()
        {
            var output = new StringWriter();
            new MikeFix.SmallWorlds.Outside.Commands(TextReader.Null, output, false).Finish(World);
            return output.ToString();
        }
        Make(Before.WithLog);
        MakeNew();
        CutWhen(() => IsReady);
        Play();
        string text = Told();
        Assert.Contains("changed", text);
        // It was never out of its place, so there is no old one beside it.
        Assert.DoesNotContain(".before-test-1", text);
        Assert.False(File.Exists(World + ".before-test-1"));

        Clear();
        Make(Before.WithLog);
        MakeNew();
        CutWhen(() => IsStub);
        Assert.Contains(".before-test-1", Told());

        Clear();
        MakeNew();
        CutWhen(() => IsStub);
        Assert.DoesNotContain("old", Told());
    }

    /// <summary>Only the log is missing. The world without it is an older one, and nobody may get to open that.</summary>
    [Fact]
    public void While_the_log_comes_back_there_is_no_world_that_could_be_opened()
    {
        Make(Before.WithLog);
        MakeNew();
        string old = Content(World)!;
        CutWhen(() => IsStub && !HasLog);
        File.Delete(NewFile);
        Assert.Throws<Cut>(() => Exchange.Continue(World, () =>
        {
            if (!IsStub && HasLog) throw new Cut();
        }));
        File.Delete(World + "-wal");
        bool stub = false;
        Assert.Equal(Exchange.Outcome.PutBack, Exchange.Continue(World, () => stub |= IsStub));
        Assert.True(stub);
        Assert.Equal(old, Content(World));
    }

    /// <summary>Another file gets the name that was free, in the last moment.</summary>
    [Fact]
    public void The_name_that_is_told_is_the_one_of_the_old_world()
    {
        Make(Before.WithoutLog);
        MakeNew();
        string old = Content(World)!;
        string name = Exchange.Put(World, "before-test", () =>
        {
            if (IsStub && !File.Exists(World + ".before-test-1")) File.WriteAllText(World + ".before-test-1", "of the player");
        });
        Assert.Equal(World + ".before-test-2", name);
        Assert.Equal(old, Content(name));
    }

    /// <summary>The disk turns read-only, or somebody changes the rights, while the world is open.</summary>
    [Fact]
    public void A_lock_that_can_not_be_deleted_is_let_go_of()
    {
        if (OperatingSystem.IsWindows()) return;
        Make(Before.WithoutLog);
        var mode = File.GetUnixFileMode(files.Folder);
        var alone = Exchange.Alone(World);
        try
        {
            File.SetUnixFileMode(files.Folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            alone.Dispose();
        }
        finally { File.SetUnixFileMode(files.Folder, mode); }
        Exchange.Alone(World).Dispose();
        Assert.False(File.Exists(World + ".mikefix-lock"));
    }

    /// <summary>Only the owner of a file may set its time, but whoever may write to it can change its length.</summary>
    [Fact]
    public void Without_the_right_to_set_the_time_the_length_tells()
    {
        // There, a file that is open keeps its name, and the lock is one that nobody else can open at all.
        if (OperatingSystem.IsWindows()) return;
        string name = files.At("lock");
        using var first = new FileStream(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.True(Exchange.HasNameByLength(first, name));
        Assert.Equal(0, new FileInfo(name).Length);
        File.Delete(name);
        Assert.False(Exchange.HasNameByLength(first, name));
        File.WriteAllText(name, "");
        Assert.False(Exchange.HasNameByLength(first, name));
    }

    /// <summary>The game only says "possibly corrupted" for a stub, and loads no mod that could say more.</summary>
    [Fact]
    public void A_note_lies_beside_the_stub()
    {
        Make(Before.WithLog);
        MakeNew();
        WayIn.HowToStart = "/data/MikeFix/worlds.sh";
        string note = files.At("my world - NOT FINISHED, please read.txt");
        Assert.Equal(note, Exchange.NoteOf(World));
        CutWhen(() => IsStub);
        string text = File.ReadAllText(note);
        Assert.Contains("my world", text);
        Assert.Contains("/data/MikeFix/worlds.sh", text);
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.False(File.Exists(note));
    }

    /// <summary>At no moment is the stub there without the note.</summary>
    [Fact]
    public void As_long_as_the_stub_is_there_the_note_is()
    {
        Make(Before.WithLog);
        MakeNew();
        int seen = 0;
        Exchange.Put(World, "before-test", () =>
        {
            if (!IsStub) return;
            seen++;
            Assert.True(File.Exists(Exchange.NoteOf(World)));
        });
        Assert.True(seen > 1);
        Assert.False(File.Exists(Exchange.NoteOf(World)));
    }

    [Fact]
    public void A_note_that_cannot_be_written_stops_nothing()
    {
        Make(Before.WithLog);
        MakeNew();
        Directory.CreateDirectory(Exchange.NoteOf(World));
        Exchange.Put(World, "before-test");
        Assert.Contains("only in the new one", Content(World)!);
        Assert.True(Directory.Exists(Exchange.NoteOf(World)));
    }
}
