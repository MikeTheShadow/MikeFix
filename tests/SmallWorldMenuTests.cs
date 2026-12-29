using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MikeFix.SmallWorlds;
using MikeFix.SmallWorlds.Outside;
using Xunit;

namespace MikeFix.Tests;

/// <summary>What a player sees who starts the program without knowing any command.</summary>
public sealed class SmallWorldMenuTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    readonly string saves, world, program;
    readonly System.Collections.Generic.List<string> warnings = [];

    public SmallWorldMenuTests()
    {
        saves = Directory.CreateDirectory(files.At("Saves")).FullName;
        world = Path.Combine(saves, "my world.vcdbs");
        program = files.At("MikeFix");
        File.Move(files.Make("made"), world);
    }

    public void Dispose() => files.Dispose();

    /// <param name="answers">One line each. After the last one the player closes the window</param>
    string Show(params string[] answers)
    {
        var output = new StringWriter();
        new Menu(new StringReader(string.Concat(answers.Select(line => line + "\n"))), output, program).Show();
        return output.ToString();
    }

    void Damage(long position = 0)
    {
        using var other = SmallWorldFiles.Connect(world);
        SmallWorldFiles.Run(other, $"update mf_chunk set data=x'00' where position={position}");
    }

    string Backup(DateTime at)
    {
        long time = 1_000_000;
        using var store = WorldStore.Open(world, () => time);
        var backups = new Backups(store, new(60, 5, 5, ""), files.At("Backups/MikeFix"), () => time, () => at, why => throw new InvalidOperationException(why), _ => { }) { Room = _ => long.MaxValue };
        time += 120_000;
        backups.Tick();
        backups.Wait();
        return BackupFolders.Of(world, files.At("Backups/MikeFix"))[0].File;
    }

    string Hash() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(SmallWorldFiles.Read(world)));

    [Fact]
    public void Only_small_worlds_are_listed_and_nothing_changes_by_looking()
    {
        using (var normal = SmallWorldFiles.Connect(Path.Combine(saves, "a normal one.vcdbs"))) SmallWorldFiles.Run(normal, "create table chunk(position integer primary key, data blob)");
        string before = Hash();
        string text = Show("1", "", "");
        Assert.Contains("1  my world", text);
        Assert.DoesNotContain("normal one", text);
        Assert.Contains("sound", text);
        Assert.Equal(before, Hash());
        Assert.Equal(2, Directory.GetFiles(saves).Count(file => new FileInfo(file).Length > 0 && !file.EndsWith("-shm")));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("99")]
    [InlineData("-1")]
    [InlineData("nonsense")]
    [InlineData("1", "7", "x")]
    [InlineData("1", "1", "maybe")]
    [InlineData("1", "2", "99")]
    public void A_wrong_answer_changes_nothing(params string[] answers)
    {
        Backup(new(2026, 12, 27));
        string before = Hash();
        Show(answers);
        Assert.Equal(before, Hash());
        Assert.False(File.Exists(world + Exchange.Note));
    }

    [Fact]
    public void A_sound_world_can_become_a_normal_one()
    {
        string text = Show("1", "1", "yes", "", "");
        Assert.Contains("normal world", text);
        Assert.Equal(Verdict.UnknownFormat, WorldCheck.Check(world).Verdict);
        Assert.Contains("is a normal world", text);
        Assert.DoesNotContain("can't be checked", text);
        // It isn't one of these any more.
        Assert.DoesNotContain("1  my world", text[text.LastIndexOf("Which world")..]);
    }

    [Fact]
    public void A_damaged_world_comes_back_from_the_backup_that_is_chosen()
    {
        Backup(new(2026, 12, 25, 8, 0, 0));
        using (var store = WorldStore.Open(world)) store.SavePlayer("later", [1]);
        Backup(new(2026, 12, 26, 9, 30, 0));
        Damage();
        string text = Show("1", "2", "2", "yes", "", "");
        Assert.Contains("DAMAGED", text);
        Assert.Contains("2026-12-25 08:00", text);
        Assert.Contains("2026-12-26 09:30", text);
        using var back = WorldStore.Open(world);
        Assert.Null(back.Player("later"));
    }

    [Fact]
    public void Damaged_records_can_be_taken_from_a_backup()
    {
        Backup(new(2026, 12, 25));
        using (var store = WorldStore.Open(world)) store.SavePlayer("later", [1]);
        Damage();
        Show("1", "1", "1", "yes", "", "");
        using var back = WorldStore.Open(world);
        Assert.Equal([1], back.Player("later"));
    }

    [Fact]
    public void For_a_damaged_log_leaving_out_the_rest_is_offered()
    {
        using (var store = WorldStore.Open(world))
        {
            for (int i = 0; i < 5; i++) store.Save(RecordKind.Chunk, [(i, SmallWorldFiles.Bytes(i, 9000))]);
        }
        SmallWorldFiles.Flip(world + "-wal", new FileInfo(world + "-wal").Length / 2);
        string text = Show("1", "1", "yes", "", "");
        Assert.Contains("log", text);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    /// <summary>The way back from a restore that was a mistake.</summary>
    [Fact]
    public void An_old_world_that_was_kept_can_be_chosen_as_well()
    {
        Backup(new(2026, 12, 25));
        using (var store = WorldStore.Open(world)) store.SavePlayer("later", [1]);
        string text = Show("1", "2", "1", "yes", "2", "2", "yes", "", "");
        Assert.Contains("before-restore-1", text);
        using var back = WorldStore.Open(world);
        Assert.Equal([1], back.Player("later"));
    }

    [Fact]
    public void What_was_cut_off_is_the_only_thing_offered()
    {
        using (var store = WorldStore.Open(world)) store.CopyTo(world + Exchange.New);
        int step = 0;
        Assert.Throws<InvalidOperationException>(() => Exchange.Put(world, "before-restore", () =>
        {
            if (step++ == 6) throw new InvalidOperationException();
        }));
        string text = Show("1", "1", "", "");
        Assert.Contains("cut off", text);
        Assert.False(File.Exists(world + Exchange.Note));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void A_world_elsewhere_can_be_named()
    {
        string other = files.At("server.vcdbs");
        File.Move(world, other);
        string text = Show("\"" + other + "\"", "", "");
        Assert.Contains("server.vcdbs: sound", text);
        // The mod has written down where it has opened one.
        Directory.CreateDirectory(program);
        File.WriteAllText(Path.Combine(program, WayIn.Known), other + "\n" + files.At("gone.vcdbs") + "\n");
        text = Show("");
        Assert.Contains("1  server", text);
        Assert.DoesNotContain("gone", text);
    }

    [Fact]
    public void A_world_in_use_is_left_alone()
    {
        using var open = WorldStore.Open(world);
        open.SavePlayer("a", [1]);
        string text = Show("1", "1", "yes", "", "");
        Assert.Contains("in use", text);
        Assert.False(File.Exists(world + Exchange.New));
    }

    // ---- the folder the mod makes

    /// <summary>The game is gone, and nothing says where .NET is.</summary>
    [Fact]
    public void The_starter_works_without_game_and_mod()
    {
        if (OperatingSystem.IsWindows()) return;
        string starter = WayIn.Make(program, world, warnings.Add)!;
        Assert.Equal([], warnings);
        Assert.StartsWith(program, starter);
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = "/", RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(starter);
        start.Environment.Clear();
        start.Environment["HOME"] = files.At("nobody");
        start.Environment["PATH"] = "/usr/bin:/bin";
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write("1\n1\nyes\n\n\n");
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30_000));
        Assert.True(process.ExitCode == 0, output.Result + errors.Result);
        Assert.Contains("1  my world", output.Result);
        Assert.Equal("", errors.Result);
        Assert.Equal(Verdict.UnknownFormat, WorldCheck.Check(world).Verdict);
    }

    /// <summary>What unpacks land is a library of the game as well.</summary>
    [Fact]
    public void Packed_land_is_unpacked_without_game_and_mod()
    {
        if (OperatingSystem.IsWindows()) return;
        using (var store = WorldStore.Open(world))
        {
            // Long ago for the packer.
            var kept = PackedSamples.Column(1, SampleKind.Ordinary, 2);
            for (int i = 0; i < 12; i++)
            {
                store.Save(RecordKind.Chunk, kept.chunks.Select((chunk, y) => (WorldLayout.At(9000 + i, y), (byte[]?)chunk)).ToList());
                store.Save(RecordKind.MapChunk, [(9000 + i, kept.mapChunk)]);
            }
            store.Close();
        }
        using (var store = WorldStore.Open(world))
        {
            using var packer = new WorldPacker(store, _ => false, _ => false, _ => { }) { LeastToLearn = 10 };
            while (packer.Step()) { }
            Assert.True(store.Close());
        }
        string starter = WayIn.Make(program, world, warnings.Add)!;
        Assert.Equal([], warnings);
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = "/", RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { starter, "check", world }) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        start.Environment["PATH"] = "/usr/bin:/bin";
        // A name for the folder of the libraries in which there is nothing.
        start.Environment["LD_LIBRARY_PATH"] = files.At("nobody");
        using var process = Process.Start(start)!;
        string text = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30_000));
        Assert.True(process.ExitCode == 0, text);
        Assert.True(File.Exists(Path.Combine(program, "libzstd.so")) || OperatingSystem.IsMacOS());
    }

    [Fact]
    public void The_folder_is_only_written_when_something_is_new()
    {
        string starter = WayIn.Make(program, world, warnings.Add)!;
        var old = new DateTime(2020, 1, 1);
        foreach (var file in Directory.GetFiles(program)) File.SetLastWriteTimeUtc(file, old);
        Assert.Equal(starter, WayIn.Make(program, world, warnings.Add));
        Assert.All(Directory.GetFiles(program), file => Assert.Equal(old, File.GetLastWriteTimeUtc(file)));
        // An older version of the mod, and one half written file.
        File.WriteAllText(Path.Combine(program, "MikeFix.dll"), "old");
        WayIn.Make(program, files.At("second.vcdbs"), warnings.Add);
        Assert.Equal(SmallWorldFiles.Read(typeof(WayIn).Assembly.Location), SmallWorldFiles.Read(Path.Combine(program, "MikeFix.dll")));
        Assert.Equal([world, files.At("second.vcdbs")], File.ReadAllLines(Path.Combine(program, WayIn.Known)));
    }

    [Fact]
    public void Without_a_folder_the_world_opens_all_the_same()
    {
        File.WriteAllText(program, "a file where the folder should be");
        Assert.Null(WayIn.Make(program, world, warnings.Add));
        Assert.Contains(program, Assert.Single(warnings));
    }

    // ---- what can lead to the wrong choice

    /// <summary>The world is sound. A backup would only take something away.</summary>
    [Fact]
    public void For_a_world_that_needs_a_newer_version_nothing_is_offered()
    {
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_state set format=99, writer=0");
        string text = Show("1", "", "");
        Assert.Contains("format 99", text);
        Assert.DoesNotContain("backup, or", text);
    }

    [Fact]
    public void A_world_that_does_not_exist_any_more_or_can_not_be_read_gets_no_backup()
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(world, UnixFileMode.None);
        string text = Show("1", "", "");
        Assert.Contains("look again", text);
        Assert.DoesNotContain("backup, or", text);
    }

    /// <summary>With the log of a normal world beside it, it looks like one. The game refuses it, so there has to be help here.</summary>
    [Fact]
    public void A_small_world_behind_the_log_of_a_normal_one_is_listed()
    {
        string normal = files.At("normal");
        using (var game = WorldCheck.Open(normal, Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate))
        {
            foreach (var sql in new[] { "pragma journal_mode=wal", "create table chunk(position integer primary key, data blob)", "insert into chunk values(1, randomblob(200000))" }) SmallWorldFiles.Run(game, sql);
        }
        File.Copy(normal + "-wal", world + "-wal");
        string text = Show("1", "1", "yes", "", "");
        Assert.Contains("1  my world", text);
        Assert.DoesNotContain("is a normal world", text);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
        Assert.Contains("1  my world", text);
    }

    /// <summary>The world file is from two o'clock, the log from seven, and its damage right at the beginning. A backup from six is much better.</summary>
    [Fact]
    public void It_says_from_when_the_world_is_without_the_rest_of_the_log()
    {
        using (var store = WorldStore.Open(world)) for (int i = 0; i < 5; i++) store.Save(RecordKind.Chunk, [(i, SmallWorldFiles.Bytes(i, 9000))]);
        SmallWorldFiles.Flip(world + "-wal", 32 + 24 + 100);
        File.SetLastWriteTime(world, new(2026, 5, 6, 14, 0, 0));
        File.SetLastWriteTime(world + "-wal", new(2026, 5, 6, 19, 0, 0));
        string text = Show("1", "1", "no", "", "");
        Assert.Contains("as it was at 2026-05-06 14:00", text);
        Assert.Contains("made after 2026-05-06 14:00", text);
    }

    /// <summary>A server can have its world anywhere, and its backups are in the data folder all the same.</summary>
    [Fact]
    public void Backups_are_found_wherever_the_world_is()
    {
        Backup(new(2026, 12, 25, 8, 0, 0));
        string elsewhere = Path.Combine(Directory.CreateDirectory(files.At("srv/worlds/one")).FullName, "server.vcdbs");
        File.Move(world, elsewhere);
        string text = Show(elsewhere, "", "");
        Assert.Contains("1 backup by MikeFix", text);
    }

    [Fact]
    public void What_was_cut_off_is_found_without_the_world_and_through_a_link()
    {
        if (OperatingSystem.IsWindows()) return;
        using (var store = WorldStore.Open(world)) store.CopyTo(world + Exchange.New);
        int step = 0;
        Assert.Throws<InvalidOperationException>(() => Exchange.Put(world, "before-restore", () =>
        {
            if (step++ == 6) throw new InvalidOperationException();
        }));
        string elsewhere = Directory.CreateDirectory(files.At("else where")).FullName;
        foreach (var file in Directory.GetFiles(saves)) File.Move(file, Path.Combine(elsewhere, Path.GetFileName(file)));
        string real = Path.Combine(elsewhere, "my world.vcdbs");
        File.CreateSymbolicLink(world, real);
        File.Delete(real);
        Assert.Contains("1  my world", Show(""));
        // As a terminal writes it when a file is dragged into it.
        string text = Show(real.Replace(" ", "\\ "), "1", "", "");
        Assert.Contains("cut off", text);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(real).Verdict);
    }

    // ---- the starter

    (int code, string text) Start(string starter, string folder, string? input, params string[] arguments)
    {
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = folder, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(starter);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        start.Environment["HOME"] = files.At("nobody");
        start.Environment["PATH"] = "/usr/bin:/bin";
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(30_000));
        return (process.ExitCode, output.Result + errors.Result);
    }

    [Fact]
    public void The_starter_takes_paths_from_where_the_player_is_and_gives_the_answer_on()
    {
        if (OperatingSystem.IsWindows()) return;
        WayIn.Make(program, world, warnings.Add);
        Assert.Equal(0, Start("../MikeFix/worlds.sh", saves, "", "check", "my world.vcdbs").code);
        Damage();
        var (code, text) = Start("../MikeFix/worlds.sh", saves, "", "check", "my world.vcdbs");
        Assert.True(code == 1, text);
    }

    [Fact]
    public void Without_dotnet_the_starter_says_so()
    {
        if (OperatingSystem.IsWindows()) return;
        string starter = files.At("starter's.sh");
        File.WriteAllText(starter, WayIn.Script("/nowhere/it's/dotnet").Replace("/usr/share/dotnet", "/nowhere").Replace("command -v dotnet", "true"));
        var (code, text) = Start(starter, "/", "");
        Assert.Equal(2, code);
        Assert.Contains(".NET 10", text);
    }

    [Fact]
    public void Whoever_may_read_the_starter_may_start_it()
    {
        if (OperatingSystem.IsWindows()) return;
        string starter = WayIn.Make(program, world, warnings.Add)!;
        var mode = File.GetUnixFileMode(starter);
        Assert.Equal(mode.HasFlag(UnixFileMode.GroupRead), mode.HasFlag(UnixFileMode.GroupExecute));
        Assert.Equal(mode.HasFlag(UnixFileMode.OtherRead), mode.HasFlag(UnixFileMode.OtherExecute));
        Assert.True(mode.HasFlag(UnixFileMode.UserExecute));
    }

    // ---- damaged so much that it isn't known what it was

    [Theory]
    [InlineData("empty")]
    [InlineData("stub")]
    [InlineData("zeros at the start")]
    public void What_is_no_world_any_more_can_be_replaced_by_a_backup(string how)
    {
        string backup = Backup(new(2026, 12, 25, 8, 0, 0));
        byte[] content = SmallWorldFiles.Read(world);
        if (how == "zeros at the start") Array.Clear(content, 0, 100);
        File.WriteAllBytes(world, how switch { "empty" => [], "stub" => System.Text.Encoding.ASCII.GetBytes("no world".PadRight(64)), _ => content });
        // For an empty file, there is nothing else to choose.
        string text = Show("1", how == "empty" ? "1" : "2", "1", "yes", "", "");
        Assert.Contains("1  my world", text);
        Assert.DoesNotContain("is a normal world", text);
        Assert.True(Verdict.Sound == WorldCheck.Check(world).Verdict, text);
        Assert.True(File.Exists(backup));
    }

    /// <summary>Damage in the log can look like damage in the world. Without the log, it may be sound.</summary>
    [Fact]
    public void With_a_log_there_is_also_the_way_without_it()
    {
        Damage();
        Assert.DoesNotContain("leave out", Show("1", "", ""));
        File.WriteAllBytes(world + "-wal", SmallWorldFiles.Bytes(1, 5000));
        Assert.Contains("leave out", Show("1", "", ""));
    }

    /// <summary>A disk for the backups of several servers.</summary>
    [Fact]
    public void A_folder_that_can_not_be_read_hides_no_other()
    {
        if (OperatingSystem.IsWindows()) return;
        Backup(new(2026, 12, 25, 8, 0, 0));
        string root = files.At("Backups/MikeFix");
        var closed = new[] { "0 first", "zz last" }.Select(name => Path.Combine(Directory.CreateDirectory(Path.Combine(root, name)).FullName, "world.txt")).ToList();
        foreach (var file in closed)
        {
            File.WriteAllText(file, "/somebody/else.vcdbs");
            File.SetUnixFileMode(file, UnixFileMode.None);
        }
        Assert.Single(BackupFolders.Of(world, root));
    }

    [Fact]
    public void A_kept_normal_world_from_before_converting_can_be_restored_from_the_menu()
    {
        string kept = world + ".before-mikefix-1";
        using (var normal = SmallWorldFiles.Connect(kept))
        {
            foreach (var sql in new[]
            {
                "CREATE TABLE chunk (position integer PRIMARY KEY, data BLOB)",
                "CREATE TABLE mapchunk (position integer PRIMARY KEY, data BLOB)",
                "CREATE TABLE mapregion (position integer PRIMARY KEY, data BLOB)",
                "CREATE TABLE gamedata (savegameid integer PRIMARY KEY, data BLOB)",
                "CREATE TABLE playerdata (playerid integer PRIMARY KEY AUTOINCREMENT, playeruid TEXT, data BLOB)",
                "CREATE INDEX index_playeruid on playerdata(playeruid)",
                "insert into gamedata values(1, x'010203')",
                "insert into playerdata(playeruid, data) values('p1', x'0a0b')"
            }) SmallWorldFiles.Run(normal, sql);
        }
        Damage();
        // Menu: 1 (my world) -> 2 (put a backup in its place; 1 is rescue) -> 1 (.before-mikefix-1) -> yes
        string text = Show("1", "2", "1", "yes", "", "");
        Assert.Contains("before-mikefix-1", text);
        Assert.Contains("normal world", text);
        Assert.Equal(Verdict.UnknownFormat, WorldCheck.Check(world).Verdict);
        using var restored = SmallWorldFiles.Connect(world);
        Assert.Equal(new byte[] { 0x0A, 0x0B }, SmallWorldFiles.Run(restored, "select data from playerdata where playeruid='p1'"));
    }
}
