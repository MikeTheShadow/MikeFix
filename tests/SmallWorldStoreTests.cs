using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

public sealed class SmallWorldStoreTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    public void Dispose() => files.Dispose();

    static byte[] Bytes(int seed, int length = 100) => SmallWorldFiles.Bytes(seed, length);

    [Fact]
    public void What_was_saved_comes_back_also_after_opening_again()
    {
        string world = files.At("world");
        var kinds = Enum.GetValues<RecordKind>();
        using (var store = WorldStore.CreateNew(world))
        {
            foreach (var kind in kinds) store.Save(kind, [(5, Bytes((int)kind)), (6, Bytes(10 + (int)kind, 100_000))]);
            store.SavePlayer("a", Bytes(20));
            store.SavePlayer("b", Bytes(21));
            store.SavePlayer("a", Bytes(22));
            store.SaveGameData(Bytes(23));
            store.SaveGameData(Bytes(24));
            Compare(store);
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        using (var store = WorldStore.Open(world)) Compare(store);

        void Compare(WorldStore store)
        {
            foreach (var kind in kinds)
            {
                Assert.Equal(Bytes((int)kind), store.Read(kind, 5));
                Assert.Equal(Bytes(10 + (int)kind, 100_000), store.Read(kind, 6));
                Assert.Null(store.Read(kind, 7));
                Assert.True(store.Exists(kind, 5));
                Assert.False(store.Exists(kind, 7));
                Assert.Equal([5, 6], store.Positions(kind).Order());
            }
            Assert.Equal(Bytes(22), store.Player("a"));
            Assert.Equal(Bytes(21), store.Player("b"));
            Assert.Null(store.Player("c"));
            Assert.Equal(Bytes(24), store.GameData());
        }
    }

    /// <summary>The test's own writer and the store have to mean the same format.</summary>
    [Fact]
    public void A_world_written_by_other_code_can_be_read_and_changed()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            Assert.Equal(Bytes(3, 3003), store.Read(RecordKind.Chunk, SmallWorldFiles.Chunk(3, 0)));
            Assert.Equal(Bytes(402, 700), store.Player("player2"));
            Assert.Equal(Bytes(500, 2000), store.GameData());
            store.Save(RecordKind.Chunk, [(SmallWorldFiles.Chunk(3, 0), Bytes(1)), (SmallWorldFiles.Chunk(4, 0), null), (SmallWorldFiles.Chunk(3, 1), Bytes(2))]);
            store.SavePlayer("player2", Bytes(3));
            store.SavePlayer("player3", null);
            store.SaveGameData(Bytes(4));
        }
        var result = WorldCheck.Check(world);
        Assert.Empty(result.Problems);
        Assert.Equal(Verdict.Sound, result.Verdict);
    }

    [Fact]
    public void A_new_world_does_not_replace_a_file()
    {
        File.WriteAllText(files.At("world"), "something");
        Assert.Throws<IOException>(() => WorldStore.CreateNew(files.At("world")));
        Assert.Equal("something", File.ReadAllText(files.At("world")));
    }

    /// <summary>For the game, "nothing" means land that still has to be made, and a player who has never been here.</summary>
    [Fact]
    public void Zero_bytes_come_back_as_zero_bytes()
    {
        using var store = WorldStore.CreateNew(files.At("world"));
        store.Save(RecordKind.Chunk, [(1, [])]);
        store.SavePlayer("a", []);
        Assert.Equal([], store.Read(RecordKind.Chunk, 1));
        Assert.True(store.Exists(RecordKind.Chunk, 1));
        Assert.Equal([], store.Player("a"));
    }

    [Fact]
    public void Deleted_is_null_and_lost_is_an_error()
    {
        string world = files.Make("world");
        long deleted = SmallWorldFiles.Chunk(1, 0), lost = SmallWorldFiles.Chunk(2, 0), emptied = SmallWorldFiles.Chunk(3, 0);
        using var store = WorldStore.Open(world);
        store.Save(RecordKind.Chunk, [(deleted, null), (12345, null)]);
        Assert.Null(store.Read(RecordKind.Chunk, deleted));
        Assert.False(store.Exists(RecordKind.Chunk, deleted));
        Assert.DoesNotContain(deleted, store.Positions(RecordKind.Chunk));
        Assert.Equal(Trouble.None, store.State);

        using var other = SmallWorldFiles.Connect(world);
        SmallWorldFiles.Run(other, "delete from mf_chunk where position=$1", lost);
        SmallWorldFiles.Run(other, "update mf_chunk set data=null where position=$1", emptied);
        Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, lost));
        Assert.Throws<WorldDamagedException>(() => store.Exists(RecordKind.Chunk, lost));
        Assert.Throws<WorldDamagedException>(() => store.Exists(RecordKind.Chunk, emptied));
        Assert.Equal(Trouble.Damaged, store.State);
    }

    /// <summary>A player who is not found would have to make a new character, and that one would be saved.</summary>
    [Theory]
    [InlineData("drop index index_playeruid; create index index_playeruid on playerdata(playeruid) where playerid<>2; pragma writable_schema=on; update sqlite_master set sql='CREATE INDEX index_playeruid on playerdata(playeruid)' where name='index_playeruid'; pragma writable_schema=reset")]
    [InlineData("update mf_state set writer=1; delete from playerdata where playerid=2; update mf_state set writer=0")]
    [InlineData("update mf_state set writer=1; update playerdata set data=null where playerid=2; update mf_state set writer=0")]
    [InlineData("delete from mf_player where playerid=2")]
    public void A_player_who_got_lost_is_an_error(string sql)
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        Assert.NotNull(store.Player("player2"));
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, sql);
        Assert.Throws<WorldDamagedException>(() => store.Player("player2"));
        Assert.Null(store.Player("someone new"));
    }

    [Fact]
    public void Lost_game_data_is_an_error()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_state set writer=1; delete from gamedata; update mf_state set writer=0");
        Assert.Throws<WorldDamagedException>(() => store.GameData());
    }

    [Fact]
    public void Rows_that_cannot_exist_are_an_error()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        SmallWorldFiles.WriteImpossible(world, "mf_chunk", "insert into mf_chunk(position, data) values(1, x'00')");
        SmallWorldFiles.WriteImpossible(world, "mf_player", "update mf_player set sum=null where playerid=2");
        Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, 1));
        Assert.Throws<WorldDamagedException>(() => store.Player("player2"));
    }

    [Fact]
    public void A_call_is_saved_completely_or_not_at_all()
    {
        using var store = WorldStore.CreateNew(files.At("world"));
        Assert.Throws<ArgumentException>(() => store.Save(RecordKind.MapChunk, [(1, Bytes(1)), (2, Bytes(2)), (1L << 54, Bytes(3)), (4, Bytes(4))]));
        Assert.Empty(store.Positions(RecordKind.MapChunk));
        Assert.Equal(Trouble.None, store.State);
        store.Save(RecordKind.MapChunk, [(1, Bytes(1))]);
        Assert.Equal(Bytes(1), store.Read(RecordKind.MapChunk, 1));
    }

    [Fact]
    public void The_same_record_twice_in_a_call_keeps_the_last()
    {
        string world = files.At("world");
        using (var store = WorldStore.CreateNew(world)) store.Save(RecordKind.Chunk, [(1, Bytes(1)), (1, null), (1, Bytes(2))]);
        using (var store = WorldStore.Open(world)) Assert.Equal(Bytes(2), store.Read(RecordKind.Chunk, 1));
    }

    [Fact]
    public void A_busy_file_delays_saves_but_keeps_their_order()
    {
        string world = files.Make("world");
        var changes = new List<Trouble>();
        using (var store = WorldStore.Open(world))
        {
            store.Changed += (trouble, _) => changes.Add(trouble);
            using (var other = SmallWorldFiles.Connect(world))
            {
                SmallWorldFiles.Run(other, "begin immediate");
                store.Save(RecordKind.Chunk, [(1, Bytes(1)), (2, Bytes(1))]);
                store.Save(RecordKind.Chunk, [(1, Bytes(2)), (SmallWorldFiles.Chunk(1, 0), null)]);
                store.SavePlayer("player1", Bytes(3));
                store.SavePlayer("new", Bytes(4));
                store.SavePlayer("player2", null);
                store.SaveGameData(Bytes(5));
                Assert.Equal(Trouble.Waiting, store.State);
                Compare(store);
                SmallWorldFiles.Run(other, "rollback");
            }
            store.Retry();
            Assert.Equal(Trouble.None, store.State);
            Compare(store);
            Assert.Equal([Trouble.Waiting, Trouble.None], changes);
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        using (var store = WorldStore.Open(world)) Compare(store);

        static void Compare(WorldStore store)
        {
            Assert.Equal(Bytes(2), store.Read(RecordKind.Chunk, 1));
            Assert.Equal(Bytes(1), store.Read(RecordKind.Chunk, 2));
            Assert.True(store.Exists(RecordKind.Chunk, 2));
            Assert.Null(store.Read(RecordKind.Chunk, SmallWorldFiles.Chunk(1, 0)));
            Assert.False(store.Exists(RecordKind.Chunk, SmallWorldFiles.Chunk(1, 0)));
            Assert.Equal(41, store.Positions(RecordKind.Chunk).Distinct().Count());
            Assert.Equal(41, store.Positions(RecordKind.Chunk).Count());
            Assert.Equal(Bytes(3), store.Player("player1"));
            Assert.Equal(Bytes(4), store.Player("new"));
            Assert.Null(store.Player("player2"));
            Assert.Equal(Bytes(5), store.GameData());
        }
    }

    /// <summary>The game may use an array again as soon as it was "saved".</summary>
    [Fact]
    public void A_waiting_save_keeps_its_own_copy()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        using var other = SmallWorldFiles.Connect(world);
        SmallWorldFiles.Run(other, "begin immediate");
        byte[] data = Bytes(1);
        store.Save(RecordKind.Chunk, [(1, data)]);
        Array.Clear(data);
        Assert.Equal(Bytes(1), store.Read(RecordKind.Chunk, 1));
    }

    [Fact]
    public void After_a_minute_it_says_that_it_lasts_but_loses_nothing()
    {
        string world = files.Make("world");
        long now = 1000;
        var changes = new List<Trouble>();
        using (var store = WorldStore.Open(world, () => now))
        {
            store.Changed += (trouble, _) => changes.Add(trouble);
            using (var other = SmallWorldFiles.Connect(world))
            {
                SmallWorldFiles.Run(other, "begin immediate");
                store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
                now += 59_000;
                store.Retry();
                Assert.Equal(Trouble.Waiting, store.State);
                now += 2_000;
                store.Retry();
                Assert.Equal(Trouble.Lasting, store.State);
                store.Save(RecordKind.Chunk, [(2, Bytes(2))]);
                SmallWorldFiles.Run(other, "rollback");
            }
            store.Retry();
            Assert.Equal(Trouble.None, store.State);
            Assert.Equal([Trouble.Waiting, Trouble.Lasting, Trouble.None], changes);
        }
        using (var store = WorldStore.Open(world)) Assert.Equal(Bytes(2), store.Read(RecordKind.Chunk, 2));
    }

    /// <summary>A file in use must not hold up the game at every single save.</summary>
    [Fact]
    public void While_the_file_is_busy_only_some_saves_wait_for_it()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world, () => 0);
        using var other = SmallWorldFiles.Connect(world);
        SmallWorldFiles.Run(other, "begin immediate");
        var time = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 200; i++) store.SavePlayer("p" + i, Bytes(i));
        Assert.InRange(time.Elapsed.TotalSeconds, 0, 8);
        Assert.Equal(Bytes(199), store.Player("p199"));
    }

    [Fact]
    public void Damage_far_away_does_not_stop_saving()
    {
        string world = files.Make("world");
        long damaged = SmallWorldFiles.Chunk(1, 0);
        using (var store = WorldStore.Open(world))
        {
            using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=$1", damaged);
            Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, damaged));
            store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
            Assert.Equal(Trouble.Damaged, store.State);
        }
        Assert.Contains("mf_chunk " + damaged, Assert.Single(WorldCheck.Check(world).Problems));
        using var after = SmallWorldFiles.Connect(world);
        Assert.Equal(Bytes(1), SmallWorldFiles.Run(after, "select data from mf_chunk where position=1"));
    }

    /// <summary>Saving over a damaged record must not make the world look sound if anything else is wrong.</summary>
    [Fact]
    public void A_damaged_list_stops_all_saving()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world))
        {
            using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_list set bits=zeroblob(128)");
            Assert.Throws<WorldDamagedException>(() => store.Save(RecordKind.Chunk, [(SmallWorldFiles.Chunk(1, 0), Bytes(1))]));
            Assert.Equal(Trouble.Stopped, store.State);
            Assert.Throws<WorldDamagedException>(() => store.SavePlayer("player1", Bytes(1)));
            Assert.Throws<WorldDamagedException>(() => store.Read(RecordKind.Chunk, 1));
        }
        // The damage is only in the log so far.
        Assert.Equal(Verdict.BadLog, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void A_world_with_damage_does_not_open()
    {
        string world = files.Make("world");
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        byte[] before = SmallWorldFiles.Read(world);
        Assert.Equal(Verdict.Damaged, Assert.Throws<WorldRefusedException>(() => WorldStore.Open(world)).Result.Verdict);
        Assert.Equal(before, SmallWorldFiles.Read(world));
    }

    [Fact]
    public void A_world_that_may_not_be_written_does_not_open()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;
        string world = files.Make("world");
        File.SetUnixFileMode(world, UnixFileMode.UserRead);
        Assert.Equal(Verdict.Unavailable, Assert.Throws<WorldRefusedException>(() => WorldStore.Open(world)).Result.Verdict);
    }

    /// <summary>Old worlds can hold a player with the number zero, or the same player twice.</summary>
    [Fact]
    public void Odd_player_rows_are_changed_not_added()
    {
        string world = files.At("world");
        using (var connection = SmallWorldFiles.Connect(world))
        {
            WorldLayout.Create(connection);
            long total = (long)SmallWorldFiles.Run(connection, "select total from mf_state")!;
            SmallWorldFiles.Run(connection, "update mf_state set writer=1");
            foreach (var (number, uid) in new[] { (0, "zero"), (4, "twice"), (7, "twice") })
            {
                long sum = WorldLayout.PlayerSum(number, uid, Bytes(number));
                SmallWorldFiles.Run(connection, "insert into playerdata values($1,$2,$3)", number, uid, Bytes(number));
                SmallWorldFiles.Run(connection, "insert into mf_player values($1,$2)", number, sum);
                total = unchecked(total + sum);
            }
            SmallWorldFiles.Run(connection, "update mf_state set writer=0, total=$1", total);
        }
        using (var store = WorldStore.Open(world))
        {
            Assert.Equal(Bytes(4), store.Player("twice"));
            store.SavePlayer("zero", Bytes(50));
            store.SavePlayer("twice", Bytes(51));
            Assert.Equal(Bytes(50), store.Player("zero"));
            Assert.Equal(Bytes(51), store.Player("twice"));
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        using var after = SmallWorldFiles.Connect(world);
        Assert.Equal(3L, SmallWorldFiles.Run(after, "select count(*) from playerdata"));
    }

    [Fact]
    public void Ten_threads_saving_and_reading_leave_a_sound_world()
    {
        string world = files.At("world");
        var errors = new List<Exception>();
        using (var store = WorldStore.CreateNew(world))
        {
            var threads = Enumerable.Range(0, 10).Select(t => new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 200; i++)
                    {
                        var kind = (RecordKind)(i % 3);
                        store.Save(kind, [(t * 100 + i % 7, Bytes(t * 1000 + i)), (t * 100 + 50, i % 2 == 0 ? null : Bytes(i))]);
                        Assert.Equal(Bytes(t * 1000 + i), store.Read(kind, t * 100 + i % 7));
                        if (i % 10 == 0) store.SavePlayer("p" + t, Bytes(t * 1000 + i));
                    }
                }
                catch (Exception e) { lock (errors) errors.Add(e); }
            })).ToList();
            threads.ForEach(thread => thread.Start());
            threads.ForEach(thread => thread.Join());
        }
        Assert.Empty(errors);
        Assert.Empty(WorldCheck.Check(world).Problems);
        using var again = WorldStore.Open(world);
        for (int t = 0; t < 10; t++)
        {
            Assert.Equal(Bytes(t * 1000 + 190), again.Player("p" + t));
            Assert.Equal(Bytes(t * 1000 + 199), again.Read(RecordKind.MapChunk, t * 100 + 199 % 7));
        }
    }

    /// <summary>A new save must not hide that the old record was lost.</summary>
    [Theory]
    [InlineData("delete from mf_mapregion where position=1")]
    [InlineData("update mf_mapregion set sum=null where position=1")]
    public void Saving_over_a_lost_record_does_not_hide_the_loss(string sql)
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        SmallWorldFiles.WriteImpossible(world, "mf_mapregion", sql);
        Assert.Throws<WorldDamagedException>(() => store.Save(RecordKind.MapRegion, [(1, Bytes(1))]));
        Assert.Equal(Trouble.Stopped, store.State);
    }

    /// <summary>A broken index can lead to the row of someone else.</summary>
    [Fact]
    public void A_player_never_gets_the_row_of_another()
    {
        string world = files.Make("world"), uid;
        using var store = WorldStore.Open(world);
        using (var other = SmallWorldFiles.Connect(world))
        {
            uid = (string)SmallWorldFiles.Run(other, "select playeruid from playerdata order by playerid limit 1")!;
            SmallWorldFiles.Run(other, "update mf_state set writer=1");
            SmallWorldFiles.Run(other, "update playerdata set playeruid='someone else' where playeruid=$1", uid);
            SmallWorldFiles.Run(other, "update playerdata set playeruid=$1 where playerid=(select max(playerid) from playerdata)", uid);
            SmallWorldFiles.Run(other, "update mf_state set writer=0");
        }
        Assert.Throws<WorldDamagedException>(() => store.SavePlayer(uid, Bytes(1)));
    }

    /// <summary>If the end of a step fails, it can be in the file all the same, and is done again.</summary>
    [Fact]
    public void Deleting_a_player_who_is_gone_already_is_no_damage()
    {
        string world = files.At("world");
        using var store = WorldStore.CreateNew(world);
        long empty;
        using (var other = SmallWorldFiles.Connect(world)) empty = (long)SmallWorldFiles.Run(other, "select total from mf_state")!;
        store.SavePlayer("a", Bytes(1));
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, $"begin immediate; update mf_state set writer=1; delete from playerdata; delete from mf_player; update mf_state set writer=0, total={empty}; commit");
        }
        store.SavePlayer("a", null);
        Assert.Equal(Trouble.None, store.State);
        Assert.Null(store.Player("a"));
        store.SavePlayer("a", Bytes(2));
        Assert.Equal(Bytes(2), store.Player("a"));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void What_is_read_while_it_waits_can_be_changed_without_harm()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "begin immediate");
            store.Save(RecordKind.Chunk, [(1, Bytes(1))]);
            store.SavePlayer("a", Bytes(2));
            store.SaveGameData(Bytes(3));
            Array.Clear(store.Read(RecordKind.Chunk, 1)!);
            Array.Clear(store.Player("a")!);
            Array.Clear(store.GameData()!);
            SmallWorldFiles.Run(other, "rollback");
        }
        store.Retry();
        Assert.Equal(Bytes(1), store.Read(RecordKind.Chunk, 1));
        Assert.Equal(Bytes(2), store.Player("a"));
        Assert.Equal(Bytes(3), store.GameData());
    }

    [Fact]
    public void A_save_that_threw_is_not_read_back()
    {
        string world = files.Make("world");
        using var store = WorldStore.Open(world);
        SmallWorldFiles.WriteImpossible(world, "mf_mapregion", "delete from mf_mapregion where position=1");
        Assert.Throws<WorldDamagedException>(() => store.Save(RecordKind.MapRegion, [(1, Bytes(1)), (40, Bytes(2))]));
        Assert.Null(store.Read(RecordKind.MapRegion, 40));
    }

    [Fact]
    public void A_question_without_a_name_is_an_error_not_a_new_player()
    {
        using var store = WorldStore.Open(files.Make("world"));
        Assert.Throws<ArgumentNullException>(() => store.Player(null!));
    }

    /// <summary>SQLite would apply it to the new world.</summary>
    [Theory]
    [InlineData("-wal")]
    [InlineData("-journal")]
    public void A_new_world_does_not_go_beside_the_rest_of_another(string rest)
    {
        string world = files.At("world");
        File.WriteAllBytes(world + rest, Bytes(1));
        Assert.Throws<IOException>(() => WorldStore.CreateNew(world));
        Assert.False(File.Exists(world));
    }

    /// <summary>The log lies beside the real file, not beside the link.</summary>
    [Fact]
    public void A_world_behind_a_link_is_the_same_world()
    {
        string world = files.Make("world"), link = files.At("link");
        File.CreateSymbolicLink(link, world);
        using (var store = WorldStore.Open(link))
        {
            for (int i = 0; i < 5; i++) store.SavePlayer("a", Bytes(i, 9000));
            Assert.True(store.LogSize > 0);
        }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(link).Verdict);
        SmallWorldFiles.Flip(world + "-wal", 40);
        Assert.Equal(Verdict.DamagedLog, WorldCheck.Check(link).Verdict);
    }

    /// <summary>Closing leaves a file that says it has no log. SQLite applies one all the same.</summary>
    [Fact]
    public void A_closed_world_beside_the_log_of_an_older_time_does_not_open()
    {
        string world = files.Make("world"), older = files.At("older");
        using (var store = WorldStore.Open(world)) store.Close();
        using (var store = WorldStore.Open(world))
        {
            store.SavePlayer("a", Bytes(1, 9000));
            File.Copy(world + "-wal", older);
            store.SavePlayer("b", Bytes(2, 90_000));
            store.Save(RecordKind.MapRegion, [(1, Bytes(3, 90_000))]);
            Assert.True(store.Close());
        }
        File.Copy(older, world + "-wal");
        byte[] before = SmallWorldFiles.Read(world);
        Assert.NotEqual(Verdict.Sound, Assert.Throws<WorldRefusedException>(() => WorldStore.Open(world)).Result.Verdict);
        Assert.Equal(before, SmallWorldFiles.Read(world));
        Assert.Equal(SmallWorldFiles.Read(older), SmallWorldFiles.Read(world + "-wal"));
    }
}
