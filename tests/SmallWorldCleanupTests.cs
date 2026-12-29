using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using MikeFix.SmallWorlds;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

/// <summary>/smallworld cleanup is the only thing in the mod that deletes a world. So it has to be the right one, and only while the one in use is sound.</summary>
public sealed class SmallWorldCleanupTests : IDisposable
{
    const string Id = "3f0c9a52-id-of-this-world";
    static readonly Result sound = new(Verdict.Sound, []);

    readonly SmallWorldFiles files = new();
    readonly List<string> told = [];
    int checks;

    public void Dispose() => files.Dispose();

    string World => files.At("world.vcdbs");

    /// <summary>With the game data that the game itself keeps in a world, as far as it matters here.</summary>
    string MakeOld(string end, string id = Id, int size = 1 << 20)
    {
        string file = World + end;
        using var old = SmallWorldFiles.Connect(file);
        SmallWorldFiles.Run(old, "create table gamedata(savegameid integer primary key, data blob)");
        SmallWorldFiles.Run(old, "insert into gamedata values(1,$1)", Bytes());
        return file;

        byte[] Bytes()
        {
            var game = new MikeFix.SmallWorlds.Packed.ByteWriter();
            foreach (var part in new[] { [1, 2, 3], Encoding.UTF8.GetBytes(id), new byte[size] })
            {
                game.U8(18);
                game.Varint((ulong)part.Length);
                game.Raw(part);
            }
            return game.Span.ToArray();
        }
    }

    OldWorlds Olds(Func<Result>? check = null, string id = Id) => new(World, id, () =>
    {
        Interlocked.Increment(ref checks);
        return check?.Invoke() ?? sound;
    });

    /// <summary>What is said at once, and what is said when it is done.</summary>
    string Confirmed(OldWorlds olds)
    {
        olds.Cleanup("confirm", told.Add);
        olds.Running.Wait();
        return Assert.Single(told);
    }

    string[] Names() => [.. Directory.GetFiles(files.Folder).Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal)];

    [Fact]
    public void Without_confirm_it_only_tells_what_is_there()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1", size: 3 << 20);
        MakeOld(".small-2");
        var before = Names();
        string text = Olds().Cleanup(null, told.Add);
        foreach (string word in new[] { "world.vcdbs.before-mikefix-1", "world.vcdbs.small-2", "3.0 MB", "1.0 MB", "/smallworld cleanup confirm" }) Assert.Contains(word, text);
        Assert.Equal(before, Names());
        Assert.Equal(0, checks);
        Assert.Empty(told);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("confirm")]
    public void With_nothing_kept_there_is_nothing_to_do(string? word)
    {
        File.WriteAllBytes(World, [1]);
        var olds = Olds();
        Assert.Contains("Nothing", olds.Cleanup(word, told.Add));
        olds.Running.Wait();
        Assert.Equal(0, checks);
        Assert.Empty(told);
    }

    [Fact]
    public void It_deletes_the_old_worlds_with_what_belongs_to_them_and_nothing_else()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1");
        MakeOld(".small-12");
        string[] others = ["-wal", ".mikefix-reserve", ".before-restore-1", ".damaged-1", ".before-mikefix-", ".before-mikefix-1.bak", ".before-mikefix-1x", ".small-", ".SMALL-3", "-copy"];
        foreach (string end in others) File.WriteAllBytes(World + end, [1]);
        File.WriteAllBytes(files.At("other.vcdbs.small-1"), [1]);
        File.WriteAllBytes(files.At("my world.vcdbs.before-mikefix-1"), [1]);
        Directory.CreateDirectory(World + ".small-7");
        var stay = Names().Except(["world.vcdbs.before-mikefix-1", "world.vcdbs.small-12"]).ToArray();
        foreach (string end in new[] { "-wal", "-shm" }) File.WriteAllBytes(World + ".before-mikefix-1" + end, new byte[1 << 20]);

        string text = Confirmed(Olds());
        Assert.Equal(stay, Names());
        Assert.True(Directory.Exists(World + ".small-7"));
        Assert.Equal(1, checks);
        foreach (string word in new[] { "world.vcdbs.before-mikefix-1", "world.vcdbs.small-12", "MB", "sound" }) Assert.Contains(word, text);
    }

    [Fact]
    public void As_long_as_the_world_is_not_proven_sound_nothing_is_deleted()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1");
        var before = Names();
        foreach (var verdict in Enum.GetValues<Verdict>().Where(verdict => verdict != Verdict.Sound))
        {
            told.Clear();
            string text = Confirmed(Olds(() => new(verdict, ["mf_column 5 is damaged"])));
            Assert.Contains("Nothing was deleted", text);
            Assert.Equal(before, Names());
        }
        told.Clear();
        Assert.Contains("Nothing was deleted", Confirmed(Olds(() => throw new InvalidOperationException("odd"))));
        Assert.Equal(before, Names());
    }

    /// <summary>Somebody deletes a world and makes another one with the same name. The old copy is all that is left of the first.</summary>
    [Fact]
    public void An_old_world_of_another_world_with_the_same_name_stays()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1", id: "ffffffff-id-of-another-one");
        MakeOld(".before-mikefix-2");
        string text = Olds().Cleanup(null, told.Add);
        Assert.Contains("world.vcdbs.before-mikefix-1 is not of this world", text);
        text = Confirmed(Olds());
        Assert.True(File.Exists(World + ".before-mikefix-1"));
        Assert.False(File.Exists(World + ".before-mikefix-2"));
        Assert.DoesNotContain("before-mikefix-1", text);

        told.Clear();
        var olds = Olds();
        text = olds.Cleanup("confirm", told.Add);
        olds.Running.Wait();
        Assert.Contains("Nothing", text);
        Assert.Contains("world.vcdbs.before-mikefix-1 is not of this world", text);
        Assert.Empty(told);
        Assert.True(File.Exists(World + ".before-mikefix-1"));
    }

    [Fact]
    public void An_old_world_nobody_can_read_stays()
    {
        File.WriteAllBytes(World, [1]);
        File.WriteAllBytes(World + ".before-mikefix-1", SmallWorldFiles.Bytes(1, 5000));
        File.WriteAllBytes(World + ".before-mikefix-2", []);
        string text = Olds().Cleanup("confirm", told.Add);
        Assert.Contains("can't be read", text);
        Assert.Equal(["world.vcdbs", "world.vcdbs.before-mikefix-1", "world.vcdbs.before-mikefix-2"], Names());
    }

    /// <summary>Without its number, no world can be told from another.</summary>
    [Fact]
    public void A_world_without_a_number_keeps_everything()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1");
        var olds = Olds(id: "");
        olds.Cleanup("confirm", told.Add);
        olds.Running.Wait();
        Assert.True(File.Exists(World + ".before-mikefix-1"));
        Assert.Equal(0, checks);
    }

    [Fact]
    public void Looking_at_an_old_world_leaves_no_files_beside_it()
    {
        File.WriteAllBytes(World, [1]);
        string old = MakeOld(".before-mikefix-1");
        using (var connection = SmallWorldFiles.Connect(old)) SmallWorldFiles.Run(connection, "pragma journal_mode=wal");
        var before = Names();
        Olds().Cleanup(null, told.Add);
        Assert.Equal(before, Names());
    }

    [Fact]
    public void Asked_twice_it_checks_once_and_what_comes_meanwhile_stays()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1");
        using var go = new ManualResetEventSlim();
        var olds = Olds(() =>
        {
            go.Wait();
            return sound;
        });
        Assert.Contains("check", olds.Cleanup("confirm", told.Add));
        Assert.Contains("already", olds.Cleanup("confirm", told.Add));
        MakeOld(".before-mikefix-2");
        go.Set();
        olds.Running.Wait();
        Assert.Single(told);
        Assert.Equal(1, checks);
        Assert.Equal(["world.vcdbs", "world.vcdbs.before-mikefix-2"], Names());
        // And it can be used again.
        olds.Cleanup("confirm", told.Add);
        olds.Running.Wait();
        Assert.Equal(["world.vcdbs"], Names());
    }

    /// <summary>Off means that nothing shows, but whoever has turned a world back with it off still has the small one lying there.</summary>
    [Fact]
    public void Switched_off_the_commands_are_only_there_for_who_needs_them()
    {
        File.WriteAllBytes(World, [1]);
        var off = new MikeFixConfig { SmallWorlds = false };
        Assert.False(OldWorlds.NeedCommands(World, false, off));
        Assert.True(OldWorlds.NeedCommands(World, false, new MikeFixConfig { SmallWorlds = true }));
        Assert.True(OldWorlds.NeedCommands(World, true, off));
        MakeOld(".small-1");
        Assert.True(OldWorlds.NeedCommands(World, false, off));
    }

    // ---- the check of the world that is open

    sealed class NoLog : LoggerBase
    {
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) { }
    }

    SmallWorldConnection OpenSmall(out WorldStore store)
    {
        files.Make("world.vcdbs");
        store = WorldStore.Open(World);
        return new SmallWorldConnection(store, new NoLog(), (_, _) => { });
    }

    [Fact]
    public void An_open_small_world_is_checked_while_it_is_used()
    {
        using var small = OpenSmall(out var store);
        store.Save(RecordKind.MapRegion, [(77, SmallWorldFiles.Bytes(3, 4000))]);
        Assert.Equal(Verdict.Sound, small.CheckAll().Verdict);
        MakeOld(".before-mikefix-1");
        Assert.Contains("sound", Confirmed(new OldWorlds(World, Id, small.CheckAll)));
        Assert.False(File.Exists(World + ".before-mikefix-1"));
        store.Save(RecordKind.MapRegion, [(78, SmallWorldFiles.Bytes(4, 4000))]);
        Assert.Equal(SmallWorldFiles.Bytes(3, 4000), store.Read(RecordKind.MapRegion, 77));
    }

    [Fact]
    public void Once_the_world_is_being_closed_the_check_says_nothing_good()
    {
        var small = OpenSmall(out _);
        small.Dispose();
        Assert.NotEqual(Verdict.Sound, small.CheckAll().Verdict);
    }

    [Fact]
    public void A_normal_world_is_checked_too()
    {
        using (var plain = SmallWorldFiles.Connect(World))
        {
            SmallWorldFiles.Run(plain, "pragma journal_mode=wal");
            SmallWorldFiles.Run(plain, "create table chunk(position integer primary key, data blob)");
            SmallWorldFiles.Run(plain, "create table gamedata(savegameid integer primary key, data blob)");
            SmallWorldFiles.Run(plain, "create table playerdata(playerid integer primary key, data blob)");
            for (int i = 0; i < 50; i++) SmallWorldFiles.Run(plain, "insert into chunk values($1,$2)", i, SmallWorldFiles.Bytes(i, 3000));
            // The game has it open, and goes on saving.
            Assert.Equal(Verdict.Sound, OldWorlds.CheckNormal(World, () => false).Verdict);
            SmallWorldFiles.Run(plain, "insert into chunk values(99,x'00')");
            Assert.NotEqual(Verdict.Sound, OldWorlds.CheckNormal(World, () => true).Verdict);
        }
        using (var stream = File.Open(World, FileMode.Open))
        {
            stream.Position = 4096 * 6;
            stream.Write(new byte[4096 * 4]);
        }
        Assert.NotEqual(Verdict.Sound, OldWorlds.CheckNormal(World, () => false).Verdict);
        Assert.NotEqual(Verdict.Sound, OldWorlds.CheckNormal(files.At("missing"), () => false).Verdict);
    }

    /// <summary>Without a log, a long look at the world would keep the game from saving.</summary>
    [Fact]
    public void A_normal_world_that_does_not_use_a_log_is_left_alone()
    {
        using var plain = SmallWorldFiles.Connect(World);
        SmallWorldFiles.Run(plain, "create table gamedata(savegameid integer primary key, data blob)");
        SmallWorldFiles.Run(plain, "create table playerdata(playerid integer primary key, data blob)");
        Assert.Equal(Verdict.Unavailable, OldWorlds.CheckNormal(World, () => false).Verdict);
    }

    /// <summary>A short number could be anywhere in the bytes of another world.</summary>
    [Fact]
    public void Only_the_whole_number_of_a_world_counts()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1", id: "x" + Id);
        MakeOld(".before-mikefix-2", id: Id + "x");
        var olds = Olds();
        olds.Cleanup("confirm", told.Add);
        olds.Running.Wait();
        Assert.Equal(0, checks);
        Assert.Equal(["world.vcdbs", "world.vcdbs.before-mikefix-1", "world.vcdbs.before-mikefix-2"], Names());
    }

    /// <summary>The check only knows the world as it was when it began. If saving has broken since then, the old copy may be needed.</summary>
    [Fact]
    public void Trouble_that_comes_while_the_world_is_checked_keeps_the_old_one()
    {
        using var small = OpenSmall(out var store);
        MakeOld(".before-mikefix-1");
        using var other = SmallWorldFiles.Connect(World);
        small.Checked = () =>
        {
            SmallWorldFiles.Run(other, "begin immediate");
            store.Save(RecordKind.MapRegion, [(77, SmallWorldFiles.Bytes(3, 4000))]);
            Assert.True(store.Unsaved > 0);
        };
        Assert.Contains("Nothing was deleted", Confirmed(new OldWorlds(World, Id, small.CheckAll)));
        Assert.True(File.Exists(World + ".before-mikefix-1"));
        SmallWorldFiles.Run(other, "rollback");
        store.Retry();
        small.Checked = null;
        told.Clear();
        Confirmed(new OldWorlds(World, Id, small.CheckAll));
        Assert.False(File.Exists(World + ".before-mikefix-1"));
    }

    [Fact]
    public void A_disk_that_made_errors_while_folding_keeps_the_old_world()
    {
        using var small = OpenSmall(out var store);
        MakeOld(".before-mikefix-1");
        store.Save(RecordKind.MapRegion, [(77, SmallWorldFiles.Bytes(3, 4000))]);
        store.Forgetting = () => false;
        store.FlushingWorld = () => throw new IOException("a broken disk");
        Assert.False(store.Fold());
        Assert.True(store.NeverFolds);
        Assert.Contains("Nothing was deleted", Confirmed(new OldWorlds(World, Id, small.CheckAll)));
        Assert.True(File.Exists(World + ".before-mikefix-1"));
    }

    /// <summary>The log can't be folded meanwhile, and would grow more than it has to.</summary>
    [Fact]
    public void Packing_rests_while_the_world_is_checked()
    {
        using var small = OpenSmall(out _);
        bool? meanwhile = null;
        small.Checked = () => meanwhile = small.MayPack;
        Assert.True(small.MayPack);
        small.CheckAll();
        Assert.False(meanwhile);
        Assert.True(small.MayPack);
    }

    [Fact]
    public void The_end_of_the_session_waits_for_the_check_and_nothing_starts_after_it()
    {
        File.WriteAllBytes(World, [1]);
        MakeOld(".before-mikefix-1");
        OldWorlds? olds = null;
        bool ended = false;
        olds = Olds(() =>
        {
            while (!olds!.IsEnding) Thread.Sleep(5);
            Thread.Sleep(50);
            ended = true;
            return sound;
        });
        olds.Cleanup("confirm", told.Add);
        olds.End();
        Assert.True(ended);
        Assert.True(File.Exists(World + ".before-mikefix-1"));
        olds.Cleanup("confirm", told.Add);
        olds.Running.Wait();
        Assert.True(File.Exists(World + ".before-mikefix-1"));
        // Not even opened: on Windows that would be in the way of the next start.
        Assert.Contains("closed", Assert.Single(OldWorlds.CheckNormal(files.At("missing"), () => true).Problems));
    }
}
