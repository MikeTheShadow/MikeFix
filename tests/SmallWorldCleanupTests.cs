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
        SmallWorldFiles.Run(old, "insert into gamedata values(1,$1)", new byte[] { 10, 3, 1, 2, 3, 18, (byte)id.Length }.Concat(Encoding.UTF8.GetBytes(id)).Concat(new byte[size]).ToArray());
        return file;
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
        Olds(id: "").Cleanup("confirm", told.Add);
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
}
