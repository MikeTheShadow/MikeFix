using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Puts this file as a program into a folder of its own in the data folder, with the files of SQLite and something to start it. It is needed on the day
/// when the game or the mod doesn't start any more, so it has to be there before that, and may not need either.
/// </summary>
internal static class WayIn
{
    /// <summary>The worlds that were opened, for the program: a server can have its world anywhere.</summary>
    public const string Known = "worlds.txt";
    const string Program = "MikeFix.dll";

    static readonly string[] managed = ["Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.batteries_v2.dll", "SQLitePCLRaw.core.dll", "SQLitePCLRaw.provider.e_sqlite3.dll"];

    static string Native => OperatingSystem.IsWindows() ? "e_sqlite3.dll" : OperatingSystem.IsMacOS() ? "libe_sqlite3.dylib" : "libe_sqlite3.so";
    static string Starter => OperatingSystem.IsWindows() ? "worlds.cmd" : OperatingSystem.IsMacOS() ? "worlds.command" : "worlds.sh";

    /// <summary>What a player starts to get to the program, once that is known.</summary>
    public static string? HowToStart;

    /// <summary>What to start if the program lies in this folder. The program itself knows no other way.</summary>
    public static string StarterIn(string folder) => Path.Combine(folder, Starter) is var file && File.Exists(file) ? file : $"dotnet {Path.Combine(folder, Program)}";

    /// <returns>What to start. Null if the folder can't be made, which is no reason to keep the world closed</returns>
    public static string? Make(string folder, string world, Action<string> warn)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string theirs = Path.GetDirectoryName(typeof(SqliteConnection).Assembly.Location)!, game = Path.Combine(AppContext.BaseDirectory, "Lib");
            // The world is open, so this one is loaded, wherever it was found.
            string? loaded = LoadedAs(Native);
            Copy(typeof(WayIn).Assembly.Location, Path.Combine(folder, Program));
            foreach (var name in managed.Append(Native))
            {
                string? found = name == Native ? loaded : null;
                found ??= new[] { theirs, game, AppContext.BaseDirectory }.Select(place => Path.Combine(place, name)).FirstOrDefault(File.Exists);
                Copy(found ?? throw new FileNotFoundException($"{name} was not found in {theirs}"), Path.Combine(folder, name));
            }
            // Loads it, if nobody has yet. Without it, packed land can't be opened.
            _ = ZstdLibrary.MostPacked;
            Copy(ZstdLibrary.Place ?? LoadedAs("libzstd") ?? throw new FileNotFoundException($"{ZstdLibrary.Name} was not found"), Path.Combine(folder, ZstdLibrary.Name));
            Write(Path.Combine(folder, Path.ChangeExtension(Program, ".runtimeconfig.json")),
                """{ "runtimeOptions": { "tfm": "net10.0", "rollForward": "LatestMajor", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""");
            string starter = Path.Combine(folder, Starter), known = Path.Combine(folder, Known);
            Write(starter, Script(Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))), true);
            var worlds = File.Exists(known) ? File.ReadAllLines(known) : [];
            if (!worlds.Contains(world)) Write(known, string.Join('\n', worlds.Append(world)) + "\n");
            return HowToStart = starter;
        }
        // Whatever it is: the world matters more.
        catch (Exception e)
        {
            warn($"The program for the outside could not be put into {folder}: {e.Message}");
            return null;
        }
    }

    static string? LoadedAs(string name)
    {
        using var process = Process.GetCurrentProcess();
        return process.Modules.Cast<ProcessModule>().FirstOrDefault(module => module.ModuleName.StartsWith(name, StringComparison.OrdinalIgnoreCase))?.FileName;
    }

    /// <summary>
    /// It doesn't go into its own folder, because a player may give paths from where they are. The window stays open if something went wrong, but only without
    /// arguments: a script of an admin must not wait.
    /// </summary>
    /// <param name="dotnet">What runs the game now. If that is gone, any other will do</param>
    public static string Script(string dotnet) => OperatingSystem.IsWindows() ? ForWindows(dotnet) : ForOthers(dotnet);

    public static string ForWindows(string dotnet) => string.Join("\r\n",
        "@echo off",
        "setlocal DisableDelayedExpansion",
        "chcp 65001 >nul",
        $"set \"dotnet={dotnet.Replace("%", "%%")}\"",
        "if not exist \"%dotnet%\" set \"dotnet=%ProgramFiles%\\dotnet\\dotnet.exe\"",
        "if not exist \"%dotnet%\" set \"dotnet=dotnet\"",
        $"\"%dotnet%\" \"%~dp0{Program}\" %*",
        "set \"code=%errorlevel%\"",
        $"if \"%code%\"==\"9009\" echo {Missing}",
        "if \"%~1\"==\"\" pause",
        "exit /b %code%", "");

    public static string ForOthers(string dotnet) => string.Join('\n',
        "#!/bin/sh",
        "here=$(dirname -- \"$0\")",
        $"dotnet='{dotnet.Replace("'", "'\\''")}'",
        "for other in \"$(command -v dotnet)\" /usr/local/share/dotnet/dotnet /usr/share/dotnet/dotnet /opt/homebrew/bin/dotnet \"$HOME/.dotnet/dotnet\"; do",
        "  [ -x \"$dotnet\" ] && break",
        "  dotnet=$other",
        "done",
        "if [ -x \"$dotnet\" ]; then",
        $"  \"$dotnet\" \"${{here%/}}/{Program}\" \"$@\"",
        "  code=$?",
        "else",
        $"  echo \"{Missing}\"",
        "  code=2",
        "fi",
        "if [ $code -ne 0 ] && [ $# -eq 0 ] && [ -t 0 ]; then",
        "  echo \"Press Enter to close this.\"",
        "  read -r _",
        "fi",
        "exit $code", "");

    const string Missing = ".NET 10 was not found. The game needs it as well. Get the runtime from https://dotnet.microsoft.com/download and start this again.";

    static void Copy(string from, string to) => Write(to, File.ReadAllBytes(from));

    static void Write(string file, string text, bool program = false) => Write(file, Encoding.UTF8.GetBytes(text), program);

    /// <summary>Not again and again: the program may be running, and then Windows doesn't let its files be replaced.</summary>
    /// <param name="program">If it is to be started. On a server, an admin is often another user than the game</param>
    static void Write(string file, byte[] content, bool program = false)
    {
        if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(content)) return;
        File.WriteAllBytes(file + SafeFiles.Unfinished, content);
        SafeFiles.Flush(file + SafeFiles.Unfinished);
        if (program && !OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(file + SafeFiles.Unfinished);
            foreach (var (read, start) in new[] { (UnixFileMode.UserRead, UnixFileMode.UserExecute), (UnixFileMode.GroupRead, UnixFileMode.GroupExecute), (UnixFileMode.OtherRead, UnixFileMode.OtherExecute) })
            {
                if (mode.HasFlag(read)) mode |= start;
            }
            // Some disks know no such rights. Then it can still be started with sh.
            try { File.SetUnixFileMode(file + SafeFiles.Unfinished, mode); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        SafeFiles.Replace(file + SafeFiles.Unfinished, file);
    }
}
