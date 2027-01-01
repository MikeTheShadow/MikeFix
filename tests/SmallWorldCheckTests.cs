using System;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

public sealed class SmallWorldCheckTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    public void Dispose() => files.Dispose();

    /// <summary>Changes a world past all checks, as a broken disk would.</summary>
    static void Change(string world, params string[] statements)
    {
        using var connection = SmallWorldFiles.Connect(world);
        foreach (var sql in statements) SmallWorldFiles.Run(connection, sql);
    }

    /// <summary>zstd belongs to the game. If it is missing, nothing is known about the world, and nobody should put a backup in its place.</summary>
    [Fact]
    public void A_missing_library_is_not_damage()
    {
        var error = new TypeInitializationException("ZstdLibrary", new System.Reflection.TargetInvocationException(new DllNotFoundException("libzstd was not found")));
        var result = WorldCheck.Failed(error);
        Assert.Equal(Verdict.Unavailable, result.Verdict);
        Assert.Equal(["libzstd was not found"], result.Problems);
        Assert.Equal(Verdict.Damaged, WorldCheck.Failed(new InvalidOperationException()).Verdict);
    }

    [Fact]
    public void A_fresh_world_is_sound()
    {
        var result = WorldCheck.Check(files.Make("world"));
        Assert.Empty(result.Problems);
        Assert.Equal(Verdict.Sound, result.Verdict);
    }

    [Theory]
    [InlineData("with space")]
    [InlineData("übung")]
    [InlineData("a;b")]
    [InlineData("a#b?c=d")]
    [InlineData("50%41")]
    [InlineData("it's")]
    public void It_opens_from_any_folder(string name)
    {
        // Not a name there.
        if (OperatingSystem.IsWindows() && name.Contains('?')) return;
        Directory.CreateDirectory(files.At(name));
        string world = files.Make(name + "/world");
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        PutForeignLogBeside(world);
        Assert.Equal(Verdict.BadLog, WorldCheck.Check(world).Verdict);
    }

    [Theory]
    [InlineData("mf_chunk", "update mf_chunk set data=zeroblob(length(data)) where position=(select max(position) from mf_chunk)")]
    [InlineData("mf_chunk", "update mf_chunk set data=null where position=(select max(position) from mf_chunk)")]
    [InlineData("mf_mapchunk", "update mf_mapchunk set data=x'00' where position=(select max(position) from mf_mapchunk)")]
    [InlineData("mf_mapregion 2", "update mf_mapregion set sum=sum+1 where position=2")]
    [InlineData("player2", "update playerdata set data=x'00' where playeruid='player2'")]
    [InlineData("gamedata", "update gamedata set data=x'00'")]
    [InlineData("mf_list", "update mf_list set sum=sum+1 where key=(select max(key) from mf_list)")]
    [InlineData("total", "update mf_state set total=total+1")]
    [InlineData("half written", "update mf_state set writer=1")]
    public void Every_change_is_found_and_named(string name, string sql)
    {
        string world = files.Make("world");
        Change(world, "update mf_state set writer=1", sql, "update mf_state set writer=" + (name == "half written" ? 1 : 0));
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.Damaged, result.Verdict);
        Assert.Contains(name, Assert.Single(result.Problems));
    }

    [Theory]
    [InlineData("mf_chunk", "delete from mf_chunk where position=(select max(position) from mf_chunk)")]
    [InlineData("mf_mapregion 1", "delete from mf_mapregion where position=1")]
    [InlineData("player2", "delete from playerdata where playeruid='player2'")]
    [InlineData("player2", "update playerdata set playeruid='player9' where playeruid='player2'")]
    [InlineData("player9", "update playerdata set playeruid='player9' where playeruid='player2'")]
    [InlineData("player3", "delete from mf_player where playeruid='player3'")]
    [InlineData("gamedata", "delete from gamedata")]
    [InlineData("mf_list", "delete from mf_list where key=(select max(key) from mf_list)")]
    public void Everything_lost_is_found_and_named(string name, string sql)
    {
        string world = files.Make("world");
        Change(world, "update mf_state set writer=1", sql, "update mf_state set writer=0");
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.Damaged, result.Verdict);
        Assert.Contains(result.Problems, problem => problem.Contains(name));
    }

    /// <summary>A player gone from every table still changes the total.</summary>
    [Fact]
    public void A_player_lost_everywhere_is_found()
    {
        string world = files.Make("world");
        Change(world, "update mf_state set writer=1", "delete from playerdata where playeruid='player2'", "delete from mf_player where playeruid='player2'", "update mf_state set writer=0");
        Assert.Contains("total", Assert.Single(WorldCheck.Check(world).Problems));
    }

    /// <summary>A page that never reached the disk holds what was there before: older, but complete and with the right checksum.</summary>
    [Fact]
    public void A_record_from_another_time_is_found()
    {
        string world = files.Make("world");
        Change(world, "update mf_mapregion set data=x'01', sum=" + WorldLayout.Sum("mf_mapregion", 0, [1]) + " where position=0");
        Assert.Contains("total", Assert.Single(WorldCheck.Check(world).Problems));
    }

    /// <summary>The game finds players through this index. One that is missing there would have to start anew.</summary>
    [Fact]
    public void A_player_missing_only_in_the_index_is_found()
    {
        string world = files.Make("world");
        SmallWorldFiles.BreakIndexOfPlayers(world);
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.Damaged, result.Verdict);
        Assert.Contains(result.Problems, problem => problem.Contains("autoindex_playerdata"));
    }

    [Fact]
    public void All_damage_is_listed_not_only_the_first()
    {
        string world = files.Make("world");
        Change(world, "update mf_chunk set data=x'00' where position in (select position from mf_chunk order by position limit 2)", "update mf_mapregion set data=x'00' where position=0");
        Assert.Equal(3, WorldCheck.Check(world).Problems.Count);
    }

    /// <summary>A broken page can hold rows SQLite would never write. Found by cutting the power on a disk that lies.</summary>
    [Theory]
    [InlineData("mf_chunk", "insert into mf_chunk(position, data) values(1, x'00')")]
    [InlineData("mf_chunk", "insert into mf_chunk values(1, x'00', 'text')")]
    [InlineData("mf_chunk", "insert into mf_chunk values(1, 'text', 5)")]
    [InlineData("mf_list", "insert into mf_list(key) values(99)")]
    [InlineData("mf_player", "insert into mf_player(playeruid) values('x')")]
    [InlineData("mf_state", "update mf_state set total=null")]
    [InlineData("mf_state", "update mf_state set total=1.5e18")]
    [InlineData("mf_state", "update mf_state set writer=''")]
    [InlineData("mf_state", "update mf_state set format=0")]
    [InlineData("mf_state", "update mf_state set lock='1'")]
    [InlineData("mf_list", "insert into mf_list values(-5, zeroblob(128), 0)")]
    public void Rows_that_cannot_exist_are_damage(string table, string sql)
    {
        string world = files.Make("world");
        SmallWorldFiles.WriteImpossible(world, table, sql);
        // It failed once, in a run of all tests, and nobody could tell why.
        string there = string.Join(", ", Directory.GetFiles(files.Folder).Select(file => $"{Path.GetFileName(file)} {new FileInfo(file).Length}"));
        var result = WorldCheck.Check(world);
        Assert.True(result.Verdict == Verdict.Damaged, $"{result.Verdict}: {string.Join("; ", result.Problems)}. There was: {there}. Now alone: {WorldCheck.CheckWithoutLog(world)}, again: {WorldCheck.Check(world).Verdict}");
    }

    /// <summary>Someone puts an older copy back, but the log of the newer world still lies beside it. SQLite would mix both.</summary>
    [Fact]
    public void A_log_of_another_copy_is_called_that_and_nothing_changes()
    {
        string world = files.Make("world");
        PutForeignLogBeside(world);
        byte[] main = SmallWorldFiles.Read(world), log = SmallWorldFiles.Read(world + "-wal");
        Assert.Equal(Verdict.BadLog, WorldCheck.Check(world).Verdict);
        Assert.Equal(main, SmallWorldFiles.Read(world));
        Assert.Equal(log, SmallWorldFiles.Read(world + "-wal"));
    }

    void PutForeignLogBeside(string world)
    {
        string other = files.At("other");
        File.Copy(world, other, true);
        using (var connection = SmallWorldFiles.Connect(other))
        {
            SmallWorldFiles.Run(connection, "update mf_mapregion set data=x'01', sum=$1 where position=0", WorldLayout.Sum("mf_mapregion", 0, [1]));
            SmallWorldFiles.AddToTotal(connection, unchecked(WorldLayout.Sum("mf_mapregion", 0, [1]) - WorldLayout.Sum("mf_mapregion", 0, SmallWorldFiles.Bytes(300, 6000))));
            File.Copy(other + "-wal", world + "-wal.new");
        }
        // The world itself moves on, so that the log no longer belongs to it.
        using (var connection = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(connection, "update mf_mapregion set data=x'02', sum=$1 where position=2", WorldLayout.Sum("mf_mapregion", 2, [2]));
            SmallWorldFiles.AddToTotal(connection, unchecked(WorldLayout.Sum("mf_mapregion", 2, [2]) - WorldLayout.Sum("mf_mapregion", 2, SmallWorldFiles.Bytes(302, 6000))));
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        File.Move(world + "-wal.new", world + "-wal", true);
        File.Delete(world + "-shm");
    }

    /// <summary>It was only in test versions, for a version of the game with other tables.</summary>
    [Fact]
    public void The_first_format_is_refused_with_a_way_out()
    {
        string world = files.Make("world");
        Change(world, "update mf_state set format=1");
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.UnknownFormat, result.Verdict);
        Assert.Contains("1.22", Assert.Single(result.Problems));
        string told = SmallWorldStart.Explain("world", result);
        Assert.Contains("from before", told); // the game has changed the players by the time this is shown, and then that version can't open it either
        Assert.DoesNotContain("Update MikeFix", told);
    }

    [Fact]
    public void A_newer_format_is_refused()
    {
        string world = files.Make("world");
        Change(world, "update mf_state set format=3");
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.UnknownFormat, result.Verdict);
        Assert.Contains("Update MikeFix", SmallWorldStart.Explain("world", result));
    }

    [Fact]
    public void A_world_of_the_game_is_not_small_and_not_damaged()
    {
        Change(files.At("plain"), "create table chunk(position integer primary key, data blob)");
        Assert.Equal(Verdict.UnknownFormat, WorldCheck.Check(files.At("plain")).Verdict);
        using var plain = WorldCheck.Open(files.At("plain"), SqliteOpenMode.ReadOnly);
        Assert.False(WorldCheck.IsSmall(plain));
        using var small = WorldCheck.Open(files.Make("small"), SqliteOpenMode.ReadOnly);
        Assert.True(WorldCheck.IsSmall(small));
    }

    [Fact]
    public void A_locked_or_missing_world_is_not_called_damaged()
    {
        string world = files.Make("world");
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "pragma locking_mode=exclusive");
            SmallWorldFiles.Run(other, "update mf_state set writer=0");
            Assert.Equal(Verdict.Unavailable, WorldCheck.Check(world).Verdict);
        }
        Assert.Equal(Verdict.Unavailable, WorldCheck.Check(files.At("missing")).Verdict);
        Assert.False(File.Exists(files.At("missing")));
    }

    /// <summary>Database tools may leave statistics. They change nothing.</summary>
    [Fact]
    public void Statistics_are_not_damage()
    {
        string world = files.Make("world");
        Change(world, "analyze");
        Assert.Empty(WorldCheck.Check(world).Problems);
    }

    [Fact]
    public void A_row_of_the_list_for_an_impossible_place_is_found()
    {
        string world = files.Make("world");
        using (var connection = SmallWorldFiles.Connect(world))
        {
            long key = 600L << 44, sum = WorldLayout.Sum("mf_list", key, new byte[128]);
            SmallWorldFiles.Run(connection, "insert into mf_list values($1,zeroblob(128),$2)", key, sum);
            SmallWorldFiles.AddToTotal(connection, sum);
        }
        Assert.Contains("mf_list", Assert.Single(WorldCheck.Check(world).Problems));
    }

    [Theory]
    [InlineData(10, 522, false)]
    [InlineData(10, 266, true)]
    [InlineData(15, 15, true)]
    [InlineData(11, 11, false)]
    public void Only_what_can_pass_by_itself_is_unavailable(int code, int extended, bool unavailable)
    {
        var e = new SqliteException("", code, extended);
        Assert.Equal(unavailable, WorldCheck.IsUnavailable(e));
        Assert.Equal(!unavailable, WorldCheck.IsDamage(e));
    }

    [Fact]
    public void A_file_cut_short_is_damaged()
    {
        string world = files.Make("world");
        using (var file = File.Open(world, FileMode.Open)) file.SetLength(file.Length / 4096 / 2 * 4096 - 1000);
        Assert.Equal(Verdict.Damaged, WorldCheck.Check(world).Verdict);
    }

    /// <summary>The log of a plain world beside a small one: together they are no small world.</summary>
    [Fact]
    public void A_log_of_a_plain_world_is_a_bad_log()
    {
        string world = files.Make("world"), plain = files.At("plain");
        using (var connection = SmallWorldFiles.Connect(plain))
        {
            SmallWorldFiles.Run(connection, "pragma journal_mode=wal");
            SmallWorldFiles.Run(connection, "create table chunk(position integer primary key, data blob)");
            File.Copy(plain + "-wal", world + "-wal", true);
        }
        File.Delete(world + "-shm");
        Assert.Equal(Verdict.BadLog, WorldCheck.Check(world).Verdict);
    }

    [Theory]
    [InlineData("/home/a b/w#1?.vcdbs", "file:///home/a b/w%231%3F.vcdbs?immutable=1")]
    [InlineData("C:/Users/50%/w.vcdbs", "file:///C:/Users/50%25/w.vcdbs?immutable=1")]
    [InlineData("//server/share/w.vcdbs", "file:////server/share/w.vcdbs?immutable=1")]
    public void The_address_without_the_log_fits_every_system(string path, string address) => Assert.Equal(address, WorldCheck.WithoutLog(path));

    /// <summary>The power went off while SQLite was writing to the file itself. It has noted beside it how to undo that.</summary>
    [Fact]
    public void A_step_that_was_cut_off_is_undone_first()
    {
        string world = files.Make("world"), copy = files.At("copy");
        using (var connection = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(connection, "pragma journal_mode=delete");
            SmallWorldFiles.Run(connection, "pragma cache_size=1");
            SmallWorldFiles.Run(connection, "begin");
            SmallWorldFiles.Run(connection, "update mf_chunk set data=zeroblob(5000)");
            File.Copy(world, copy);
            File.Copy(world + "-journal", copy + "-journal");
        }
        Assert.NotEqual(SmallWorldFiles.Read(world), SmallWorldFiles.Read(copy));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(copy).Verdict);
    }

    [Fact]
    public void A_file_full_of_garbage_is_damaged()
    {
        string world = files.Make("world");
        byte[] bytes = SmallWorldFiles.Read(world);
        SmallWorldFiles.Bytes(1, bytes.Length - 4096).CopyTo(bytes, 4096);
        File.WriteAllBytes(world, bytes);
        Assert.Equal(Verdict.Damaged, WorldCheck.Check(world).Verdict);
    }

    /// <summary>Not one broken page may go unnoticed, wherever it is.</summary>
    [Fact]
    public void Damage_anywhere_in_the_file_is_found()
    {
        string world = files.Make("world");
        byte[] good = SmallWorldFiles.Read(world);
        var missed = Enumerable.Range(0, good.Length / 4096).AsParallel().Where(page =>
        {
            var bytes = (byte[])good.Clone();
            // Flips a bit in every 64th byte: pages are never empty here, so some of them always matter.
            for (int i = page * 4096; i < (page + 1) * 4096; i += 64) bytes[i] ^= 4;
            string copy = files.At("copy" + page);
            File.WriteAllBytes(copy, bytes);
            return WorldCheck.Check(copy).Verdict == Verdict.Sound;
        }).ToList();
        Assert.Empty(missed);
    }

    [Fact]
    public void Checking_never_folds_the_log()
    {
        string world = files.Make("world"), copy = files.At("copy");
        using (var connection = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(connection, "pragma user_version=5");
            File.Copy(world, copy);
            File.Copy(world + "-wal", copy + "-wal");
        }
        byte[] main = SmallWorldFiles.Read(copy), log = SmallWorldFiles.Read(copy + "-wal");
        Assert.NotEmpty(log);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(copy).Verdict);
        using (var connection = WorldCheck.Open(copy, SqliteOpenMode.ReadWrite)) SmallWorldFiles.Run(connection, "select 1 from mf_state");
        Assert.Equal(main, SmallWorldFiles.Read(copy));
        Assert.Equal(log, SmallWorldFiles.Read(copy + "-wal"));
    }

    [Fact]
    public void An_impossible_packed_region_position_is_found()
    {
        string world = files.Make("world");
        using (var connection = SmallWorldFiles.Connect(world))
        {
            long badPos = -5;
            byte[] packed = MikeFix.SmallWorlds.Packed.RegionFormat.Pack(SmallWorldPackedRegionTests.Region(1))!;
            long sum = WorldLayout.Sum(WorldLayout.Regions, badPos, packed);
            SmallWorldFiles.Run(connection, $"insert into {WorldLayout.Regions}(position, data, sum) values($1,$2,$3)", badPos, packed, sum);
            SmallWorldFiles.AddToTotal(connection, sum);
        }
        var result = WorldCheck.Check(world);
        Assert.Equal(Verdict.Damaged, result.Verdict);
        Assert.Contains(result.Problems, problem => problem.Contains($"{WorldLayout.Regions} -5 is damaged"));
    }
}
