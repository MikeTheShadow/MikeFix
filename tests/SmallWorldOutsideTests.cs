using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Xunit;

namespace MikeFix.Tests;

/// <summary>
/// The mod's own file as a program, each time in a new process and in a folder with nothing else in it. All it gets of the game are the files of SQLite and zstd.
/// </summary>
public sealed class SmallWorldOutsideTests : IDisposable
{
    readonly SmallWorldFiles files = new();
    readonly string program, game;

    public SmallWorldOutsideTests()
    {
        program = Directory.CreateDirectory(files.At("program")).FullName;
        game = Directory.CreateDirectory(files.At("a game (with spaces)")).FullName;
        string own = Path.GetDirectoryName(typeof(WorldCheck).Assembly.Location)!, lib = Directory.CreateDirectory(Path.Combine(game, "Lib")).FullName;
        foreach (var name in new[] { "MikeFix.dll", "MikeFix.runtimeconfig.json" }) File.Copy(Path.Combine(own, name), Path.Combine(program, name));
        string theirs = Path.Combine(Environment.GetEnvironmentVariable("VINTAGE_STORY") ?? "/opt/vintagestory", "Lib");
        foreach (var file in Directory.GetFiles(theirs).Where(file => file.Contains("sqlite", StringComparison.OrdinalIgnoreCase) || file.Contains("zstd", StringComparison.OrdinalIgnoreCase))) File.Copy(file, Path.Combine(lib, Path.GetFileName(file)));
    }

    public void Dispose() => files.Dispose();

    (int code, string text) Run(string? answers, params string[] arguments)
    {
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo(dotnet) { WorkingDirectory = program, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(program, "MikeFix.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["VINTAGE_STORY"] = game;
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
        if (answers != null) process.StandardInput.Write(answers);
        process.StandardInput.Close();
        if (!process.WaitForExit(30_000))
        {
            process.Kill();
            throw new TimeoutException("The program didn't end");
        }
        return (process.ExitCode, output.Result + errors.Result);
    }

    /// <summary>Everything beside the world, but not the empty files that SQLite makes for reading.</summary>
    string[] State() => [.. Directory.GetFiles(files.Folder).Where(file => new FileInfo(file).Length > 0 && !file.EndsWith("-shm")).Order()
        .Select(file => Path.GetFileName(file) + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(SmallWorldFiles.Read(file))))];

    [Fact]
    public void A_sound_world_is_called_sound_without_the_game()
    {
        string world = files.Make("my world [1] ü.vcdbs");
        var before = State();
        var (code, text) = Run(null, "check", world);
        Assert.True(code == 0, text);
        Assert.Contains("sound", text);
        Assert.Equal(before, State());
    }

    [Fact]
    public void A_world_with_saves_in_its_log_is_checked_with_them()
    {
        string world = files.Make("world.vcdbs");
        using (var store = WorldStore.Open(world)) store.Save(RecordKind.Chunk, [(77, [1, 2, 3])]);
        var before = State();
        var (code, text) = Run(null, "check", world);
        Assert.True(code == 0, text);
        Assert.Contains("world.vcdbs-wal", text);
        Assert.Equal(before, State());
    }

    [Fact]
    public void All_that_is_damaged_is_named()
    {
        string world = files.Make("world.vcdbs");
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position in (0, $1)", SmallWorldFiles.Chunk(3, 0));
        var (code, text) = Run(null, "check", world);
        Assert.True(code == 1, text);
        Assert.Contains("mf_chunk 0 is damaged", text);
        Assert.Contains($"mf_chunk {SmallWorldFiles.Chunk(3, 0)} is damaged", text);
    }

    [Fact]
    public void A_log_that_is_damaged_in_the_middle_is_told_apart_from_a_damaged_world()
    {
        string world = files.Make("world.vcdbs");
        using (var store = WorldStore.Open(world))
        {
            for (int i = 0; i < 3; i++) store.Save(RecordKind.Chunk, [(77 + i, SmallWorldFiles.Bytes(i, 9000))]);
        }
        SmallWorldFiles.Flip(world + "-wal", 32 + 24 + 500);
        var before = State();
        var (code, text) = Run(null, "check", world);
        Assert.True(code == 1, text);
        Assert.Contains("without world.vcdbs-wal: sound", text);
        Assert.Equal(before, State());
    }

    [Theory]
    [InlineData("missing.vcdbs")]
    [InlineData("plain.vcdbs")]
    [InlineData("newer.vcdbs")]
    public void What_it_can_not_judge_is_not_called_damaged(string name)
    {
        if (name == "plain.vcdbs")
        {
            using var plain = SmallWorldFiles.Connect(files.At(name));
            SmallWorldFiles.Run(plain, "create table chunk(position integer primary key, data blob)");
        }
        if (name == "newer.vcdbs")
        {
            using var newer = SmallWorldFiles.Connect(files.Make(name));
            SmallWorldFiles.Run(newer, "update mf_state set format=2");
        }
        var (code, text) = Run(null, "check", files.At(name));
        Assert.True(code == 2, text);
        Assert.Equal(name != "missing.vcdbs", File.Exists(files.At(name)));
    }

    /// <summary>SQLite would undo that step, which changes the file. Nobody has agreed to that.</summary>
    [Fact]
    public void A_step_that_was_cut_off_is_left_alone()
    {
        string world = files.Make("world.vcdbs");
        File.WriteAllBytes(world + "-journal", SmallWorldFiles.Bytes(1, 600));
        var before = State();
        var (code, text) = Run(null, "check", world);
        Assert.True(code == 2, text);
        Assert.Contains("world.vcdbs-journal", text);
        Assert.Equal(before, State());
    }

    [Theory]
    [InlineData("help")]
    [InlineData("check")]
    [InlineData("nonsense", "x")]
    public void It_says_how_it_is_used(params string[] arguments)
    {
        var (code, text) = Run(null, arguments);
        Assert.Equal(arguments[0] == "help" ? 0 : 2, code);
        Assert.Contains("check <world>", text);
    }

    [Fact]
    public void Without_SQLite_it_says_what_is_missing()
    {
        Directory.Delete(Path.Combine(game, "Lib"), true);
        string world = files.Make("world.vcdbs");
        var (code, text) = Run(null, "check", world, "--game", files.At("nothing"));
        Assert.True(code == 2, text);
        Assert.Contains("--game", text);
        Assert.DoesNotContain("   at ", text);
    }

    string WorldWithBackup()
    {
        string world = files.Make("world.vcdbs");
        using var store = WorldStore.Open(world);
        store.CopyTo(files.At("backup.vcdbs"));
        store.Save(RecordKind.Chunk, [(77, [1])]);
        return world;
    }

    static byte[]? Chunk77(string world)
    {
        using var store = WorldStore.Open(world);
        return store.Read(RecordKind.Chunk, 77);
    }

    [Theory]
    [InlineData("no\n")]
    [InlineData("")]
    [InlineData("\n")]
    public void Without_a_yes_nothing_is_changed(string answer)
    {
        string world = WorldWithBackup();
        var before = State();
        var (code, text) = Run(answer, "restore", world, files.At("backup.vcdbs"));
        Assert.True(code == 2, text);
        Assert.Contains("Nothing was changed", text);
        Assert.Equal(before, State());
    }

    [Fact]
    public void With_a_yes_the_backup_is_there_and_the_old_world_is_kept()
    {
        string world = WorldWithBackup();
        var (code, text) = Run("yes\n", "restore", world, files.At("backup.vcdbs"));
        Assert.True(code == 0, text);
        Assert.Null(Chunk77(world));
        Assert.Contains("world.vcdbs.before-restore-1", text);
        Assert.Equal([1], Chunk77(world + ".before-restore-1"));
        // And back again.
        (code, text) = Run(null, "restore", world, world + ".before-restore-1", "--yes");
        Assert.True(code == 0, text);
        Assert.Equal([1], Chunk77(world));
    }

    [Fact]
    public void A_backup_of_another_world_is_called_that()
    {
        string world = WorldWithBackup();
        using (var store = WorldStore.Open(files.Make("other.vcdbs"))) store.CopyTo(files.At("other-backup.vcdbs"));
        Assert.Contains("ANOTHER world", Run("no\n", "restore", world, files.At("other-backup.vcdbs")).text);
        Assert.DoesNotContain("ANOTHER world", Run("no\n", "restore", world, files.At("backup.vcdbs")).text);
    }

    [Fact]
    public void Each_way_can_be_gone_from_the_outside()
    {
        string world = WorldWithBackup();
        var (code, text) = Run("yes\n", "to-normal", world);
        Assert.True(code == 0, text);
        using (var normal = SmallWorldFiles.Connect(world)) Assert.Equal(41L, SmallWorldFiles.Run(normal, "select count(*) from chunk"));
        Assert.Equal([1], Chunk77(world + ".small-1"));

        world = files.At("second.vcdbs");
        File.Copy(files.At("backup.vcdbs"), world);
        using (var store = WorldStore.Open(world)) for (int i = 0; i < 3; i++) store.Save(RecordKind.Chunk, [(77, [(byte)i]), (80 + i, SmallWorldFiles.Bytes(i, 9000))]);
        byte[] log = SmallWorldFiles.Read(world + "-wal");
        SmallWorldFiles.Flip(world + "-wal", 32 + 24 + 500);
        (code, text) = Run("yes\n", "without-rest", world);
        Assert.True(code == 0, text);
        Assert.Null(Chunk77(world));
        Assert.Equal(log.Length, new FileInfo(world + ".with-damaged-log-1-wal").Length);

        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        (code, text) = Run("yes\n", "rescue", world, files.At("backup.vcdbs"));
        Assert.True(code == 0, text);
        Assert.Contains("mf_chunk 0", text);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    /// <summary>As in the data folder: Saves and Backups beside each other. The newest backup is damaged by now, so the one before it is named.</summary>
    [Fact]
    public void It_names_the_newest_backup_that_is_sound()
    {
        string world = Path.Combine(Directory.CreateDirectory(files.At("Saves")).FullName, "world.vcdbs"), root = Path.Combine(files.At("Backups"), "MikeFix");
        File.Move(files.Make("made"), world);
        long time = 1_000_000;
        var now = new DateTime(2026, 12, 27, 12, 0, 0);
        using (var store = WorldStore.Open(world, () => time))
        {
            var backups = new Backups(store, new(1, 3, 0, ""), root, () => time, () => now, text => throw new InvalidOperationException(text), _ => { }) { Room = _ => long.MaxValue };
            for (byte i = 0; i < 3; i++)
            {
                store.SavePlayer("a", [i]);
                time += 120_000;
                now = now.AddHours(1);
                backups.Tick();
                backups.Wait();
            }
        }
        string[] made = [.. Directory.GetFiles(root, "*.vcdbs", SearchOption.AllDirectories).Order()];
        Assert.Equal(3, made.Length);
        SmallWorldFiles.Flip(made[2], (int)new FileInfo(made[2]).Length / 2);
        File.WriteAllBytes(world, new byte[9000]);
        var (code, text) = Run(null, "check", world);
        Assert.Equal(1, code);
        Assert.Contains("3 backups", text);
        Assert.Contains(made[1], text);
        Assert.DoesNotContain(made[0], text);
        Assert.Contains("1 newer one is damaged", text);
        // What it says can be used as it is.
        (code, text) = Run("yes\n", "restore", world, made[1]);
        Assert.True(code == 0, text);
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void What_was_cut_off_is_finished_before_anything_else()
    {
        string world = WorldWithBackup();
        File.Copy(files.At("backup.vcdbs"), world + Exchange.New);
        int step = 0;
        Assert.Throws<InvalidOperationException>(() => Exchange.Put(world, "before-restore", () =>
        {
            if (SmallWorldFiles.Read(world).Length == 64 && step++ == 1) throw new InvalidOperationException();
        }));
        var before = State();
        var (code, text) = Run(null, "check", world);
        Assert.True(code == 1, text);
        Assert.Contains("finish", text);
        Assert.Equal(before, State());
        (code, text) = Run(null, "finish", world);
        Assert.True(code == 0, text);
        Assert.Null(Chunk77(world));
        Assert.Equal([1], Chunk77(world + ".before-restore-1"));
        Assert.Equal(2, Run(null, "finish", world).code);
    }

    [Fact]
    public void A_world_that_can_not_be_helped_is_not_an_error_of_the_program()
    {
        string world = WorldWithBackup();
        var (code, text) = Run("yes\n", "without-rest", world);
        Assert.True(code == 2, text);
        Assert.Contains("nothing to leave out", text);
        Assert.DoesNotContain("   at ", text);
    }
}
