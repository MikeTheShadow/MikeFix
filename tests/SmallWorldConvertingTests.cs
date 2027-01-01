using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Reflection;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using MikeFix.SmallWorlds.Outside;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Xunit;

namespace MikeFix.Tests;

/// <summary>From the format of the game to a small world and back. Both ways nothing may be missing, and the old world has to stay.</summary>
public sealed class SmallWorldConvertingTests : IDisposable
{
    const string Version = "1.23.0-rc.1";

    sealed class NoLog : LoggerBase
    {
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) { }
    }

    readonly SmallWorldFiles files = new();
    readonly NoLog log = new();
    public void Dispose() => files.Dispose();

    string World => files.At("world.vcdbs");

    /// <summary>As the game makes it, with its own code.</summary>
    /// <param name="columns">Complete ones. There is odd land besides</param>
    void MakePlain(int columns = 30, bool odd = true)
    {
        string error = "";
        using (var game = new SQLiteDbConnectionv2(log))
        {
            Assert.True(game.OpenOrCreate(World, ref error, true, true, false), error);
            game.StoreGameData([1, 2, 3]);
            foreach (string uid in new[] { "a", "gone", "b", "last" }) game.SetPlayerData(uid, SmallWorldFiles.Bytes(uid.Length, 300));
        }
        using var plain = SmallWorldFiles.Connect(World);
        SmallWorldFiles.Run(plain, "delete from playerdata where playeruid in ('gone', 'last')");
        SmallWorldFiles.Run(plain, "begin");
        void Put(string table, long position, byte[] data) => SmallWorldFiles.Run(plain, $"insert into {table} values($1,$2)", position, data);
        for (int i = 0; i < columns; i++)
        {
            long column = 900 + i % 20 | (long)(40 + i / 20) << 27;
            var (map, chunks) = PackedSamples.Column(i, i % 10 == 9 ? SampleKind.Noise : SampleKind.Ordinary, 1 + i % 3);
            Put("mapchunk", column, map);
            for (int y = 0; y < chunks.Length; y++) Put("chunk", WorldLayout.At(column, y), chunks[y]);
        }
        for (int i = 0; i < 4; i++) Put("mapregion", i, SmallWorldPackedRegionTests.Region(i));
        if (odd)
        {
            // Only a chunk, only a map chunk, a gap, another dimension, records no codec understands, and one without a byte.
            Put("chunk", 5, PackedSamples.Column(1, SampleKind.Air, 1).chunks[0]);
            Put("mapchunk", 6, PackedSamples.Column(1, SampleKind.Air, 1).mapChunk);
            Put("mapchunk", 7, [8, 1]);
            Put("chunk", 7, [8, 1]);
            Put("chunk", WorldLayout.At(7, 5), [8, 1]);
            Put("chunk", 8 | 1L << 22, [8, 1]);
            Put("mapchunk", 9, SmallWorldFiles.Bytes(9, 500));
            Put("chunk", 9, []);
            Put("mapregion", 9, SmallWorldFiles.Bytes(10, 500));
        }
        SmallWorldFiles.Run(plain, "commit");
    }

    static readonly string[] tables = ["chunk", "mapchunk", "mapregion", "gamedata", "playerdata"];

    /// <summary>Everything in a world of the game.</summary>
    static List<string> Content(string world)
    {
        var lines = new List<string>();
        using var plain = SmallWorldFiles.Connect(world);
        foreach (var table in tables)
        {
            using var command = plain.CreateCommand();
            command.CommandText = $"select * from {table} order by 1";
            using var row = command.ExecuteReader();
            while (row.Read()) lines.Add(table + " " + string.Join(" ", Enumerable.Range(0, row.FieldCount).Select(i => row[i] is byte[] bytes ? Convert.ToHexString(bytes) : row[i].ToString())));
        }
        return lines;
    }

    /// <summary>Without what SQLite leaves after reading: an empty log and its index.</summary>
    string[] Beside() => [.. Directory.GetFiles(files.Folder).Where(file => new FileInfo(file).Length > 0 && !file.EndsWith("-shm")).Select(file => Path.GetFileName(file)!).Order()];

    [Theory]
    [InlineData(30, true)]
    [InlineData(30, false)]
    [InlineData(1, false)]
    [InlineData(0, true)]
    [InlineData(0, false)]
    public void There_and_back_it_is_the_same_world(int columns, bool odd)
    {
        MakePlain(columns, odd);
        var before = Content(World);
        byte[] bytes = SmallWorldFiles.Read(World);
        var made = Ways.ToSmall(World);
        Assert.Equal(before.Count, made);
        Assert.Equal(bytes, SmallWorldFiles.Read(World));
        string old = Exchange.Put(World, "before-mikefix");
        Assert.Equal(before, Content(old));
        var result = WorldCheck.Check(World, deep: true);
        Assert.Empty(result.Problems);
        using (var small = SmallWorldFiles.Connect(World))
        {
            // The one of which nothing is understood and the map chunk without chunks are packed as well, but as a whole.
            Assert.Equal((long)columns + (odd ? 2 : 0), SmallWorldFiles.Run(small, "select count(*) from mf_column"));
            Assert.Equal(odd ? 5L : 4L, SmallWorldFiles.Run(small, "select count(*) from mf_region"));
            Assert.Equal(odd ? 4L : 0L, SmallWorldFiles.Run(small, "select count(*) from mf_chunk"));
        }
        if (columns == 30) Assert.True(new FileInfo(World).Length < new FileInfo(old).Length * 0.8);
        Assert.Equal(made, Ways.ToNormal(World));
        Exchange.Put(World, "small");
        Assert.Equal(before, Content(World));
    }

    /// <summary>Killed after the last save, as hosts do it.</summary>
    [Fact]
    public void What_is_only_in_the_log_comes_along()
    {
        MakePlain();
        using var plain = SmallWorldFiles.Connect(World);
        SmallWorldFiles.Run(plain, "pragma journal_mode=wal");
        SmallWorldFiles.Run(plain, "update playerdata set data=x'aabb' where playeruid='b'");
        string copy = files.At("copy.vcdbs");
        File.Copy(World, copy);
        File.Copy(World + "-wal", copy + "-wal");
        Ways.ToSmall(copy);
        string old = Exchange.Put(copy, "before-mikefix");
        Assert.True(File.Exists(old + "-wal"));
        using var store = WorldStore.Open(copy);
        Assert.Equal([0xAA, 0xBB], store.Player("b"));
    }

    [Theory]
    [InlineData("create table extra(a)", "extra")]
    [InlineData("create index extra on chunk(data)", "extra")]
    [InlineData("alter table chunk add column more", "chunk")]
    [InlineData("insert into gamedata values(2, x'01')", "gamedata")]
    [InlineData("insert into chunk values(77, null)", "chunk 77")]
    [InlineData("insert into chunk values(77, 'text')", "chunk 77")]
    [InlineData("insert into chunk values(-5, x'01')", "chunk -5")]
    [InlineData("insert into mapchunk values(18014398509481985, x'01')", "mapchunk 18014398509481985")]
    [InlineData("insert into playerdata values('x', null)", "player")]
    [InlineData("drop table mapregion", "mapregion")]
    public void What_is_not_known_is_left_alone(string sql, string why)
    {
        MakePlain(3);
        using (var plain = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(plain, sql);
        byte[] before = SmallWorldFiles.Read(World);
        Assert.Contains(why, Assert.Throws<NotPossibleException>(() => Ways.ToSmall(World)).Message);
        Assert.Contains(why, Ways.WhyNotSmall(World));
        Assert.Equal(before, SmallWorldFiles.Read(World));
        Assert.Equal(["world.vcdbs"], Beside());
    }

    /// <summary>The game makes the table of players anew in a world from before 1.23, so its text looks different from then on.</summary>
    [Fact]
    public void A_world_from_an_older_version_can_be_made_small_once_the_game_has_opened_it()
    {
        MakePlain(3);
        using (var plain = SmallWorldFiles.Connect(World))
        {
            foreach (var sql in new[] { "create table old as select * from playerdata", "drop table playerdata", "drop table stagechunk", "drop table stagemapchunk", "drop table stagemapregion",
                "CREATE TABLE playerdata (playerid integer PRIMARY KEY AUTOINCREMENT, playeruid TEXT, data BLOB)", "CREATE INDEX index_playeruid on playerdata(playeruid)",
                "insert into playerdata(playeruid, data) select playeruid, data from old", "drop table old" }) SmallWorldFiles.Run(plain, sql);
        }
        Assert.Contains("older version", Assert.Throws<NotPossibleException>(() => Ways.ToSmall(World)).Message);

        string error = "";
        using (var game = new SQLiteDbConnectionv2(log)) Assert.True(game.OpenOrCreate(World, ref error, true, true, false), error);
        var before = Content(World);
        Ways.ToSmall(World);
        Exchange.Put(World, "before-mikefix");
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
        Ways.ToNormal(World);
        Exchange.Put(World, "small");
        Assert.Equal(before, Content(World));
        Assert.Null(Ways.WhyNotSmall(World));
    }

    /// <summary>Killed before the next save. The game forgets this land as well when it opens the world.</summary>
    [Fact]
    public void Land_that_was_only_unloaded_when_the_game_was_killed_is_left_out()
    {
        MakePlain(3);
        var before = Content(World);
        using (var plain = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(plain, "insert into stagechunk select position, x'01' from chunk");
        Ways.ToSmall(World);
        Exchange.Put(World, "before-mikefix");
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
        Ways.ToNormal(World);
        Exchange.Put(World, "small");
        Assert.Equal(before, Content(World));
    }

    [Fact]
    public void A_damaged_a_small_and_an_open_world_are_left_alone()
    {
        MakePlain(3);
        Assert.Null(Ways.WhyNotSmall(World));
        using (var plain = SmallWorldFiles.Connect(World))
        {
            SmallWorldFiles.Run(plain, "pragma journal_mode=wal");
            SmallWorldFiles.Run(plain, "select count(*) from chunk");
            Assert.Contains("in use", Assert.Throws<NotPossibleException>(() => Ways.ToSmall(World)).Message);
        }
        File.Copy(World, files.At("damaged.vcdbs"));
        using (var stream = File.OpenWrite(files.At("damaged.vcdbs")))
        {
            stream.Position = 4096 * 3;
            stream.Write(new byte[4096 * 2]);
        }
        Assert.Throws<NotPossibleException>(() => Ways.ToSmall(files.At("damaged.vcdbs")));
        Ways.ToSmall(World);
        Exchange.Put(World, "before-mikefix");
        Assert.Contains("small already", Assert.Throws<NotPossibleException>(() => Ways.ToSmall(World)).Message);
    }

    /// <summary>Somebody with a big world and little room is the one who needs a small world the most.</summary>
    [Fact]
    public void Making_it_small_needs_a_fraction_of_the_room_of_the_world()
    {
        const long GB = 1L << 30;
        // Only its size counts here, and it takes no room itself.
        using (var file = File.Create(World)) file.SetLength(20 * GB);
        Assert.Null(Ways.NoRoomToChange(World, true, _ => 6 * GB));
        Assert.Contains("free", Ways.NoRoomToChange(World, true, _ => 4 * GB));
        SafeFiles.WithoutLinks = true;
        // There, the old world has to be copied.
        try { Assert.Contains("free", Ways.NoRoomToChange(World, true, _ => 20 * GB)); }
        finally { SafeFiles.WithoutLinks = false; }
        // Back to a normal world, the new file is never smaller than the small one.
        Assert.Contains("free", Ways.NoRoomToChange(World, false, _ => 19 * GB));
        Assert.Null(Ways.NoRoomToChange(World, false, _ => 21 * GB));
    }

    /// <summary>How small it gets is only known in the end. The disk is never filled to the last byte: the game and others write there as well.</summary>
    [Fact]
    public void If_the_room_runs_out_while_it_is_made_small_nothing_has_changed()
    {
        MakePlain(30, odd: false);
        var before = Exchange.StateOf(World);
        var there = Directory.GetFiles(files.Folder).Order().ToArray();
        int asked = 0;
        Assert.Contains("free", Assert.Throws<NotPossibleException>(() => Ways.ToSmall(World, freeOn: _ => asked++ == 0 ? 1L << 40 : 10 << 20)).Message);
        Assert.True(asked > 1);
        Assert.Equal(before, Exchange.StateOf(World));
        // Looking into a world leaves an empty log and an index of SQLite beside it.
        Assert.Equal(there, Directory.GetFiles(files.Folder).Where(file => !(file.EndsWith("-wal") && new FileInfo(file).Length == 0) && !file.EndsWith("-shm")).Order());
    }

    /// <summary>Not only land takes room: some mods keep a lot with each player.</summary>
    [Fact]
    public void The_room_is_looked_at_whatever_is_written()
    {
        MakePlain(3, odd: false);
        using (var plain = SmallWorldFiles.Connect(World))
            for (int i = 0; i < 4; i++) SmallWorldFiles.Run(plain, $"insert into playerdata(playeruid, data) values('big{i}', randomblob(20000000))");
        int little = 0, much = 0;
        Ways.ToSmall(World, freeOn: _ => { much++; return 1L << 40; });
        Exchange.RemovePrepared(World);
        using (var plain = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(plain, "delete from playerdata where playeruid like 'big%'");
        Ways.ToSmall(World, freeOn: _ => { little++; return 1L << 40; });
        Assert.True(much >= little + 4, $"asked {little} times, and {much} times with 80 MB more");
    }

    /// <summary>It is several times as big as the small one. That is said before anything is written, and not by a full disk.</summary>
    [Fact]
    public void Turning_back_knows_how_much_room_the_normal_world_needs()
    {
        MakePlain(30, odd: false);
        long big = new FileInfo(World).Length;
        Ways.ToSmall(World);
        Exchange.Put(World, "before-mikefix");
        long small = new FileInfo(World).Length;
        Assert.True(big > small * 1.5);
        Assert.Contains("free", Assert.Throws<NotPossibleException>(() => Ways.ToNormal(World, _ => big * 3 / 4 + (16 << 20))).Message);
        Assert.False(File.Exists(World + Exchange.New));
        Ways.ToNormal(World, _ => big * 3 / 2 + (16 << 20));
        Assert.True(File.Exists(World + Exchange.New));
    }

    // ---- the wish, and the next start

    GameDatabase Opened()
    {
        var database = new GameDatabase(log);
        Assert.True(database.OpenConnection(World, 2, true, false));
        return database;
    }

    static object Inside(GameDatabase database) => AccessTools.Field(typeof(GameDatabase), "connection").GetValue(database)!;

    readonly List<string> told = [];

    /// <summary>What happens before the first save of the game.</summary>
    string? Start(GameDatabase database, out SmallWorldConnection? small, string id = "id", bool allowed = true, string version = Version)
    {
        Converting.Begin(database, id, allowed, true, log, told.Add);
        return SmallWorldStart.TakeOver(database, version, log, (_, _) => { }, out small);
    }

    [Fact]
    public void At_the_next_start_the_world_is_small_and_later_a_normal_one_again()
    {
        MakePlain();
        var before = Content(World);
        Wish.Write(World, Aim.Small, "id");
        using (var database = Opened())
        {
            Assert.Null(Start(database, out var small));
            Assert.Same(small, Inside(database));
            Assert.Equal(SmallWorldFiles.Bytes(1, 300), database.GetPlayerData("a"));
            Assert.Contains("world.vcdbs.before-mikefix-1", Assert.Single(told));
        }
        Assert.Equal(["world.vcdbs", "world.vcdbs.before-mikefix-1"], Beside());
        // The next one is an ordinary start.
        using (var database = Opened()) Assert.Null(Start(database, out _));
        Assert.Single(told);

        Wish.Write(World, Aim.Normal, "id");
        // Also if small worlds are off, and with a version of the game that nobody knows.
        using (var database = Opened())
        {
            Assert.Null(Start(database, out var small, allowed: false, version: "9.99.9"));
            Assert.Null(small);
            Assert.IsType<SQLiteDbConnectionv2>(Inside(database));
            database.SetPlayerData("a", [7]);
            Assert.Equal([7], database.GetPlayerData("a"));
            database.SetPlayerData("a", SmallWorldFiles.Bytes(1, 300));
        }
        Assert.Contains("world.vcdbs.small-1", told[1]);
        Assert.Equal(before, Content(World));
    }

    sealed class Cut : Exception;

    /// <summary>
    /// The game is killed at every single step of putting the new file in place, and started again. Either the world opens, or, as long as only the stub is there, the program for outside
    /// finishes it. Nothing is ever left lying about, and the player hears what became of it.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Killed_at_any_step_the_next_start_finishes_it(bool back, bool allowed)
    {
        var outcomes = new HashSet<string>();
        for (int cut = 0; ; cut++)
        {
            foreach (var file in Directory.GetFiles(files.Folder)) File.Delete(file);
            told.Clear();
            MakePlain(3, odd: false);
            var before = Content(World);
            if (back)
            {
                Ways.ToSmall(World);
                File.Move(World + Exchange.New, World, overwrite: true);
            }
            Wish.Write(World, back ? Aim.Normal : Aim.Small, "id", begun: true);
            if (back) Ways.ToNormal(World);
            else Ways.ToSmall(World);
            int step = 0;
            try
            {
                Exchange.Put(World, back ? "small" : "before-mikefix", () =>
                {
                    if (step++ == cut) throw new Cut();
                });
                break;
            }
            catch (Cut) { }

            int starts = 0;
            string at = $"cut before step {cut}";
            bool finished = false;
            while (!finished)
            {
                Assert.True(starts++ < 3, at + ": it never opens");
                using var database = new GameDatabase(log);
                bool opened;
                try { opened = database.OpenConnection(World, 2, true, false); }
                catch (Exception e) when (e is not Cut) { opened = false; }
                if (!opened)
                {
                    // Only the stub: the game says that the world is corrupted, and the text beside it says what to do.
                    Assert.True(File.Exists(Exchange.NoteOf(World)), at);
                    database.Dispose();
                    Exchange.Continue(World);
                    outcomes.Add("stub");
                    continue;
                }
                string? why = Converting.Begin(database, "id", allowed, true, log, told.Add);
                Assert.False(File.Exists(World + Exchange.Note), at + ": still not finished");
                if (why != null)
                {
                    Assert.Contains("again", why);
                    outcomes.Add("again");
                    continue;
                }
                Assert.Null(SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var small));
                Assert.Equal(SmallWorldFiles.Bytes(1, 300), database.GetPlayerData("a"));
                outcomes.Add(small == null ? "normal" : "small");
                finished = true;
            }
            Assert.NotEmpty(told);
            Assert.DoesNotContain(Beside(), name => name.Contains("mikefix-") && !name.Contains("before-mikefix"));
            if (WorldCheck.IsSmallWithoutLog(World))
            {
                Ways.ToNormal(World);
                File.Move(World + Exchange.New, World, overwrite: true);
            }
            Assert.Equal(before, Content(World));
        }
        Assert.Superset(new HashSet<string> { "stub", "normal", "small" }, outcomes);
    }

    /// <summary>
    /// Before MikeFix is asked, the game has read something from whatever lay there: maybe the world without its log, maybe another one. It would save that into the
    /// world that is there afterwards.
    /// </summary>
    [Fact]
    public void A_start_never_goes_on_with_what_was_read_from_another_file()
    {
        string old = files.At("old.vcdbs"), backup = files.At("backup.vcdbs");
        MakePlain(2, odd: false);
        File.Copy(World, backup);
        using (var plain = SmallWorldFiles.Connect(World))
        {
            SmallWorldFiles.Run(plain, "pragma journal_mode=wal");
            SmallWorldFiles.Run(plain, "update playerdata set data=$1 where playeruid='a'", SmallWorldFiles.Bytes(77, 300));
            SmallWorldFiles.Run(plain, "pragma wal_checkpoint(truncate)");
            SmallWorldFiles.Run(plain, "update playerdata set data=$1 where playeruid='a'", SmallWorldFiles.Bytes(88, 300));
            // As after a crash: the newest save is only in the log.
            File.Copy(World, old);
            File.Copy(World + "-wal", old + "-wal");
        }
        int wentOn = 0, again = 0;
        for (int cut = 0; ; cut++)
        {
            foreach (var file in Directory.GetFiles(files.Folder)) if (file != old && file != old + "-wal" && file != backup) File.Delete(file);
            File.Copy(old, World);
            File.Copy(old + "-wal", World + "-wal");
            File.Copy(backup, World + Exchange.New);
            int step = 0;
            try
            {
                Exchange.Put(World, "before", () =>
                {
                    if (step++ == cut) throw new Cut();
                });
                break;
            }
            catch (Cut) { }
            using var database = new GameDatabase(log);
            bool opened;
            try { opened = database.OpenConnection(World, 2, true, false); }
            catch (Exception) { opened = false; }
            if (!opened) continue;
            byte[] seen = database.GetPlayerData("a");
            if (Converting.Begin(database, "id", true, true, log, told.Add) is { } why)
            {
                Assert.Contains("again", why);
                again++;
                continue;
            }
            Assert.True(seen.AsSpan().SequenceEqual(database.GetPlayerData("a")), $"cut before step {cut}: the game has read something else before");
            wentOn++;
        }
        Assert.True(wentOn > 0, $"{wentOn} went on, {again} were to be opened again");
    }

    /// <summary>The new file is in place, but can't be read right now to find that out.</summary>
    [Fact]
    public void If_nobody_knows_what_is_there_now_the_world_is_opened_again()
    {
        MakePlain(2, odd: false);
        Ways.ToSmall(World);
        int step = 0;
        Assert.Throws<Cut>(() => Exchange.Put(World, "before", () =>
        {
            if (step++ == 9) throw new Cut();
        }));
        string? again = null;
        int looks = 0;
        Assert.Throws<IOException>(() => Converting.Finish(World, ref again, file => looks++ == 0 ? Exchange.StateOf(file) : throw new IOException("busy")));
        Assert.Contains("again", again);
    }

    [Fact]
    public void Whoever_was_faster_is_noticed_once_the_lock_is_held()
    {
        MakePlain(2, odd: false);
        var steps = new Action[]
        {
            () => Wish.Write(World, Aim.Small, "id"), () => Wish.Write(World, Aim.Small, "id", begun: true), () => Wish.Write(World, Aim.Normal, "id", begun: true), () => File.WriteAllText(World + Exchange.Note, ""),
            () => File.Delete(World + Exchange.Note), () => File.WriteAllText(World + Wish.Name, "rubbish"),
            () =>
            {
                Ways.ToSmall(World);
                File.Move(World + Exchange.New, World, overwrite: true);
            }
        };
        foreach (var step in steps)
        {
            var before = Converting.Look(World);
            Assert.Equal(before, Converting.Look(World));
            step();
            Assert.NotEqual(before, Converting.Look(World));
        }
    }

    /// <summary>A wish nobody can read must not keep a world closed for ever.</summary>
    [Fact]
    public void An_unreadable_wish_beside_a_cut_off_exchange_does_not_matter()
    {
        MakePlain(2, odd: false);
        Ways.ToSmall(World);
        int step = 0;
        Assert.Throws<Cut>(() => Exchange.Put(World, "before-mikefix", () =>
        {
            if (step++ == 2) throw new Cut();
        }));
        File.WriteAllText(World + Wish.Name, "rubbish");
        using var database = Opened();
        Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add));
        Assert.False(File.Exists(World + Exchange.Note));
        Assert.Single(told);
        Assert.False(File.Exists(World + Wish.Name));
    }

    /// <summary>Another server is at it right now. It would be the worst moment to play in this world.</summary>
    [Fact]
    public void While_another_program_works_on_it_the_world_stays_closed()
    {
        MakePlain(3);
        byte[] before = SmallWorldFiles.Read(World);
        Wish.Write(World, Aim.Small, "id", begun: true);
        using (Exchange.Alone(World))
        using (var database = Opened())
        {
            Assert.Contains("in use", Converting.Begin(database, "id", true, true, log, told.Add));
        }
        Assert.Empty(told);
        Assert.NotNull(Wish.Read(World));
        Assert.Equal(before, SmallWorldFiles.Read(World));
    }

    /// <summary>Whatever asks the game for the name of its world gets the same one as before.</summary>
    [Fact]
    public void A_world_behind_a_link_keeps_its_name()
    {
        if (OperatingSystem.IsWindows()) return;
        MakePlain();
        string link = files.At("link.vcdbs");
        File.CreateSymbolicLink(link, World);
        Wish.Write(link, Aim.Small, "id");
        using var database = new GameDatabase(log);
        Assert.True(database.OpenConnection(link, 2, true, false));
        Assert.Null(Start(database, out var small));
        Assert.NotNull(small);
        Assert.Equal(link, database.DatabaseFilename);
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    /// <summary>On Windows, SQLite puts the log beside the link and not beside the file, so two programs can miss each other's saves.</summary>
    [Fact]
    public void On_Windows_a_world_behind_a_link_is_left_alone()
    {
        MakePlain(3);
        string link = files.At("link.vcdbs");
        File.CreateSymbolicLink(link, World);
        Assert.Null(SafeFiles.WhyNotThisLink(World, windows: true));
        Assert.Null(SafeFiles.WhyNotThisLink(link, windows: false));
        Assert.Contains("link", SafeFiles.WhyNotThisLink(link, windows: true));
    }

    /// <summary>The loading screen of the game has a button for that, and shows what is said.</summary>
    [Theory]
    [InlineData(false, "Packing")]
    [InlineData(false, "Comparing")]
    [InlineData(true, "Unpacking")]
    [InlineData(true, "Comparing")]
    public void Whoever_waits_sees_how_far_it_is_and_can_stop_it(bool back, string at)
    {
        MakePlain();
        if (back)
        {
            Ways.ToSmall(World);
            File.Move(World + Exchange.New, World, overwrite: true);
            // As it is once it was open: that is in the head of the file.
            using (var small = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(small, "pragma journal_mode=wal");
        }
        byte[] before = SmallWorldFiles.Read(World);
        Wish.Write(World, back ? Aim.Normal : Aim.Small, "id");
        List<string> said = [];
        using var stop = new CancellationTokenSource();
        using (var database = Opened())
        {
            Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add, null, text =>
            {
                said.Add(text);
                if (text.StartsWith(at) && text.Contains('%')) stop.Cancel();
            }, stop.Token));
            Assert.Contains("cancel", said[0]);
            Assert.StartsWith(at, said[^1]);
        }
        Assert.Empty(told);
        Assert.Equal(["world.vcdbs", "world.vcdbs.mikefix-wish"], Beside());
        Assert.Equal(before, SmallWorldFiles.Read(World));

        // Whoever comes back is told, and it isn't tried by itself.
        using (var database = Opened()) Assert.Null(Start(database, out _));
        Assert.Contains("ended in the middle", Assert.Single(told));
        Assert.Equal(["world.vcdbs"], Beside());
        // A small one was really opened this time, which changes its head.
        if (back) Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
        else Assert.Equal(before, SmallWorldFiles.Read(World));
    }

    [Fact]
    public void If_it_is_not_possible_the_world_opens_as_before_and_nothing_is_tried_again()
    {
        MakePlain(3);
        using (var plain = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(plain, "create table extra(a)");
        Wish.Write(World, Aim.Small, "id");
        using var database = Opened();
        Assert.Null(Start(database, out var small));
        Assert.Null(small);
        Assert.IsType<SQLiteDbConnectionv2>(Inside(database));
        database.SetPlayerData("a", [7]);
        Assert.Equal([7], database.GetPlayerData("a"));
        Assert.Contains("extra", Assert.Single(told));
        Assert.Null(Wish.Read(World));
    }

    [Fact]
    public void A_server_that_may_only_read_leaves_the_wish_for_later()
    {
        MakePlain(3);
        Wish.Write(World, Aim.Small, "id");
        byte[] before = SmallWorldFiles.Read(World);
        using var database = new GameDatabase(log);
        Assert.True(database.OpenConnection(World, 2, out _, false, true, false));
        Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add));
        Assert.Equal(before, SmallWorldFiles.Read(World));
        Assert.Equal(Aim.Small, Wish.Read(World)!.Value.aim);
    }

    [Theory]
    [InlineData("another", true)]
    [InlineData("id", false)]
    public void A_wish_for_another_world_or_without_the_setting_does_nothing(string id, bool allowed)
    {
        MakePlain(3);
        Wish.Write(World, Aim.Small, "id");
        using var database = Opened();
        var before = Inside(database);
        Assert.Null(Start(database, out _, id, allowed));
        Assert.Same(before, Inside(database));
        Assert.Empty(told);
        // Of another world, it is of no use any more. Without the setting, it waits.
        Assert.Equal(id == "id", Wish.Read(World) != null);
    }

    [Fact]
    public void A_wish_that_is_fulfilled_already_or_can_not_be_read_only_goes()
    {
        MakePlain(3);
        Wish.Write(World, Aim.Normal, "id");
        using (var database = Opened()) Assert.Null(Start(database, out _));
        Assert.Null(Wish.Read(World));
        File.WriteAllText(World + Wish.Name, "something else");
        using (var database = Opened()) Assert.Null(Start(database, out var small));
        Assert.Empty(told);
        Assert.Equal(["world.vcdbs"], Beside());
    }

    // ---- what the player reads

    SmallWorldTalk Talk(bool small, bool allowed = true, string version = Version, bool pastUs = false, long? free = null) =>
        new(World, "id", small, version, pastUs, new MikeFixConfig { SmallWorlds = allowed }, _ => free);

    [Fact]
    public void The_commands_explain_first_and_only_confirm_leaves_a_wish()
    {
        MakePlain(3);
        string text = Talk(false).Enable(null);
        foreach (string word in new[] { "only be opened with MikeFix", "kept", "one backup", "/smallworld enable confirm" }) Assert.Contains(word, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Make backups", new SmallWorldTalk(World, "id", false, Version, false, new MikeFixConfig { SmallWorlds = true, SmallWorldBackups = false }).Enable(null));
        Assert.Null(Wish.Read(World));
        Assert.Contains("next", Talk(false).Enable("confirm"));
        Assert.Equal((Aim.Small, "id"), Wish.Read(World));
        Assert.Contains("next", Talk(false).State());
        Assert.Contains("stays", Talk(false).Cancel());
        Assert.Null(Wish.Read(World));

        Assert.Contains("already", Talk(true).Enable("confirm"));
        Assert.Contains("normal", Talk(false).Disable("confirm"));
        Assert.Null(Wish.Read(World));
        Assert.Contains("/smallworld disable confirm", Talk(true).Disable(null));
        Talk(true).Disable("confirm");
        Assert.Equal((Aim.Normal, "id"), Wish.Read(World));
    }

    /// <summary>Whoever wanted more room on the disk should not forget the largest file of all.</summary>
    [Fact]
    public void Old_worlds_that_are_still_there_are_named()
    {
        MakePlain(3);
        Assert.DoesNotContain("kept", Talk(true).State());
        File.WriteAllBytes(World + ".before-mikefix-1", new byte[3 << 20]);
        File.WriteAllBytes(World + ".before-mikefix-1-wal", new byte[1 << 20]);
        File.WriteAllBytes(World + ".small-2", new byte[1 << 20]);
        File.WriteAllBytes(files.At("other.vcdbs.small-1"), new byte[1 << 20]);
        string text = Talk(true).State();
        Assert.Contains("world.vcdbs.before-mikefix-1", text);
        Assert.Contains("world.vcdbs.small-2", text);
        Assert.Contains("5.0 MB", text);
        Assert.DoesNotContain("other", text);
        Assert.DoesNotContain("-wal", text);
    }

    [Fact]
    public void What_can_not_work_is_said_at_once()
    {
        MakePlain(3);
        Assert.Contains("SmallWorlds", Talk(false, allowed: false).Enable("confirm"));
        Assert.Contains("9.99.9", Talk(false, version: "9.99.9").Enable("confirm"));
        Assert.Contains("ChunkIo", Talk(false, pastUs: true).Enable("confirm"));
        Assert.Contains("free", Talk(false, free: 1000).Enable("confirm"));
        using (var plain = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(plain, "create table extra(a)");
        Assert.Contains("extra", Talk(false).Enable("confirm"));
        Assert.Null(Wish.Read(World));
    }

    // ---- after the third review

    /// <summary>The game may close it again without anybody of us in between. SQLite would write the log into the world then, without a look at it.</summary>
    [Fact]
    public void After_a_cancelled_conversion_the_log_of_a_small_world_is_left_alone()
    {
        MakePlain(3, odd: false);
        Ways.ToSmall(World);
        File.Move(World + Exchange.New, World, overwrite: true);
        string kept = files.At("kept");
        using (var store = WorldStore.Open(World))
        {
            store.SavePlayer("a", [7, 7]);
            File.Copy(World, kept);
            File.Copy(World + "-wal", kept + "-wal");
        }
        File.Copy(kept, World, true);
        File.Copy(kept + "-wal", World + "-wal", true);
        File.Delete(World + "-shm");
        Wish.Write(World, Aim.Normal, "id");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        using (var database = Opened()) Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add, stop: stop.Token));
        Assert.True(new FileInfo(World + "-wal").Length > 0);
        Assert.Equal(SmallWorldFiles.Read(kept), SmallWorldFiles.Read(World));
    }

    /// <summary>A virus scanner looks into new files. The wish isn't gone because of that.</summary>
    [Fact]
    public void A_wish_that_can_not_be_read_right_now_is_kept()
    {
        MakePlain(2, odd: false);
        Wish.Write(World, Aim.Small, "id");
        using (var database = Opened())
        using (new FileStream(World + Wish.Name, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add));
            Assert.Contains("can't be read right now", Assert.Single(told));
        }
        Assert.Equal((Aim.Small, "id"), Wish.Read(World));
        using (var database = Opened())
        {
            Assert.Null(Start(database, out var small));
            Assert.NotNull(small);
        }
    }

    [Fact]
    public void A_wish_is_not_taken_away_from_a_program_that_is_at_it()
    {
        MakePlain(2, odd: false);
        Wish.Write(World, Aim.Small, "another");
        using (Exchange.Alone(World))
        using (var database = Opened()) Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add));
        Assert.True(Wish.Exists(World));
        using (var database = Opened()) Assert.Null(Converting.Begin(database, "id", true, true, log, told.Add));
        Assert.False(Wish.Exists(World));
    }

    [Fact]
    public void A_wish_with_the_line_ends_of_Windows_is_the_same_wish()
    {
        MakePlain(1, odd: false);
        Wish.Write(World, Aim.Normal, "id", begun: true);
        File.WriteAllText(World + Wish.Name, File.ReadAllText(World + Wish.Name).Replace("\n", "\r\n"));
        Assert.Equal((Aim.Normal, "id"), Wish.Read(World, out bool begun));
        Assert.True(begun);
    }

    [Fact]
    public void What_is_not_finished_is_not_called_as_it_was()
    {
        MakePlain(2, odd: false);
        Ways.ToSmall(World);
        int step = 0;
        Assert.Throws<Cut>(() => Exchange.Put(World, "before-mikefix", () =>
        {
            if (step++ == 2) throw new Cut();
        }));
        File.WriteAllText(World + Exchange.Note, "rubbish");
        using var database = Opened();
        string why = Converting.Begin(database, "id", true, true, log, told.Add)!;
        Assert.Contains("isn't finished", why);
        Assert.DoesNotContain("as it was", why + string.Concat(told));
    }

    /// <summary>Nobody of us has a Mac. Whoever wants to test it there can.</summary>
    [Fact]
    public void On_a_Mac_it_has_to_be_allowed_apart()
    {
        Assert.Contains("Mac", SmallWorldTalk.WhyNotHere(Version, false, untestedMac: true));
        Assert.Contains("SmallWorldsOnMac", SmallWorldTalk.WhyNotHere(Version, false, untestedMac: true));
        Assert.Null(SmallWorldTalk.WhyNotHere(Version, false, untestedMac: false));
        Assert.True(SmallWorldStart.IsUntestedMac(new MikeFixConfig(), isMac: true));
        Assert.False(SmallWorldStart.IsUntestedMac(new MikeFixConfig { SmallWorldsOnMac = true }, isMac: true));
        Assert.False(SmallWorldStart.IsUntestedMac(new MikeFixConfig(), isMac: false));

        MakePlain(2, odd: false);
        Ways.ToSmall(World);
        File.Move(World + Exchange.New, World, overwrite: true);
        // As it is once it was open: that is in the head of the file.
        using (var world = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(world, "pragma journal_mode=wal");
        byte[] before = SmallWorldFiles.Read(World);
        using (var database = Opened()) Assert.Contains("SmallWorldsOnMac", SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out _, untestedMac: true));
        Assert.Equal(before, SmallWorldFiles.Read(World));
    }

    // ---- cross-zstd conversion, WAL exchange safety, and server config guards

    /// <summary>Once a world has at least 250 columns, ToSmall learns tables and packs columns as TakenApart. Chunks compressed with another zstd level still match by content.</summary>
    [Fact]
    public void Large_world_with_other_zstd_level_chunks_converts_both_ways()
    {
        MakePlain(columns: 260, odd: false);
        // Re-pack every chunk's zstd frames at level 1 (the game/unpacker uses level 3), so raw bytes differ while content is identical.
        using (var format = new MikeFix.SmallWorlds.Packed.ColumnFormat { GameLevel = 1 })
        using (var plain = SmallWorldFiles.Connect(World))
        {
            var rows = new List<(long pos, byte[] data)>();
            using (var cmd = plain.CreateCommand())
            {
                cmd.CommandText = "select position, data from chunk";
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) rows.Add((reader.GetInt64(0), (byte[])reader[1]));
            }
            // Build a single-chunk column via Pack(Whole) -> no, Pack(TakenApart) re-encodes chunks at GameLevel=1.
            using var learning = new MikeFix.SmallWorlds.Packed.ColumnLearning();
            for (int i = 0; i < 20; i++)
            {
                var (map, chunks) = PackedSamples.Column(i, SampleKind.Ordinary, 2);
                learning.Add(map, chunks);
            }
            using var tables = learning.Build(1, 1, CancellationToken.None);
            var reencoded = new List<(long pos, byte[] data)>();
            var sample = PackedSamples.Column(0, SampleKind.Ordinary, 1);
            byte[] packed = format.Pack(sample.mapChunk, sample.chunks, tables)!;
            byte[] level1Chunk = format.Unpack(packed, tables).chunks[0];
            using (var level3 = new MikeFix.SmallWorlds.Packed.ColumnFormat { GameLevel = 3 })
            {
                byte[] level3Chunk = level3.Unpack(packed, tables).chunks[0];
                Assert.False(level1Chunk.AsSpan().SequenceEqual(level3Chunk));
                Assert.True(MikeFix.SmallWorlds.Packed.RecordContent.Same(level1Chunk, level3Chunk));
            }
            SmallWorldFiles.Run(plain, "begin");
            foreach (var (pos, _) in rows.Take(20)) SmallWorldFiles.Run(plain, "update chunk set data=$2 where position=$1", pos, level1Chunk);
            SmallWorldFiles.Run(plain, "commit");
        }
        int made = Ways.ToSmall(World);
        Assert.True(made > 260);
        Exchange.Put(World, "before-mikefix");
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World, deep: true).Verdict);
        using (var small = SmallWorldFiles.Connect(World))
        {
            Assert.Equal(1L, SmallWorldFiles.Run(small, "select count(*) from mf_tables"));
            int takenApart = 0;
            using var cmd = small.CreateCommand();
            cmd.CommandText = "select data from mf_column";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) if (MikeFix.SmallWorlds.Packed.ColumnFormat.Look((byte[])reader[0]).kind == MikeFix.SmallWorlds.Packed.ColumnFormat.TakenApart) takenApart++;
            Assert.True(takenApart >= 200, $"only {takenApart} TakenApart columns");
        }
        Assert.Equal(made, Ways.ToNormal(World));
    }

    /// <summary>When a Normal -> Small exchange with a non-empty WAL is cut off before the stub, the next start must finish the exchange instead of folding the WAL and aborting as Stayed.</summary>
    [Fact]
    public void A_cut_off_normal_exchange_with_a_wal_completes_on_next_start()
    {
        MakePlain(3, odd: false);
        using (var plain = SmallWorldFiles.Connect(World))
        {
            WorldCheck.NoFoldingOnClose(plain);
            SmallWorldFiles.Run(plain, "pragma journal_mode=wal");
            SmallWorldFiles.Run(plain, "update playerdata set data=x'aabbcc' where playeruid='a'");
        }
        Assert.True(new FileInfo(World + "-wal").Length > 0);
        Ways.ToSmall(World);
        int step = 0;
        // Cut right after Phase.Ready is written (before stub replaces the normal world).
        Assert.Throws<Cut>(() => Exchange.Put(World, "before-mikefix", () =>
        {
            if (step++ == 4) throw new Cut();
        }));
        Assert.True(File.Exists(World + Exchange.Note));
        using (var database = Opened())
        {
            string? again = Converting.Begin(database, "id", true, true, log, told.Add);
            Assert.Contains("again", again);
        }
        Assert.True(WorldCheck.IsSmallWithoutLog(World));
        Assert.Contains("new world is in place", Assert.Single(told));
        using var store = WorldStore.Open(World);
        Assert.Equal([0xAA, 0xBB, 0xCC], store.Player("a"));
    }

    [Fact]
    public void CorruptionProtection_off_and_repair_mode_are_refused()
    {
        Assert.Contains("CorruptionProtection", SmallWorldTalk.WhyNotHere(Version, false, false, corruptionProtection: false));
        Assert.Contains("repair mode", SmallWorldTalk.WhyNotHere(Version, false, false, repairMode: true));

        MakePlain(3, odd: false);
        var noProtection = new SmallWorldTalk(World, "id", false, Version, false, new MikeFixConfig { SmallWorlds = true }, corruptionProtection: false);
        Assert.Contains("CorruptionProtection", noProtection.Enable("confirm"));
        Assert.Null(Wish.Read(World));

        var repairing = new SmallWorldTalk(World, "id", false, Version, false, new MikeFixConfig { SmallWorlds = true }, repairMode: true);
        Assert.Contains("repair mode", repairing.Enable("confirm"));
        Assert.Null(Wish.Read(World));

        Ways.ToSmall(World);
        File.Move(World + Exchange.New, World, overwrite: true);
        using (var small = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(small, "pragma journal_mode=wal");
        byte[] before = SmallWorldFiles.Read(World);
        using (var database = Opened()) Assert.Contains("CorruptionProtection", SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var s1, corruptionProtection: false));
        using (var database = Opened()) Assert.Contains("repair mode", SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var s2, repairMode: true));
        Assert.Equal(before, SmallWorldFiles.Read(World));

        // Cancelling a conversion on a small world with CorruptionProtection=false must never reopen it with journal_mode=Off.
        using (var store = WorldStore.Open(World)) store.SavePlayer("a", [5, 6]);
        Assert.True(new FileInfo(World + "-wal").Length > 0);
        byte[] beforeMain = SmallWorldFiles.Read(World), beforeWal = SmallWorldFiles.Read(World + "-wal");
        Wish.Write(World, Aim.Normal, "id");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        using (var database = Opened()) Assert.Null(Converting.Begin(database, "id", true, corruptionProtection: false, log, told.Add, stop: stop.Token));
        Assert.Equal(beforeMain, SmallWorldFiles.Read(World));
        Assert.Equal(beforeWal, SmallWorldFiles.Read(World + "-wal"));
    }

    [Fact]
    public void Disable_checks_room_upfront_and_TakeOver_reports_checking()
    {
        MakePlain(3, odd: false);
        Ways.ToSmall(World);
        File.Move(World + Exchange.New, World, overwrite: true);
        Assert.Contains("free", Talk(true, free: 1000).Disable("confirm"));
        Assert.Null(Wish.Read(World));

        long size = Report.Size(World);
        string tight = Talk(true, free: size * 3 + (16L << 20)).Disable(null);
        Assert.Contains("Careful:", tight);

        List<string> said = [];
        using (var database = Opened()) Assert.Null(SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var small, say: said.Add));
        Assert.Contains("Checking the small world...", said);
    }

    [Fact]
    public void Exchange_note_with_windows_line_endings_is_understood()
    {
        MakePlain(2, odd: false);
        Ways.ToSmall(World);
        int step = 0;
        Assert.Throws<Cut>(() => Exchange.Put(World, "before-mikefix", () =>
        {
            if (step++ == 4) throw new Cut();
        }));
        File.WriteAllText(World + Exchange.Note, File.ReadAllText(World + Exchange.Note).Replace("\n", "\r\n"));
        Assert.Equal(Exchange.Outcome.Done, Exchange.Continue(World));
        Assert.True(WorldCheck.IsSmallWithoutLog(World));
    }
}
