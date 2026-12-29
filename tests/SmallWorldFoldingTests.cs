using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

public sealed class SmallWorldFoldingTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    public void Dispose() => files.Dispose();

    static byte[] Bytes(int seed, int length = 100) => SmallWorldFiles.Bytes(seed, length);

    [Fact]
    public void After_closing_there_is_one_file_without_a_log()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
            Assert.True(store.LogSize > 0);
            Assert.True(store.Close());
            Assert.True(store.Close());
        }
        Assert.Equal([world], Directory.GetFiles(files.Folder));
        Assert.Equal([1, 1], SmallWorldFiles.Read(world)[18..20]);
        using var again = WorldStore.Open(world);
        Assert.Equal(Bytes(1), again.Read(RecordKind.Chunk, 1));
    }

    [Fact]
    public void Dropping_the_store_keeps_the_log_and_everything_in_it()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world)) store.Close();
        byte[] before;
        using (var store = WorldStore.Open(world))
        {
            before = SmallWorldFiles.Read(world);
            store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
        }
        Assert.Equal(before, SmallWorldFiles.Read(world));
        using (var store = WorldStore.Open(world)) Assert.Equal(Bytes(1), store.Read(RecordKind.Chunk, 1));
    }

    [Fact]
    public void Folding_empties_the_log()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            store.Save(RecordKind.Chunk, [(1, Bytes(1, 1_000_000))]);
            Assert.True(store.Fold());
            Assert.Equal(0, store.LogSize);
            Assert.True(store.Fold());
            store.Save(RecordKind.Chunk, [(2, Bytes(2))]);
            Assert.Equal(Bytes(1, 1_000_000), store.Read(RecordKind.Chunk, 1));
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void Saves_go_on_while_folding()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            for (int i = 0; i < 100; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 1_000_000))]);
            Assert.True(store.LogSize > WorldStore.FoldAbove);
            bool folding = true;
            int saved = 0;
            var longest = TimeSpan.Zero;
            var saving = new Thread(() =>
            {
                while (Volatile.Read(ref folding))
                {
                    var time = Stopwatch.StartNew();
                    store.Save(RecordKind.MapChunk, [(1, Bytes(++saved))]);
                    if (time.Elapsed > longest) longest = time.Elapsed;
                }
            });
            saving.Start();
            bool folded = store.Fold();
            Volatile.Write(ref folding, false);
            saving.Join();
            Assert.True(folded);
            Assert.Equal(Trouble.None, store.State);
            Assert.True(saved > 1);
            Assert.InRange(longest.TotalSeconds, 0, 5);
            Assert.Equal(Bytes(saved), store.Read(RecordKind.MapChunk, 1));
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void Folding_steps_back_for_a_reader_and_works_later()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "begin");
            SmallWorldFiles.Run(other, "select count(*) from mf_chunk");
            store.Save(RecordKind.Chunk, [(1, Bytes(2))]);
            Assert.False(store.Fold());
            Assert.Equal(Trouble.None, store.State);
        }
        Assert.True(store.Fold());
        Assert.Equal(0, store.LogSize);
    }

    [Fact]
    public void After_damage_nothing_is_folded_not_even_at_the_end()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world)) store.Close();
        byte[] before = [];
        using (var store = WorldStore.Open(world))
        {
            before = SmallWorldFiles.Read(world);
            using (var other = WorldCheck.Open(world, Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
            Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, 0));
            store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
            Assert.False(store.Fold());
            Assert.False(store.Close());
        }
        Assert.Equal(before, SmallWorldFiles.Read(world));
        using var after = SmallWorldFiles.Connect(world);
        Assert.Equal(Bytes(1), SmallWorldFiles.Run(after, "select data from mf_chunk where position=1"));
    }

    [Fact]
    public void Closing_writes_what_still_waits()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            var other = SmallWorldFiles.Connect(world);
            SmallWorldFiles.Run(other, "begin immediate");
            store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
            store.SavePlayer("player1", Bytes(2));
            Assert.Equal(2, store.Unsaved);
            Assert.False(store.Fold());
            var release = new Thread(() =>
            {
                Thread.Sleep(2500);
                other.Dispose();
            });
            release.Start();
            Assert.True(store.Close());
            release.Join();
            Assert.Equal(0, store.Unsaved);
        }
        using var again = WorldStore.Open(world);
        Assert.Equal(Bytes(1), again.Read(RecordKind.Chunk, 1));
        Assert.Equal(Bytes(2), again.Player("player1"));
    }

    [Fact]
    public void Closing_says_what_could_not_be_saved()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        using var other = SmallWorldFiles.Connect(world);
        SmallWorldFiles.Run(other, "begin immediate");
        store.SavePlayer("player1", Bytes(2));
        Assert.False(store.Close(TimeSpan.FromSeconds(1)));
        Assert.Equal(1, store.Unsaved);
    }

    [Fact]
    public void A_save_after_closing_throws_and_none_before_is_lost()
    {
        string world = files.Make("world");
        var last = new int[8];
        var errors = new List<Exception>();
        using (var store = WorldStore.Open(world))
        {
            var threads = Enumerable.Range(0, 8).Select(t => new Thread(() =>
            {
                try
                {
                    for (int i = 1;; i++)
                    {
                        store.Save(RecordKind.Chunk, [(t, Bytes(t * 100_000 + i))]);
                        last[t] = i;
                    }
                }
                catch (ObjectDisposedException) { }
                catch (Exception e) { lock (errors) errors.Add(e); }
            })).ToList();
            threads.ForEach(thread => thread.Start());
            // On a busy computer, a thread may wait longer than that for its first turn.
            Assert.True(SpinWait.SpinUntil(() => Enumerable.Range(0, 8).All(t => Volatile.Read(ref last[t]) > 0) || errors.Count > 0, 30_000));
            Thread.Sleep(300);
            Assert.True(store.Close());
            threads.ForEach(thread => thread.Join());
        }
        Assert.Empty(errors);
        using var again = WorldStore.Open(world);
        for (int t = 0; t < 8; t++)
        {
            Assert.True(last[t] > 0);
            Assert.Equal(Bytes(t * 100_000 + last[t]), again.Read(RecordKind.Chunk, t));
        }
    }

    [Fact]
    public void A_copy_made_while_saving_is_sound()
    {
        string world = files.Make("world"), copy = files.At("copy");
        using (var store = WorldStore.Open(world))
        {
            for (int i = 0; i < 20; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 1_000_000))]);
            store.SavePlayer("player1", Bytes(7));
            bool copying = true;
            int saved = 0;
            var saving = new Thread(() =>
            {
                while (Volatile.Read(ref copying)) store.Save(RecordKind.MapChunk, [(1, Bytes(++saved)), (2, Bytes(saved))]);
            });
            saving.Start();
            store.CopyTo(copy);
            Volatile.Write(ref copying, false);
            saving.Join();
            Assert.True(saved > 1);
            Assert.True(store.Fold());
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(copy).Verdict);
        Assert.False(File.Exists(copy + SafeFiles.Unfinished));
        using var opened = WorldStore.Open(copy);
        Assert.Equal(Bytes(19, 1_000_000), opened.Read(RecordKind.Chunk, 19));
        Assert.Equal(Bytes(7), opened.Player("player1"));
        Assert.Equal(opened.Read(RecordKind.MapChunk, 1), opened.Read(RecordKind.MapChunk, 2));
    }

    [Fact]
    public void A_copy_that_fails_leaves_the_older_one()
    {
        string world = files.Make("world"), copy = files.At("copy");
        using var store = WorldStore.Open(world);
        store.CopyTo(copy);
        byte[] before = SmallWorldFiles.Read(copy);

        Assert.ThrowsAny<IOException>(() => store.CopyTo(files.At("missing/copy")));
        Assert.ThrowsAny<IOException>(() => store.CopyTo(world));
        // Damage nobody has read yet.
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Assert.Throws<WorldDamagedException>(() => store.CopyTo(copy));
        Assert.Equal(before, SmallWorldFiles.Read(copy));
        Assert.Empty(Directory.GetFiles(files.Folder, "*" + SafeFiles.Unfinished + "*"));
    }

    /// <summary>SQLite would take the log for one of the new copy, and mix them.</summary>
    [Fact]
    public void A_copy_does_not_go_beside_a_log_of_another()
    {
        string world = files.Make("world"), copy = files.At("copy");
        using var store = WorldStore.Open(world);
        File.WriteAllText(copy + "-wal", "something");
        Assert.ThrowsAny<IOException>(() => store.CopyTo(copy));
        Assert.False(File.Exists(copy));
        Assert.Equal("something", File.ReadAllText(copy + "-wal"));
    }

    [Fact]
    public void A_world_is_not_copied_onto_itself_by_another_name()
    {
        string folder = Path.Combine(files.Folder, "real"), link = Path.Combine(files.Folder, "link");
        Directory.CreateDirectory(folder);
        Directory.CreateSymbolicLink(link, folder);
        string world = Path.Combine(folder, "world");
        using (var store = WorldStore.CreateNew(world))
        {
            store.SavePlayer("a", Bytes(1));
            Assert.True(store.Fold());
            Assert.Throws<IOException>(() => store.CopyTo(Path.Combine(link, "world")));
            store.SavePlayer("a", Bytes(2));
            Assert.Equal(["world", "world-shm", "world-wal", "world.mikefix-lock"], Directory.GetFiles(folder).Select(Path.GetFileName).Order());
        }
        using (var store = WorldStore.Open(world)) Assert.Equal(Bytes(2), store.Player("a"));
    }

    /// <summary>Whoever listens may close the world or wait for someone who does.</summary>
    [Fact]
    public void Nothing_is_held_while_a_change_is_told()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        bool? free = null;
        var told = Trouble.None;
        store.Changed += (trouble, _) => told = trouble;
        store.Changed += (_, _) => free = System.Threading.Tasks.Task.Run(() => store.Close(TimeSpan.Zero)).Wait(5000);
        Assert.True(store.Fold());
        store.SavePlayer("a", Bytes(1));
        // Without its beginning the file is no database any more, which folding finds out.
        using (var file = File.Open(world, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) file.Write(new byte[100]);
        Assert.False(store.Fold());
        Assert.Equal(Trouble.Stopped, told);
        Assert.True(free);
    }

    /// <summary>Whoever listens must not turn a save that is safe into one that failed, nor keep the next news from being told.</summary>
    [Fact]
    public void A_listener_that_throws_changes_nothing()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        var told = new List<Trouble>();
        store.Changed += (trouble, _) =>
        {
            told.Add(trouble);
            throw new InvalidOperationException("from the listener");
        };
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "begin immediate");
            store.SaveGameData(Bytes(1));
        }
        store.Retry();
        Assert.Equal([Trouble.Waiting, Trouble.None], told);
        Assert.True(store.Close());
    }

    /// <summary>A copy of a large world takes minutes, and whoever closes the game may not wait that long.</summary>
    [Fact]
    public void Closing_during_a_copy_first_writes_what_waits()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "begin immediate");
            store.SaveGameData(Bytes(1));
        }
        Assert.Equal(1, store.Unsaved);
        object folding = typeof(WorldStore).GetField("folding", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(store)!;
        var closing = new Thread(() => store.Close());
        lock (folding)
        {
            closing.Start();
            Assert.True(SpinWait.SpinUntil(() => store.Unsaved == 0, 5000));
        }
        closing.Join();
        using var after = SmallWorldFiles.Connect(world);
        Assert.Equal(Bytes(1), SmallWorldFiles.Run(after, "select data from gamedata"));
    }

    [Theory]
    [InlineData("-wal")]
    [InlineData("-shm")]
    [InlineData("-journal")]
    public void A_copy_never_takes_the_name_of_a_file_beside_a_world(string end)
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            store.SaveGameData(Bytes(1));
            Assert.Throws<IOException>(() => store.CopyTo(world + end));
        }
        using var again = WorldStore.Open(world);
        Assert.Equal(Bytes(1), again.GameData());
    }

    [Fact]
    public void Other_capitals_are_another_file_where_the_system_says_so()
    {
        File.WriteAllText(files.At("probe"), "");
        if (File.Exists(files.At("PROBE"))) return;
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        store.CopyTo(files.At("World"));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(files.At("World")).Verdict);
    }

    /// <summary>A copy reads everything, so it may be the first to come across damage. Folding would then change the only older state.</summary>
    [Fact]
    public void Damage_that_a_copy_comes_across_stops_folding()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Assert.Throws<WorldDamagedException>(() => store.CopyTo(files.At("copy")));
        Assert.Equal(Trouble.Damaged, store.State);
        Assert.False(store.Fold());
    }

    [Fact]
    public void A_closed_store_does_not_check()
    {
        var store = WorldStore.Open(files.Make("world"));
        store.Close();
        Assert.Throws<ObjectDisposedException>(() => store.Check());
    }

    [Fact]
    public void A_new_world_knows_its_full_path()
    {
        string near = Path.GetRelativePath(Environment.CurrentDirectory, files.At("new"));
        using var store = WorldStore.CreateNew(near);
        Assert.Equal(files.At("new"), store.Path);
    }

    /// <summary>
    /// With a reader of an older state, only a part of the log can be folded, and SQLite counts that part as done without flushing it. If flushing then fails,
    /// the disk may have forgotten all of it, so it has to be written again before the log is emptied.
    /// </summary>
    [Fact]
    public void What_a_failed_flush_of_the_world_forgot_is_folded_again()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            var before = SmallWorldFiles.Read(world);
            for (int i = 0; i < 20; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 20_000))]);
            int failed = 0;
            store.FlushingWorld = () =>
            {
                failed++;
                // As after a power cut: nothing that wasn't flushed is there.
                using var file = new FileStream(world, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.Write(before);
                throw new IOException("a broken disk");
            };
            using (var reader = WorldCheck.Open(world, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, 1))
            {
                using var older = reader.BeginTransaction(deferred: true);
                using (var read = reader.CreateCommand())
                {
                    read.Transaction = older;
                    read.CommandText = "select total from mf_state";
                    read.ExecuteScalar();
                }
                store.Save(RecordKind.Chunk, [(100, Bytes(100))]);
                Assert.False(store.Fold());
            }
            Assert.True(failed > 0);
            Assert.Equal(Trouble.None, store.State);
            store.FlushingWorld = null;
            Assert.True(store.Fold());
            Assert.Equal(0, store.LogSize);
            for (int i = 0; i < 20; i++) Assert.Equal(Bytes(i, 20_000), store.Read(RecordKind.Chunk, i));
            Assert.True(store.Close());
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        using var again = WorldStore.Open(world);
        Assert.Equal(Bytes(19, 20_000), again.Read(RecordKind.Chunk, 19));
        Assert.Equal(Bytes(100), again.Read(RecordKind.Chunk, 100));
    }

    /// <summary>A world with 20 chunks in its log, of which a part was folded and then forgotten by the disk.</summary>
    static void ForgetAPart(WorldStore store, string world, Action error)
    {
        var before = SmallWorldFiles.Read(world);
        for (int i = 0; i < 20; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 20_000))]);
        store.FlushingWorld = () =>
        {
            using (var file = new FileStream(world, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) file.Write(before);
            error();
        };
        using (var reader = WorldCheck.Open(world, Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, 1))
        {
            using var older = reader.BeginTransaction(deferred: true);
            using (var read = reader.CreateCommand())
            {
                read.Transaction = older;
                read.CommandText = "select total from mf_state";
                read.ExecuteScalar();
            }
            store.Save(RecordKind.Chunk, [(100, Bytes(100))]);
            try { Assert.False(store.Fold()); }
            catch (OutOfMemoryException) { }
        }
        store.FlushingWorld = null;
    }

    [Fact]
    public void Folding_begins_anew_whatever_went_wrong_in_the_middle()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            ForgetAPart(store, world, () => throw new OutOfMemoryException());
            Assert.True(store.Fold());
            Assert.False(store.NeverFolds);
            Assert.True(store.Close());
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        using var again = WorldStore.Open(world);
        Assert.Equal(Bytes(19, 20_000), again.Read(RecordKind.Chunk, 19));
    }

    /// <summary>If SQLite can't be told to fold it all again, only the log has everything. Then it has to stay, also at the end.</summary>
    [Fact]
    public void If_folding_can_not_begin_anew_the_log_stays()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            store.Forgetting = () => false;
            ForgetAPart(store, world, () => throw new IOException("a broken disk"));
            Assert.True(store.NeverFolds);
            Assert.False(store.Fold());
            Assert.True(store.LogSize > 0);
            Assert.Equal(Trouble.None, store.State);
            store.Save(RecordKind.Chunk, [(101, Bytes(101))]);
            // A disk that makes errors may say that there is no log. Only with an open file on Linux and macOS can that be shown.
            if (!OperatingSystem.IsWindows()) File.Move(world + "-wal", world + "-away");
            Assert.False(store.Close());
            if (!OperatingSystem.IsWindows()) File.Move(world + "-away", world + "-wal");
        }
        using var again = WorldStore.Open(world);
        for (int i = 0; i < 20; i++) Assert.Equal(Bytes(i, 20_000), again.Read(RecordKind.Chunk, i));
        Assert.Equal(Bytes(101), again.Read(RecordKind.Chunk, 101));
        Assert.False(again.NeverFolds);
        Assert.True(again.Fold());
    }

    const int Header = 32, Page = 4096 + 24;

    /// <summary>A world with a log of two or three saves, let go without folding. Gives the number of pages in the log after each.</summary>
    int[] WithLog(string world, int saves)
    {
        var ends = new int[saves];
        using var store = WorldStore.Open(world);
        for (int i = 0; i < saves; i++)
        {
            store.Save(RecordKind.Chunk, [(i, Bytes(i, 30_000))]);
            ends[i] = (int)((store.LogSize - Header) / Page);
        }
        return ends;
    }

    /// <summary>A save failed before its end, and the next one, over it, broke off within the head of its last page. Behind that lies the rest of the first.</summary>
    [Fact]
    public void The_rest_of_a_failed_save_behind_a_torn_one_is_not_taken_for_a_save()
    {
        string world = files.Make("world");
        var ends = WithLog(world, 2);
        var log = SmallWorldFiles.Read(world + "-wal")[..(Header + (ends[1] - 1) * Page)];
        // The size of the world, which only the last page of a save has.
        log[Header + (ends[0] + 2) * Page + 7] = 99;
        File.WriteAllBytes(world + "-wal", log);
        using var store = WorldStore.Open(world);
        Assert.Equal(Bytes(0, 30_000), store.Read(RecordKind.Chunk, 0));
        Assert.Null(store.Read(RecordKind.Chunk, 1));
    }

    [Fact]
    public void A_save_after_damage_is_noticed_even_if_its_own_end_is_damaged_too()
    {
        string world = files.Make("world");
        var ends = WithLog(world, 3);
        var log = SmallWorldFiles.Read(world + "-wal");
        log[Header + ends[0] * Page + 500] ^= 1;
        log[Header + (ends[2] - 1) * Page + 500] ^= 1;
        File.WriteAllBytes(world + "-wal", log);
        Assert.Equal(Verdict.DamagedLog, Assert.Throws<WorldRefusedException>(() => WorldStore.Open(world)).Result.Verdict);
    }
}
