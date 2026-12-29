using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using MikeFix.SmallWorlds.Outside;
using Vintagestory.API.Common;
using Vintagestory.Common.Database;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The ways out for a world that doesn't open, or that shall be a normal one again. Each only prepares a file, and says what it is.</summary>
public sealed class SmallWorldWaysTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    public void Dispose() => files.Dispose();

    string World => files.At("world.vcdbs");

    void Untouched(Action work)
    {
        string[] State() => [.. Directory.GetFiles(files.Folder).Where(file => new FileInfo(file).Length > 0 && !file.EndsWith("-shm") && !file.EndsWith(Exchange.New)).Order()
            .Select(file => file + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(SmallWorldFiles.Read(file))))];
        var before = State();
        work();
        Assert.Equal(before, State());
    }

    void Refused(Action work, params string[] words)
    {
        string text = "";
        Untouched(() => text = Assert.Throws<NotPossibleException>(work).Message);
        foreach (var word in words) Assert.Contains(word, text);
        Assert.False(File.Exists(World + Exchange.New));
    }

    /// <summary>Ten saves in the log. Each writes the same chunk again and one of its own.</summary>
    long[] MakeWithTenSaves()
    {
        files.Make("world.vcdbs");
        var ends = new List<long>();
        using var store = WorldStore.Open(World);
        for (int i = 1; i <= 10; i++)
        {
            store.Save(RecordKind.Chunk, [(77, [(byte)i]), (1000 + i, SmallWorldFiles.Bytes(i, 9000))]);
            ends.Add(store.LogSize);
        }
        return [.. ends];
    }

    // ---- without the damaged rest of the log

    [Theory]
    [InlineData(6)]
    [InlineData(2)]
    [InlineData(1)]
    public void Without_the_rest_it_is_the_world_after_the_last_sound_save(int damaged)
    {
        long[] ends = MakeWithTenSaves();
        SmallWorldFiles.Flip(World + "-wal", damaged == 1 ? 32 + 24 + 700 : ends[damaged - 2] + 24 + 700);
        Assert.Equal(Verdict.DamagedLog, WorldCheck.Check(World).Verdict);
        Loss? loss = null;
        Untouched(() => loss = Ways.WithoutRest(World));
        Assert.Equal(damaged - 1, loss!.Kept);
        Assert.Equal(ends[9] - (damaged == 1 ? 32 : ends[damaged - 2]), loss.Bytes);
        using var store = WorldStore.Open(World + Exchange.New);
        Assert.Equal(damaged == 1 ? null : [(byte)(damaged - 1)], store.Read(RecordKind.Chunk, 77));
        for (int i = 1; i <= 10; i++) Assert.Equal(i < damaged, store.Exists(RecordKind.Chunk, 1000 + i));
        Assert.Equal(SmallWorldFiles.Bytes(0, 3000), store.Read(RecordKind.Chunk, 0));
    }

    /// <summary>All that a damaged header held can be found again, and its checksum says if it's right.</summary>
    [Fact]
    public void A_damaged_header_of_the_log_costs_nothing()
    {
        MakeWithTenSaves();
        byte[] sound = SmallWorldFiles.Read(World + "-wal");
        for (int at = 0; at < 32; at++)
        {
            File.WriteAllBytes(World + "-wal", sound);
            SmallWorldFiles.Flip(World + "-wal", at, 1 << at % 8);
            Untouched(() => Assert.True(Ways.WithoutRest(World) is { Kept: 10, Bytes: 0 }, $"byte {at}"));
            using (var store = WorldStore.Open(World + Exchange.New)) Assert.Equal([10], store.Read(RecordKind.Chunk, 77));
            foreach (var file in Directory.GetFiles(files.Folder, "*" + Exchange.New + "*")) File.Delete(file);
        }
    }

    /// <summary>An older copy was put back and the log of the newer one is still there. Alone, the copy is sound.</summary>
    [Fact]
    public void A_log_that_belongs_to_another_time_is_left_out_as_a_whole()
    {
        files.Make("world.vcdbs");
        File.Copy(World, files.At("older"));
        using (var store = WorldStore.Open(World))
        {
            // On pages of its own, which the log of the next save doesn't have.
            store.Save(RecordKind.Chunk, [(77, SmallWorldFiles.Bytes(1, 90_000))]);
            store.Close();
        }
        using (var store = WorldStore.Open(World)) store.Save(RecordKind.Chunk, [(78, [2])]);
        File.Copy(files.At("older"), World, true);
        Assert.Equal(Verdict.BadLog, WorldCheck.Check(World).Verdict);
        Untouched(() => Assert.Equal(0, Ways.WithoutRest(World).Kept));
        using var opened = WorldStore.Open(World + Exchange.New);
        Assert.Null(opened.Read(RecordKind.Chunk, 78));
        Assert.Equal(SmallWorldFiles.Bytes(0, 3000), opened.Read(RecordKind.Chunk, 0));
    }

    [Fact]
    public void Nothing_is_left_out_of_a_sound_world_or_of_one_that_is_damaged_itself()
    {
        MakeWithTenSaves();
        Refused(() => Ways.WithoutRest(World), "sound");
        using (var other = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Refused(() => Ways.WithoutRest(World), "backup");
    }

    // ---- restoring a backup

    [Fact]
    public void A_backup_is_checked_and_copied()
    {
        MakeWithTenSaves();
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        SmallWorldFiles.Flip(World, 9000);
        Untouched(() => Ways.Restore(World, files.At("backup")));
        using var restored = WorldStore.Open(World + Exchange.New);
        Assert.Equal([10], restored.Read(RecordKind.Chunk, 77));
    }

    [Fact]
    public void An_old_world_with_its_log_can_be_put_back_like_a_backup()
    {
        MakeWithTenSaves();
        foreach (var end in new[] { "", "-wal" }) File.Move(World + end, files.At("kept") + end);
        Untouched(() => Ways.Restore(World, files.At("kept")));
        using var restored = WorldStore.Open(World + Exchange.New);
        Assert.Equal([10], restored.Read(RecordKind.Chunk, 77));
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("missing")]
    [InlineData("itself")]
    [InlineData("with a log of another")]
    public void A_backup_that_is_not_sound_is_refused(string how)
    {
        MakeWithTenSaves();
        string backup = files.At("backup");
        if (how != "missing") using (var store = WorldStore.Open(World)) store.CopyTo(backup);
        if (how == "damaged") using (var other = SmallWorldFiles.Connect(backup)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        if (how == "with a log of another") File.Copy(World + "-wal", backup + "-wal");
        Refused(() => Ways.Restore(World, how == "itself" ? World : backup));
    }

    // ---- a normal world again

    [Fact]
    public void A_normal_world_again_gives_the_game_the_same_answers()
    {
        MakeWithTenSaves();
        using (var store = WorldStore.Open(World))
        {
            store.Save(RecordKind.Chunk, [(1003, null)]);
            store.SavePlayer("player2", null);
            store.SavePlayer("nobody", []);
        }
        int records = 0;
        Untouched(() => records = Ways.ToNormal(World));
        string normal = World + Exchange.New, error = "";
        var log = new NoLog();
        using var small = new SmallWorldConnection(WorldStore.Open(World), log, (_, _) => { });
        using var game = new SQLiteDbConnectionv2(log);
        Assert.True(game.OpenOrCreate(normal, ref error, true, true, true), error);
        Assert.True(game.QuickCorrectSaveGameVersionTest());

        static List<string> Rows(IEnumerable<DbChunk> rows) => [.. rows.Select(row => row.Position.ToChunkIndex() + " " + Convert.ToHexString(row.Data)).Order(StringComparer.Ordinal)];
        Assert.Equal(Rows(small.GetAllChunks()), Rows(game.GetAllChunks()));
        Assert.Equal(Rows(small.GetAllMapChunks()), Rows(game.GetAllMapChunks()));
        Assert.Equal(Rows(small.GetAllMapRegions()), Rows(game.GetAllMapRegions()));
        Assert.Equal(small.GetGameData(), game.GetGameData());
        foreach (var uid in new[] { "player1", "player2", "player3", "nobody", "never here" }) Assert.Equal(small.GetPlayerData(uid), game.GetPlayerData(uid));
        // 40 chunks and 10 of the saves and 77, but not the deleted one; 20 map chunks, 3 regions, 3 players, game data.
        Assert.Equal(40 + 10 + 20 + 3 + 3 + 1, records);
    }

    [Fact]
    public void A_normal_world_again_looks_as_if_the_game_had_made_it()
    {
        MakeWithTenSaves();
        Ways.ToNormal(World);
        static string[] Look(string file)
        {
            using var connection = SmallWorldFiles.Connect(file);
            using var command = connection.CreateCommand();
            command.CommandText = "select type || name || coalesce(sql,'') from sqlite_master where name not like 'sqlite_stat%' order by 1";
            using var row = command.ExecuteReader();
            var lines = new List<string>();
            while (row.Read()) lines.Add(row.GetString(0));
            foreach (var pragma in new[] { "page_size", "auto_vacuum", "user_version", "encoding", "application_id" }) lines.Add(pragma + SmallWorldFiles.Run(connection, "pragma " + pragma));
            return [.. lines];
        }
        string error = "";
        using (var game = new SQLiteDbConnectionv2(new NoLog())) game.OpenOrCreate(files.At("game.vcdbs"), ref error, true, true, false);
        Assert.Equal(Look(files.At("game.vcdbs")), Look(World + Exchange.New));
        using var normal = SmallWorldFiles.Connect(World + Exchange.New);
        // The next player gets a number nobody has had.
        Assert.Equal(3L, SmallWorldFiles.Run(normal, "select seq from sqlite_sequence where name='playerdata'"));
        Assert.Equal(3L, SmallWorldFiles.Run(normal, "select playerid from playerdata where playeruid='player3'"));
    }

    [Fact]
    public void Only_a_sound_world_is_turned_back()
    {
        MakeWithTenSaves();
        SmallWorldFiles.Flip(World + "-wal", 32 + 24 + 700);
        Refused(() => Ways.ToNormal(World), "without-rest");
    }

    // ---- damaged records from a backup

    [Fact]
    public void Damaged_records_come_back_from_a_backup_if_they_are_the_same()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        // Played on, and then the disk damages things that haven't changed since.
        using (var store = WorldStore.Open(World)) store.Save(RecordKind.Chunk, [(77, [1])]);
        using (var other = SmallWorldFiles.Connect(World))
        {
            SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position in (0, $1)", SmallWorldFiles.Chunk(3, 0));
            SmallWorldFiles.Run(other, "update mf_mapregion set data=null where position=1");
            SmallWorldFiles.Run(other, "update mf_state set writer=1");
            SmallWorldFiles.Run(other, "update playerdata set data=x'01' where playerid=2");
            SmallWorldFiles.Run(other, "update gamedata set data=x'01'");
            SmallWorldFiles.Run(other, "update mf_state set writer=0");
            SmallWorldFiles.Run(other, "update mf_list set bits=zeroblob(128) where key=(select min(key) from mf_list)");
        }
        IReadOnlyList<string> found = [];
        Untouched(() => found = Ways.Rescue(World, files.At("backup")));
        Assert.Equal(6, found.Count);
        using var opened = WorldStore.Open(World + Exchange.New);
        Assert.Equal([1], opened.Read(RecordKind.Chunk, 77));
        Assert.Equal(SmallWorldFiles.Bytes(3, 3003), opened.Read(RecordKind.Chunk, SmallWorldFiles.Chunk(3, 0)));
        Assert.Equal(SmallWorldFiles.Bytes(402, 700), opened.Player("player2"));
    }

    /// <summary>An older record would be a hole in time: a chest from yesterday beside a player from today.</summary>
    [Fact]
    public void A_record_that_has_changed_since_the_backup_is_not_taken()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        using (var store = WorldStore.Open(World)) store.Save(RecordKind.Chunk, [(0, [1])]);
        using (var other = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Refused(() => Ways.Rescue(World, files.At("backup")), "mf_chunk 0");
    }

    [Fact]
    public void Records_whose_checksums_can_not_be_trusted_are_not_replaced()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        using (var other = SmallWorldFiles.Connect(World)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00', sum=5 where position=0");
        Refused(() => Ways.Rescue(World, files.At("backup")));
    }

    [Fact]
    public void Nothing_is_rescued_for_a_sound_world()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        Refused(() => Ways.Rescue(World, files.At("backup")), "sound");
    }

    /// <summary>To repair the record, SQLite has to write behind the last sound save, over all that comes after the damage.</summary>
    [Fact]
    public void With_a_damaged_log_no_single_records_are_replaced()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        using (var other = SmallWorldFiles.Connect(World))
        {
            SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
            SmallWorldFiles.Run(other, "pragma wal_checkpoint(truncate)");
        }
        long third = 0;
        using (var other = SmallWorldFiles.Connect(World))
        {
            WorldCheck.NoFoldingOnClose(other);
            for (int i = 0; i < 10; i++)
            {
                if (i == 3) third = new FileInfo(World + "-wal").Length;
                SmallWorldFiles.Run(other, $"update mf_chunk set data=x'0{i}' where position=0");
            }
        }
        SmallWorldFiles.Flip(World + "-wal", third + 500);
        Assert.Equal(Verdict.Damaged, WorldCheck.Check(World).Verdict);
        Assert.True(WorldLog.HasSavesAfterDamage(World, 4096));
        Refused(() => Ways.Rescue(World, files.At("backup")), "log");
    }

    /// <summary>A closed world says about itself that it has no log. If one lies there all the same, SQLite reads it, and so must everything here.</summary>
    [Fact]
    public void A_log_beside_a_closed_world_is_not_overlooked()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.Close();
        File.Copy(World, files.At("closed"));
        Assert.Equal(1, SmallWorldFiles.Read(World)[18]);
        using (var store = WorldStore.Open(World)) store.SavePlayer("later", [1]);
        File.Copy(World + "-wal", files.At("closed-wal"));
        Ways.Restore(World, files.At("closed"));
        using var made = WorldStore.Open(World + Exchange.New);
        Assert.Equal([1], made.Player("later"));
    }

    // ---- other names for the same file

    [Fact]
    public void Through_a_link_the_log_of_the_real_world_counts()
    {
        if (OperatingSystem.IsWindows()) return;
        string link = files.At("link.vcdbs"), real = World;
        var ends = MakeWithTenSaves();
        File.CreateSymbolicLink(link, real);
        void Answers(System.Func<Commands, int> work, string words, Verdict then)
        {
            string old = Convert.ToHexString(SmallWorldFiles.Read(real));
            var output = new StringWriter();
            int code = work(new(TextReader.Null, output, true));
            Assert.True(code == 0, output.ToString());
            Assert.Contains(words, output.ToString());
            Assert.Equal(then, WorldCheck.Check(real).Verdict);
            Assert.NotNull(new FileInfo(link).LinkTarget);
            Assert.DoesNotContain(Directory.GetFiles(files.Folder), file => file.Contains(".mikefix-"));
        }
        using (var store = WorldStore.Open(World)) store.CopyTo(files.At("backup"));
        SmallWorldFiles.Flip(real + "-wal", ends[6] + 500);
        Answers(commands => commands.WithoutRest(link), "The first 7 saves", Verdict.Sound);
        using (var store = WorldStore.Open(World)) Assert.Equal([7], store.Read(RecordKind.Chunk, 77));

        Answers(commands => commands.Restore(link, files.At("backup")), "in the place of", Verdict.Sound);
        using (var store = WorldStore.Open(World)) store.SavePlayer("later", [1]);
        Answers(commands => commands.ToNormal(link), " big.", Verdict.UnknownFormat);
        using var normal = SmallWorldFiles.Connect(real);
        Assert.Equal(1L, SmallWorldFiles.Run(normal, "select count(*) from playerdata where playeruid='later'"));
    }

    [Fact]
    public void Through_a_link_records_are_rescued_with_what_is_in_the_logs()
    {
        if (OperatingSystem.IsWindows()) return;
        files.Make("world.vcdbs");
        // What is needed is only in the log of the backup.
        byte[] content = SmallWorldFiles.Bytes(55, 9000);
        using (var store = WorldStore.Open(World)) store.Save(RecordKind.Chunk, [(0, content)]);
        foreach (var end in new[] { "", "-wal" }) File.Copy(World + end, files.At("backup" + end));
        using (var store = WorldStore.Open(World)) store.Close();
        using (var store = WorldStore.Open(World)) store.SavePlayer("later", [1]);
        SmallWorldFiles.Flip(World, SmallWorldFiles.Read(World).AsSpan().IndexOf(content.AsSpan(5000, 50)));
        File.CreateSymbolicLink(files.At("link"), World);
        File.CreateSymbolicLink(files.At("backup link"), files.At("backup"));
        Assert.Equal(["mf_chunk 0"], Ways.Rescue(files.At("link"), files.At("backup link")));
        using var made = WorldStore.Open(World + Exchange.New);
        Assert.Equal(content, made.Read(RecordKind.Chunk, 0));
        Assert.Equal([1], made.Player("later"));
    }

    [Fact]
    public void Under_no_name_is_a_world_its_own_backup()
    {
        files.Make("world.vcdbs");
        Refused(() => Ways.Restore(World, Path.GetRelativePath(Environment.CurrentDirectory, World)), "itself");
        Refused(() => Ways.Restore(Path.GetRelativePath(Environment.CurrentDirectory, World), World), "itself");
        if (OperatingSystem.IsWindows()) return;
        File.CreateSymbolicLink(files.At("link"), World);
        Refused(() => Ways.Restore(files.At("link"), World), "itself");
        string folder = files.Folder + "-link";
        Directory.CreateSymbolicLink(folder, files.Folder);
        try { Refused(() => Ways.Restore(World, Path.Combine(folder, "world.vcdbs")), "itself"); }
        finally { Directory.Delete(folder); }
    }

    /// <summary>An old world that was kept can have its last saves only in its log.</summary>
    [Fact]
    public void The_time_of_a_backup_is_that_of_its_last_save()
    {
        files.Make("world.vcdbs");
        using (var store = WorldStore.Open(World)) store.SavePlayer("later", [1]);
        foreach (var end in new[] { "", "-wal" }) File.Copy(World + end, files.At("backup" + end));
        File.SetLastWriteTime(files.At("backup"), new(2026, 1, 2, 3, 4, 0));
        File.SetLastWriteTime(files.At("backup-wal"), new(2026, 5, 6, 7, 8, 0));
        var output = new StringWriter();
        new Commands(TextReader.Null, output, true).Restore(World, files.At("backup"));
        Assert.Contains("2026-05-06 07:08", output.ToString());
    }

    sealed class NoLog : LoggerBase
    {
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) { }
    }

    /// <summary>The power went off while the log was begun. There was no save in it, and nobody is told to leave something out or to take a backup.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(31)]
    public void A_log_that_was_only_begun_is_no_damage(int length)
    {
        files.Make("world.vcdbs");
        File.WriteAllBytes(World + "-wal", SmallWorldFiles.Bytes(1, length));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World).Verdict);
        using var store = WorldStore.Open(World);
        Assert.NotNull(store.Read(RecordKind.Chunk, 0));
    }

    [Fact]
    public void A_backup_that_can_only_be_read_is_put_back()
    {
        if (OperatingSystem.IsWindows()) return;
        files.Make("world.vcdbs");
        string folder = Directory.CreateDirectory(files.At("read only")).FullName, backup = Path.Combine(folder, "backup.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(backup);
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { Ways.Restore(World, backup); }
        finally { File.SetUnixFileMode(folder, mode); }
        Assert.Equal(Verdict.Sound, WorldCheck.Check(World + Exchange.New).Verdict);
    }

    /// <summary>Copied to another disk, the file is from today. What is in it is not.</summary>
    [Fact]
    public void How_old_a_backup_is_comes_from_its_name()
    {
        files.Make("world.vcdbs");
        string backup = files.At("000005_2026-10-01_14-00-00.vcdbs");
        using (var store = WorldStore.Open(World)) store.CopyTo(backup);
        var output = new StringWriter();
        new Commands(new StringReader(""), output, true).Restore(World, backup);
        Assert.Contains("from 2026-10-01 14:00", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_normal_world_from_before_converting_can_be_restored(bool withWal)
    {
        files.Make("world.vcdbs");
        string before = World + ".before-mikefix-1";
        string error = "";
        using (var game = new SQLiteDbConnectionv2(new NoLog()))
        {
            Assert.True(game.OpenOrCreate(before, ref error, true, true, false), error);
            game.UpgradeToWriteAccess();
            game.StoreGameData([1, 2, 3]);
            game.SetPlayerData("hero", [9, 8, 7]);
        }
        if (withWal)
        {
            using var conn = SmallWorldFiles.Connect(before);
            WorldCheck.NoFoldingOnClose(conn);
            SmallWorldFiles.Run(conn, "pragma journal_mode=wal");
            SmallWorldFiles.Run(conn, "update playerdata set data=x'040506' where playeruid='hero'");
            Assert.True(new FileInfo(before + "-wal").Length > 0);
        }
        SmallWorldFiles.Flip(World, 9000);
        Untouched(() => Ways.Restore(World, before));
        Assert.Equal(Verdict.UnknownFormat, WorldCheck.Check(World + Exchange.New).Verdict);
        using (var game = new SQLiteDbConnectionv2(new NoLog()))
        {
            Assert.True(game.OpenOrCreate(World + Exchange.New, ref error, true, true, true), error);
            Assert.Equal(withWal ? [4, 5, 6] : [9, 8, 7], game.GetPlayerData("hero"));
        }
        var output = new StringWriter();
        Assert.Equal(0, new Commands(TextReader.Null, output, true).Restore(World, before));
        Assert.Contains("normal world", output.ToString());
        Assert.Contains("without MikeFix", output.ToString());
    }

    [Theory]
    [InlineData("damaged normal")]
    [InlineData("damaged wal")]
    [InlineData("newer small format")]
    public void Unsound_normal_or_newer_small_backups_are_refused(string how)
    {
        files.Make("world.vcdbs");
        string backup = files.At("backup.vcdbs");
        if (how == "newer small format")
        {
            File.Copy(World, backup);
            using var conn = SmallWorldFiles.Connect(backup);
            SmallWorldFiles.Run(conn, "update mf_state set format=99, writer=0");
        }
        else
        {
            string error = "";
            using (var game = new SQLiteDbConnectionv2(new NoLog()))
            {
                Assert.True(game.OpenOrCreate(backup, ref error, true, true, false), error);
                game.UpgradeToWriteAccess();
                game.StoreGameData([1, 2, 3]);
                for (int i = 0; i < 6; i++) game.SetPlayerData("p" + i, SmallWorldFiles.Bytes(i, 9000));
            }
            if (how == "damaged normal")
            {
                using var stream = File.OpenWrite(backup);
                stream.Position = 4096 * 2;
                stream.Write(new byte[4096]);
            }
            else
            {
                long cut = 0;
                using (var conn = SmallWorldFiles.Connect(backup))
                {
                    WorldCheck.NoFoldingOnClose(conn);
                    SmallWorldFiles.Run(conn, "pragma journal_mode=wal");
                    for (int i = 0; i < 6; i++)
                    {
                        if (i == 2) cut = new FileInfo(backup + "-wal").Length;
                        SmallWorldFiles.Run(conn, "update playerdata set data=$1 where playeruid='p0'", SmallWorldFiles.Bytes(50 + i, 9000));
                    }
                }
                SmallWorldFiles.Flip(backup + "-wal", cut + 500);
            }
        }
        Refused(() => Ways.Restore(World, backup));
    }
}
