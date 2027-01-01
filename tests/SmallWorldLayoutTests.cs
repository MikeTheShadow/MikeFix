using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Vintagestory.API.MathTools;
using Vintagestory.Common.Database;
using Xunit;

namespace MikeFix.Tests;

public sealed class SmallWorldLayoutTests : IDisposable
{
    internal sealed class NoLog : Vintagestory.API.Common.LoggerBase
    {
        protected override void LogImpl(Vintagestory.API.Common.EnumLogType logType, string format, params object[] args) { }
    }

    readonly SqliteConnection world = SmallWorldFiles.Connect(":memory:");
    public SmallWorldLayoutTests() => WorldLayout.Create(world);
    public void Dispose() => world.Dispose();
    object? Run(string sql) => SmallWorldFiles.Run(world, sql);

    /// <summary>The game takes "no such record" for land it still has to make, so it must not get that answer.</summary>
    [Theory]
    [InlineData("select count(*) from chunk")]
    [InlineData("select data from chunk")]
    [InlineData("select position from chunk where position=5")]
    [InlineData("select data from mapchunk where position=5")]
    [InlineData("select position from mapregion")]
    [InlineData("select exists(select 1 from mapregion)")]
    public void Reading_without_us_is_an_error(string sql) => Assert.Throws<SqliteException>(() => Run(sql));

    [Theory]
    [InlineData("insert or replace into gamedata (savegameid, data) values (1, x'00')")]
    [InlineData("insert into playerdata (playeruid, data) values ('a', x'00')")]
    [InlineData("insert or replace into chunk (position, data) values (1, x'00')")]
    [InlineData("insert or replace into mapchunk (position, data) values (1, x'00')")]
    [InlineData("insert or replace into mapregion (position, data) values (1, x'00')")]
    [InlineData("insert or replace into stagechunk (position, data) values (1, x'00')")]
    [InlineData("insert or replace into stagemapchunk (position, data) values (1, x'00')")]
    [InlineData("insert or replace into stagemapregion (position, data) values (1, x'00')")]
    public void Writing_without_us_names_the_mod(string sql) => Assert.Contains(WorldLayout.LockMessage, Assert.Throws<SqliteException>(() => Run(sql)).Message);

    [Theory]
    [InlineData("delete from playerdata where playeruid='a'")]
    [InlineData("update playerdata set data=x'01' where playeruid='a'")]
    [InlineData("update gamedata set data=x'01'")]
    [InlineData("delete from gamedata")]
    public void Changing_what_is_there_without_us_names_the_mod(string sql)
    {
        Run("update mf_state set writer=1");
        Run("insert into playerdata (playeruid, data) values ('a', x'00')");
        Run("insert into gamedata (savegameid, data) values (1, x'00')");
        Run("update mf_state set writer=0");
        Assert.Contains(WorldLayout.LockMessage, Assert.Throws<SqliteException>(() => Run(sql)).Message);
    }

    /// <summary>Without its row the views would be empty, and the game would make new land.</summary>
    [Theory]
    [InlineData("delete from mf_state")]
    [InlineData("update mf_state set lock='1'")]
    [InlineData("update mf_state set writer=2")]
    [InlineData("update mf_state set total=0.5")]
    [InlineData("insert or replace into mf_state values(2,1,0,0,0,zeroblob(16),'needs MikeFix')")]
    [InlineData("insert into mf_list values(1,x'00',1)")]
    public void The_lock_itself_cannot_be_opened_by_mistake(string sql) => Assert.Throws<SqliteException>(() => Run(sql));

    /// <summary>The game prepares these while it opens a world, before any mod is loaded. If that failed, the world would look broken.</summary>
    [Theory]
    [InlineData("INSERT OR REPLACE INTO chunk (position, data) VALUES (@position,@data)")]
    [InlineData("INSERT OR REPLACE INTO mapchunk (position, data) VALUES (@position,@data)")]
    [InlineData("INSERT OR REPLACE INTO mapregion (position, data) VALUES (@position,@data)")]
    [InlineData("SELECT data FROM chunk WHERE position=@position")]
    [InlineData("SELECT position FROM mapchunk WHERE position=@position")]
    [InlineData("SELECT data FROM mapregion WHERE position=@position")]
    [InlineData("SELECT data FROM stagechunk WHERE position=@position")]
    [InlineData("INSERT OR REPLACE INTO stagemapregion (position, data) VALUES (@position,@data)")]
    [InlineData("INSERT OR REPLACE INTO chunk (position, data) SELECT position, data FROM stagechunk; DELETE FROM stagechunk;")]
    public void The_commands_of_the_game_can_be_prepared(string sql)
    {
        using var command = world.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@position", 5);
        if (sql.Contains("@data")) command.Parameters.AddWithValue("@data", new byte[1]);
        command.Prepare();
    }

    [Theory]
    [InlineData("CREATE TABLE IF NOT EXISTS chunk (position integer PRIMARY KEY, data BLOB);")]
    [InlineData("CREATE TABLE IF NOT EXISTS gamedata (savegameid integer PRIMARY KEY, data BLOB);")]
    [InlineData("CREATE TABLE IF NOT EXISTS playerdata (playeruid TEXT PRIMARY KEY, data BLOB);")]
    [InlineData("CREATE TABLE IF NOT EXISTS stagechunk (position integer PRIMARY KEY, data BLOB);")]
    public void The_game_creating_its_tables_changes_nothing(string sql)
    {
        Run(sql);
        Assert.Null(WorldLayout.Unexpected(world, null));
    }

    /// <summary>
    /// The game does this with every world, before any mod is loaded. An error there and no small world would open; and whatever it wrote would lie in front of
    /// our check, over what may still be saved of a damaged log.
    /// </summary>
    [Fact]
    public void The_game_opening_a_small_world_leaves_every_byte()
    {
        using var files = new SmallWorldFiles();
        string path = files.Make("world.vcdbs"), error = "";
        string copy = files.At("copy.vcdbs");
        using (var open = WorldStore.Open(path))
        {
            open.SavePlayer("new", [1]);
            System.IO.File.Copy(path, copy);
            System.IO.File.Copy(path + "-wal", copy + "-wal");
        }
        byte[] before = SmallWorldFiles.Read(copy), log = SmallWorldFiles.Read(copy + "-wal");
        Assert.NotEmpty(log);
        using (var game = new SQLiteDbConnectionv2(new NoLog()))
        {
            Assert.True(game.OpenOrCreate(copy, ref error, true, true, false), error);
            Assert.NotNull(game.GetGameData());
            game.ClearStageData();
            game.TryMigrate();
            Assert.Null(game.GetStageChunk(0));
            Assert.ThrowsAny<SqliteException>(() => game.GetChunk(0));
            Assert.ThrowsAny<SqliteException>(() => game.SetStageChunks([new DbChunk(new ChunkPos(1, 0, 1, 0), [1])]));
            Assert.Equal(before, SmallWorldFiles.Read(copy));
            Assert.Equal(log, SmallWorldFiles.Read(copy + "-wal"));
        }
        using var again = WorldStore.Open(copy);
        Assert.Equal([1], again.Player("new"));
    }

    /// <summary>Two different places must not add up to the same text.</summary>
    [Fact]
    public void Odd_names_cannot_imitate_another_place()
    {
        byte[] inner = [1, 2, 0, 0, 0, 0, 0, 0, 0, 1, 7];
        Assert.NotEqual(WorldLayout.PlayerSum("a", [0, 0, 0, 0, 0, 0, 0, 0, 1, 7]), WorldLayout.PlayerSum("a\0\0\0\0\0\0\0\0\u0001", [7]));
        Assert.NotEqual(WorldLayout.Sum("a", 1, inner), WorldLayout.Sum("a\0", 1, inner));
    }

    [Fact]
    public void Nothing_and_zero_bytes_have_different_sums() => Assert.NotEqual(WorldLayout.Sum("mf_chunk", 1, null), WorldLayout.Sum("mf_chunk", 1, []));

    [Fact]
    public void The_same_bytes_elsewhere_have_another_sum()
    {
        byte[] data = [1, 2, 3];
        Assert.NotEqual(WorldLayout.Sum("mf_chunk", 1, data), WorldLayout.Sum("mf_chunk", 2, data));
        Assert.NotEqual(WorldLayout.Sum("mf_chunk", 1, data), WorldLayout.Sum("mf_mapchunk", 1, data));
    }

    /// <summary>Files have to stay readable: this number must never change.</summary>
    [Fact]
    public void The_sum_is_the_one_in_the_files() => Assert.Equal(-7442895581306621420L, WorldLayout.Sum("mf_chunk", 0x0102030405060708, [9, 10]));

    [Fact]
    public void Every_position_has_a_place_of_its_own_in_the_list()
    {
        var places = new HashSet<(long, int)>();
        int[] corners = [0, 1, 31, 32, 63, (1 << 21) - 1, 1 << 21, (1 << 22) - 1];
        int count = 0;
        foreach (int x in corners)
        foreach (int z in corners)
        foreach (int dimension in new[] { 0, 1, 31, 32, 1023 })
        {
            foreach (int y in new[] { 0, 1, 255, 511 }) Add(RecordKind.Chunk, (long)ChunkPos.ToChunkIndex(x, y, z, dimension));
            Add(RecordKind.MapChunk, (long)ChunkPos.ToChunkIndex(x, 0, z, dimension));
            Add(RecordKind.MapRegion, (long)ChunkPos.ToChunkIndex(x, 0, z, dimension));
        }
        Assert.Equal(count, places.Count);

        void Add(RecordKind kind, long position)
        {
            Assert.True(WorldLayout.Fits(kind, position));
            var place = WorldLayout.InList(kind, position);
            Assert.InRange(place.bit, 0, 1023);
            Assert.Equal((kind, position), WorldLayout.FromList(place.key, place.bit));
            places.Add(place);
            count++;
        }
    }

    [Fact]
    public void Positions_the_list_cannot_hold_do_not_fit()
    {
        Assert.False(WorldLayout.Fits(RecordKind.Chunk, -1));
        Assert.False(WorldLayout.Fits(RecordKind.MapChunk, 1L << 54));
        Assert.False(WorldLayout.Fits(RecordKind.MapRegion, 1L << 54));
        Assert.True(WorldLayout.Fits(RecordKind.Chunk, long.MaxValue));
    }

    [Fact]
    public void A_player_has_another_sum_under_another_name()
    {
        byte[] data = [1];
        long sum = WorldLayout.PlayerSum("a", data);
        Assert.Equal(sum, WorldLayout.PlayerSum("a", data));
        Assert.NotEqual(sum, WorldLayout.PlayerSum("b", data));
        Assert.NotEqual(sum, WorldLayout.PlayerSum("a", null));
    }

    [Fact]
    public void An_untouched_layout_is_as_expected() => Assert.Null(WorldLayout.Unexpected(world, null));

    [Theory]
    [InlineData("create table extra(a)", "extra")]
    [InlineData("alter table playerdata add column more", "playerdata")]
    [InlineData("drop trigger mf_lock_gamedata_update", "mf_lock_gamedata_update")]
    [InlineData("drop table stagechunk", "stagechunk")]
    [InlineData("drop trigger mf_lock_stagechunk_insert", "mf_lock_stagechunk_insert")]
    [InlineData("drop table mf_list", "mf_list")]
    [InlineData("drop table mf_player", "mf_player")]
    public void A_changed_layout_is_noticed(string sql, string name)
    {
        Run(sql);
        Assert.Contains(name, WorldLayout.Unexpected(world, null));
    }

    /// <summary>Copies of a world share it, other worlds don't, whatever they are called.</summary>
    [Fact]
    public void Each_world_has_a_number_of_its_own()
    {
        using var files = new SmallWorldFiles();
        byte[] Number(string world)
        {
            using var connection = SmallWorldFiles.Connect(world);
            return (byte[])SmallWorldFiles.Run(connection, "select world from mf_state")!;
        }
        string one = files.Make("one"), other = files.Make("other");
        Assert.Equal(16, Number(one).Length);
        Assert.NotEqual(Number(one), Number(other));
        using (var store = WorldStore.Open(one)) store.CopyTo(files.At("copy"));
        Assert.Equal(Number(one), Number(files.At("copy")));
    }

    [Fact]
    public void Damage_to_the_number_of_a_world_is_found()
    {
        using var files = new SmallWorldFiles();
        string world = files.Make("world");
        using (var connection = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(connection, "update mf_state set world=zeroblob(16)");
        Assert.Equal(Verdict.Damaged, WorldCheck.Check(world).Verdict);
    }
}
