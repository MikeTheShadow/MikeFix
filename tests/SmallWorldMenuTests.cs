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

    string Hash() => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(world)));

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
        Assert.Equal(File.ReadAllBytes(typeof(WayIn).Assembly.Location), File.ReadAllBytes(Path.Combine(program, "MikeFix.dll")));
        Assert.Equal([world, files.At("second.vcdbs")], File.ReadAllLines(Path.Combine(program, WayIn.Known)));
    }

    [Fact]
    public void Without_a_folder_the_world_opens_all_the_same()
    {
        File.WriteAllText(program, "a file where the folder should be");
        Assert.Null(WayIn.Make(program, world, warnings.Add));
        Assert.Contains(program, Assert.Single(warnings));
    }
}
