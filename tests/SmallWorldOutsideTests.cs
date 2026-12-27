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
/// The mod's own file as a program, each time in a new process and in a folder with nothing else in it. All it gets of the game are the files of SQLite.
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
        foreach (var file in Directory.GetFiles(theirs).Where(file => file.Contains("sqlite", StringComparison.OrdinalIgnoreCase))) File.Copy(file, Path.Combine(lib, Path.GetFileName(file)));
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
        .Select(file => Path.GetFileName(file) + " " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))];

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
}
