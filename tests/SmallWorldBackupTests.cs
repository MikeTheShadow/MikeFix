using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

public sealed class SmallWorldBackupRuleTests
{
    static readonly DateTime day = new(2026, 12, 27, 12, 0, 0);
    static BackupName B(long number, double days) => new(number, day.AddDays(days));
    static long[] Kept(IReadOnlyList<BackupName> all, int newest, int days) => [.. all.Except(BackupRules.ToDelete(all, newest, days)).Select(b => b.Number).Order()];

    [Fact]
    public void The_newest_and_the_last_of_each_day_stay() =>
        Assert.Equal([2, 4, 6, 7], Kept([B(1, 0), B(2, 0.1), B(3, 1), B(4, 1.1), B(5, 2), B(6, 2.1), B(7, 2.2)], 2, 3));

    [Fact]
    public void Days_without_backups_do_not_count() => Assert.Equal([1, 2, 3], Kept([B(1, 0), B(2, 20), B(3, 40)], 1, 3));

    /// <summary>The clock stood at 2035 for one backup. By date, that one would push out all others from then on.</summary>
    [Fact]
    public void A_clock_that_is_wrong_once_costs_one_day_at_most() =>
        Assert.Equal([3, 4, 5], Kept([B(1, 0), B(2, 1), B(3, 2), B(4, 3000), B(5, 3)], 1, 3));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, -1)]
    [InlineData(1, 0)]
    public void The_newest_stays_whatever_is_set(int newest, int days) => Assert.Equal([9], Kept([B(9, -500), B(8, 0), B(7, 1)], newest, days));

    [Fact]
    public void In_2000_random_lives_the_newest_are_always_there()
    {
        for (int seed = 0; seed < 2000; seed++)
        {
            var random = new Random(seed);
            int newest = random.Next(0, 5), days = random.Next(0, 5);
            var all = new List<BackupName>();
            var clock = day;
            for (int number = 1; number < 40; number++)
            {
                clock = random.Next(8) == 0 ? day.AddDays(random.Next(-20000, 20000)) : clock.AddHours(random.Next(1, 30));
                all.Add(new(number, clock));
                foreach (var gone in BackupRules.ToDelete(all, newest, days)) all.Remove(gone);
                Assert.Equal(number, all[^1].Number);
                Assert.Equal(Enumerable.Range(0, Math.Min(number, Math.Max(1, newest))).Select(i => (long)number - i), all.OrderByDescending(b => b.Number).Take(Math.Max(1, newest)).Select(b => b.Number));
                Assert.True(all.Count <= Math.Max(1, newest) + days);
            }
        }
    }

    [Theory]
    [InlineData("000012_2026-12-27_18-05-09.vcdbs", true)]
    [InlineData("1000012_2026-12-27_18-05-09.vcdbs", true)]
    [InlineData("keep this.vcdbs", false)]
    [InlineData("000012_2026-12-27_18-05-09 (copy).vcdbs", false)]
    [InlineData("000012_2026-12-27_18-05-09.vcdbs.unfinished", false)]
    [InlineData("000012_2026-13-27_18-05-09.vcdbs", false)]
    [InlineData("-00012_2026-12-27_18-05-09.vcdbs", false)]
    public void Only_names_of_its_own_are_backups(string file, bool own)
    {
        Assert.Equal(own, BackupName.Of(file) is { } name && name.File == file);
    }
}

public sealed class SmallWorldBackupTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    readonly List<string> warnings = [], notes = [];
    readonly WorldStore store;
    long time = 1_000_000;
    DateTime now = new(2026, 12, 27, 12, 0, 0);

    string Standard => files.At("Backups");

    public SmallWorldBackupTests()
    {
        files.Make("my world.vcdbs");
        store = WorldStore.Open(files.At("my world.vcdbs"), () => time);
    }

    public void Dispose()
    {
        store.Dispose();
        files.Dispose();
    }

    Backups Make(string folder = "", int every = 60, int newest = 2, int days = 3, WorldStore? of = null) =>
        new(of ?? store, new(every, newest, days, folder), Standard, () => time, () => now, warnings.Add, notes.Add) { Room = _ => long.MaxValue };

    string[] All(string? root = null) => Directory.Exists(root ?? Standard) ? [.. Directory.GetFiles(root ?? Standard, "*.vcdbs", SearchOption.AllDirectories).Order()] : [];

    void Save(int value) => store.Save(RecordKind.Chunk, [(77, [(byte)value])]);

    /// <summary>As the upkeep of the mod does it, every two seconds.</summary>
    void Pass(Backups backups, double minutes)
    {
        for (long end = time + (long)(minutes * 60_000); time < end; time += 2000)
        {
            backups.Tick();
            backups.Wait();
            now = now.AddSeconds(2);
        }
    }

    [Fact]
    public void One_is_made_soon_and_then_every_so_many_minutes_if_something_has_changed()
    {
        var backups = Make();
        Save(1);
        Pass(backups, 5);
        Assert.Single(All());
        Pass(backups, 200);
        Assert.Single(All());
        Save(2);
        Pass(backups, 2);
        Assert.Equal(2, All().Length);
        Save(3);
        Pass(backups, 50);
        Assert.Equal(2, All().Length);
        Pass(backups, 12);
        // Two are kept, and the last of today is one of them.
        Assert.Equal(2, All().Length);
        Assert.All(All(), file => Assert.Equal(Verdict.Sound, WorldCheck.Check(file).Verdict));
        using var last = WorldStore.Open(All()[^1]);
        Assert.Equal([3], last.Read(RecordKind.Chunk, 77));
        Assert.Empty(warnings);
    }

    /// <summary>A server that is started every half hour would never get one otherwise. And one that is only started needs none.</summary>
    [Fact]
    public void A_new_start_makes_one_only_if_the_newest_is_not_the_world_as_it_is()
    {
        Pass(Make(), 5);
        Assert.Single(All());
        Pass(Make(), 5);
        Assert.Single(All());
        Save(1);
        Pass(Make(), 5);
        Assert.Equal(2, All().Length);
    }

    /// <summary>The disk has damaged the newest backup, and the world hasn't changed since.</summary>
    [Fact]
    public void A_new_start_makes_one_if_the_newest_is_damaged()
    {
        Pass(Make(), 5);
        using (var other = SmallWorldFiles.Connect(All().Single())) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Pass(Make(), 5);
        Assert.Equal(2, All().Length);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(All()[^1]).Verdict);
    }

    [Theory]
    [InlineData("/", "")]
    [InlineData("", "/")]
    public void The_same_folder_written_in_another_way_is_the_same(string first, string second)
    {
        string disk = Directory.CreateDirectory(files.At("disk")).FullName;
        Save(1);
        Pass(Make(disk + first), 5);
        Assert.Single(All(disk));
        Directory.Delete(disk, true);
        Directory.CreateDirectory(disk);
        Save(2);
        Pass(Make(disk + second), 5);
        Assert.Empty(Directory.GetFileSystemEntries(disk));
        Assert.Single(warnings);
    }

    /// <summary>The new one is there. Saying that there is none would be wrong.</summary>
    [Fact]
    public void An_old_one_that_can_not_be_deleted_is_told_as_that()
    {
        var backups = Make(newest: 1, days: 0);
        Save(1);
        Pass(backups, 5);
        Directory.CreateDirectory(All().Single() + "-shm");
        Save(2);
        Pass(backups, 62);
        Assert.DoesNotContain("no new backup", Assert.Single(warnings));
        Assert.Contains("delete", warnings[0]);
    }

    /// <summary>A disk in the network that doesn't answer any more gives no error, it just never ends.</summary>
    [Fact]
    public void One_that_never_ends_is_told_once()
    {
        using var never = new System.Threading.ManualResetEventSlim();
        var backups = Make();
        backups.Room = _ =>
        {
            never.Wait();
            return long.MaxValue;
        };
        Save(1);
        for (int i = 0; i < 100; i++)
        {
            time += 60_000;
            backups.Tick();
        }
        never.Set();
        backups.Wait();
        Assert.Single(warnings);
        Assert.Single(All());
    }

    /// <summary>One autosave of the game is many steps, and a backup from the middle of it holds a chest from after and a player from before.</summary>
    [Fact]
    public void It_waits_for_a_pause_between_saves_but_not_forever()
    {
        var backups = Make();
        Pass(backups, 0.9);
        for (int i = 0; i < 12; i++)
        {
            Save(i);
            time += 1000;
            backups.Tick();
            backups.Wait();
        }
        Assert.Empty(All());
        for (int i = 0; i < 40; i++)
        {
            Save(i);
            time += 1000;
            backups.Tick();
            backups.Wait();
        }
        Assert.Single(All());
    }

    [Fact]
    public void Nothing_is_deleted_if_the_new_one_fails()
    {
        var backups = Make(newest: 1, days: 0);
        Save(1);
        Pass(backups, 5);
        string first = Assert.Single(All());
        backups.Room = _ => 1000;
        Save(2);
        Pass(backups, 130);
        Assert.Equal([first], All());
        Assert.Contains("room", warnings[0]);
        Assert.Equal(Trouble.None, store.State);
        backups.Room = _ => long.MaxValue;
        Pass(backups, 61);
        Assert.NotEqual(first, Assert.Single(All()));
    }

    [Fact]
    public void A_damaged_world_pushes_out_no_backup()
    {
        var backups = Make(newest: 1, days: 0);
        Save(1);
        Pass(backups, 5);
        string first = Assert.Single(All());
        using (var other = SmallWorldFiles.Connect(store.Path)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Save(2);
        Pass(backups, 130);
        Assert.Equal([first], All());
        Assert.Equal(Trouble.Damaged, store.State);
    }

    /// <summary>The disk for backups isn't mounted: in its place is an empty folder on the small disk of the system.</summary>
    [Fact]
    public void Without_its_marker_a_chosen_folder_is_not_used()
    {
        string disk = Directory.CreateDirectory(files.At("disk")).FullName;
        var backups = Make(disk);
        Save(1);
        Pass(backups, 5);
        Assert.Single(All(disk));
        Assert.Empty(All());
        Directory.Move(disk, files.At("elsewhere"));
        Directory.CreateDirectory(disk);
        foreach (var each in new[] { backups, Make(disk) })
        {
            Save(2);
            Pass(each, 130);
            Assert.Empty(Directory.GetFileSystemEntries(disk));
        }
        Assert.Contains(disk, warnings[0]);
        Directory.Delete(disk);
        Pass(backups, 130);
        Assert.False(Directory.Exists(disk));
        Directory.Move(files.At("elsewhere"), disk);
        Pass(backups, 130);
        Assert.Equal(2, All(disk).Length);
    }

    [Fact]
    public void What_a_player_put_beside_them_is_never_deleted()
    {
        var backups = Make(newest: 1, days: 0);
        Save(1);
        Pass(backups, 5);
        string folder = Path.GetDirectoryName(All()[0])!, mine = Path.Combine(folder, "before the big build.vcdbs");
        File.Copy(All()[0], mine);
        Save(2);
        Pass(backups, 61);
        Assert.Equal(2, All().Length);
        Assert.True(File.Exists(mine));
    }

    /// <summary>A half finished one is left if the program was killed.</summary>
    [Fact]
    public void What_was_cut_off_goes_with_the_next_one()
    {
        Save(1);
        Pass(Make(), 5);
        string unfinished = Path.Combine(Path.GetDirectoryName(All()[0])!, "000002_2026-12-27_18-05-09.vcdbs.unfinished");
        foreach (var end in new[] { "", "-journal" }) File.WriteAllText(unfinished + end, "x");
        Save(2);
        Pass(Make(), 5);
        Assert.False(File.Exists(unfinished) || File.Exists(unfinished + "-journal"));
    }

    /// <summary>Reading a backup leaves empty files beside it, and a power cut other small ones.</summary>
    [Fact]
    public void With_an_old_backup_goes_what_lies_beside_it()
    {
        Save(1);
        Pass(Make(newest: 1, days: 0), 5);
        string first = Assert.Single(All());
        foreach (var end in new[] { "-shm", "-wal" }) File.WriteAllText(first + end, "");
        File.WriteAllText(first + ".same-0123", "");
        File.WriteAllText(first + ".txt", "of the player");
        Save(2);
        Pass(Make(newest: 1, days: 0), 5);
        Assert.False(File.Exists(first));
        Assert.Equal([Path.GetFileName(first) + ".txt"], Directory.GetFiles(Path.GetDirectoryName(first)!, Path.GetFileName(first) + "*").Select(Path.GetFileName));
    }

    /// <summary>Somebody has opened the backup itself as a world, and played.</summary>
    [Fact]
    public void A_backup_with_saves_of_its_own_is_never_deleted()
    {
        Save(1);
        Pass(Make(newest: 1, days: 0), 5);
        string first = Assert.Single(All());
        using (var played = WorldStore.Open(first)) played.SavePlayer("in the backup", [1]);
        for (byte i = 2; i < 5; i++)
        {
            Save(i);
            Pass(Make(newest: 1, days: 0), 5);
        }
        Assert.Equal(2, All().Length);
        using var still = WorldStore.Open(first);
        Assert.Equal([1], still.Player("in the backup"));
    }

    [Fact]
    public void Two_worlds_with_the_same_name_do_not_share_backups()
    {
        string other = Path.Combine(Directory.CreateDirectory(files.At("other server")).FullName, "my world.vcdbs");
        using (var made = WorldStore.CreateNew(other)) made.SavePlayer("a", [1]);
        using var second = WorldStore.Open(other, () => time);
        Save(1);
        Pass(Make(newest: 1, days: 0), 5);
        Pass(Make(newest: 1, days: 0, of: second), 5);
        Assert.Equal(2, All().Length);
        Assert.Equal(2, All().Select(Path.GetDirectoryName).Distinct().Count());
    }

    /// <summary>Both have the same number, and each would delete what the other has made.</summary>
    [Fact]
    public void A_copy_of_a_world_on_another_server_gets_a_folder_of_its_own()
    {
        Save(1);
        Pass(Make(newest: 1, days: 0), 5);
        string other = Path.Combine(Directory.CreateDirectory(files.At("other server")).FullName, "my world.vcdbs");
        store.CopyTo(other);
        using var second = WorldStore.Open(other, () => time);
        second.SavePlayer("a", [1]);
        Pass(Make(newest: 1, days: 0, of: second), 5);
        second.SavePlayer("a", [2]);
        Pass(Make(newest: 1, days: 0, of: second), 5);
        Assert.Equal(2, All().Length);
        Assert.Equal(2, All().Select(Path.GetDirectoryName).Distinct().Count());
    }

    /// <summary>Two containers can have the same path. All that shows then are backups nobody here has made.</summary>
    [Fact]
    public void If_somebody_else_writes_there_too_nothing_is_deleted_any_more()
    {
        var backups = Make(newest: 1, days: 0);
        Save(1);
        Pass(backups, 5);
        string first = All()[0];
        File.Copy(first, Path.Combine(Path.GetDirectoryName(first)!, "000002_2026-12-27_18-05-09.vcdbs"));
        for (int i = 2; i < 5; i++)
        {
            Save(i);
            Pass(backups, 61);
        }
        Assert.Equal(5, All().Length);
        Assert.Contains(warnings, text => text.Contains("nothing is deleted"));
    }

    [Fact]
    public void While_another_one_is_at_work_there_it_waits()
    {
        var backups = Make();
        Save(1);
        Pass(backups, 5);
        Save(2);
        using (new FileStream(Path.Combine(Path.GetDirectoryName(All()[0])!, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) Pass(backups, 61);
        Assert.Single(All());
        Pass(backups, 61);
        Assert.Equal(2, All().Length);
    }

    /// <summary>Whoever stops a server may kill it seconds later. Everything is saved by then, but the log shall be folded, too.</summary>
    [Fact]
    public void Closing_the_world_does_not_wait_for_a_backup()
    {
        for (int i = 0; i < 40; i++) store.Save(RecordKind.Chunk, [.. Enumerable.Range(0, 20).Select(k => ((long)(5000 + i * 20 + k), (byte[]?)SmallWorldFiles.Bytes(i, 100_000)))]);
        var backups = Make();
        time += 120_000;
        backups.Tick();
        // In the middle of it.
        Assert.True(System.Threading.SpinWait.SpinUntil(() => Directory.Exists(Standard) && Directory.GetFiles(Standard, "*.unfinished", SearchOption.AllDirectories).Any(file => new FileInfo(file) is { Exists: true, Length: > 1 << 20 }), 10_000));
        Assert.Empty(All());
        backups.Stop();
        Assert.True(store.Close());
        backups.Wait();
        Assert.Empty(All());
        Assert.Empty(Directory.Exists(Standard) ? Directory.GetFiles(Standard, "*unfinished*", SearchOption.AllDirectories) : []);
        Assert.Empty(warnings);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(store.Path).Verdict);
    }

    [Fact]
    public void Many_lives_with_everything_going_wrong_keep_the_last_good_one()
    {
        var random = new Random(3);
        string? last = null;
        for (int i = 0; i < 60; i++)
        {
            var backups = Make(newest: random.Next(0, 3), days: random.Next(0, 3));
            bool room = random.Next(3) != 0;
            backups.Room = _ => room ? long.MaxValue : 0;
            now = random.Next(3) == 0 ? new DateTime(1970, 1, 1).AddDays(random.Next(40000)) : now.AddDays(1);
            Save(i);
            Pass(backups, 3);
            if (room) last = All().OrderBy(file => BackupName.Of(Path.GetFileName(file))!.Number).Last();
            if (last == null) continue;
            Assert.True(File.Exists(last));
            Assert.Equal(Verdict.Sound, WorldCheck.Check(last).Verdict);
        }
    }

    [Fact]
    public void The_newest_is_the_one_made_last_whatever_the_clock_said()
    {
        for (byte i = 0; i < 2; i++)
        {
            Save(i);
            Pass(Make(), 5);
            now = now.AddYears(-3);
        }
        Assert.Equal([2, 1], BackupFolders.Of(store.Path, Standard).Select(backup => backup.Name.Number));
    }

    [Fact]
    public void The_program_finds_them_without_being_told_where()
    {
        string disk = Directory.CreateDirectory(files.At("disk")).FullName;
        Save(1);
        Pass(Make(), 5);
        Save(2);
        Pass(Make(disk), 5);
        Assert.Equal([.. All(disk), .. All()], BackupFolders.Of(store.Path, Standard).Select(backup => backup.File));
        // Also if the world can't be read any more.
        store.Dispose();
        File.WriteAllBytes(store.Path, new byte[9000]);
        Assert.Equal([.. All(disk), .. All()], BackupFolders.Of(store.Path, Standard).Select(backup => backup.File));
    }

    [Fact]
    public void World_number_and_backups_are_found_despite_a_bad_log()
    {
        Save(1);
        Pass(Make(), 5);
        byte[] expected = store.Number;
        store.Dispose();
        string copy = files.At("moved.vcdbs");
        File.Copy(files.At("my world.vcdbs"), copy);
        // A log from another database makes SQLite refuse the file unless read without the log.
        using (var plain = SmallWorldFiles.Connect(files.At("other.vcdbs")))
        {
            SmallWorldFiles.Run(plain, "pragma journal_mode=wal");
            SmallWorldFiles.Run(plain, "create table t(x)");
            SmallWorldFiles.Run(plain, "insert into t values(randomblob(50000))");
            File.Copy(files.At("other.vcdbs") + "-wal", copy + "-wal");
        }
        Assert.Equal(expected, BackupFolders.NumberOf(copy));
        Assert.Equal(All(), BackupFolders.Of(copy, Standard).Select(backup => backup.File));
    }
}
