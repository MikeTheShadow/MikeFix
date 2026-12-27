using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;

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

    /// <returns>What to start. Null if the folder can't be made, which is no reason to keep the world closed</returns>
    public static string? Make(string folder, string world, Action<string> warn)
    {
        try
        {
            Directory.CreateDirectory(folder);
            string theirs = Path.GetDirectoryName(typeof(SqliteConnection).Assembly.Location)!, game = Path.Combine(AppContext.BaseDirectory, "Lib");
            // The world is open, so this one is loaded, wherever it was found.
            using var process = Process.GetCurrentProcess();
            string? loaded = process.Modules.Cast<ProcessModule>().FirstOrDefault(module => module.ModuleName == Native)?.FileName;
            Copy(typeof(WayIn).Assembly.Location, Path.Combine(folder, Program));
            foreach (var name in managed.Append(Native))
            {
                string? found = name == Native ? loaded : null;
                found ??= new[] { theirs, game, AppContext.BaseDirectory }.Select(place => Path.Combine(place, name)).FirstOrDefault(File.Exists);
                Copy(found ?? throw new FileNotFoundException($"{name} was not found in {theirs}"), Path.Combine(folder, name));
            }
            Write(Path.Combine(folder, Path.ChangeExtension(Program, ".runtimeconfig.json")),
                """{ "runtimeOptions": { "tfm": "net10.0", "rollForward": "LatestMajor", "framework": { "name": "Microsoft.NETCore.App", "version": "10.0.0" } } }""");
            string starter = Path.Combine(folder, Starter), known = Path.Combine(folder, Known);
            Write(starter, Script(Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(starter, File.GetUnixFileMode(starter) | UnixFileMode.UserExecute);
            var worlds = File.Exists(known) ? File.ReadAllLines(known) : [];
            if (!worlds.Contains(world)) Write(known, string.Join('\n', worlds.Append(world)) + "\n");
            return starter;
        }
        // Whatever it is: the world matters more.
        catch (Exception e)
        {
            warn($"The program for the outside could not be put into {folder}: {e.Message}");
            return null;
        }
    }

    /// <param name="dotnet">What runs the game now. If that is gone, any other will do</param>
    public static string Script(string dotnet) => OperatingSystem.IsWindows()
        ? $"@echo off\r\nchcp 65001 >nul\r\ncd /d \"%~dp0\"\r\nset \"dotnet={dotnet.Replace("%", "%%")}\"\r\nif not exist \"%dotnet%\" set \"dotnet=dotnet\"\r\n\"%dotnet%\" {Program} %*\r\npause\r\n"
        : $"#!/bin/sh\ncd \"$(dirname \"$0\")\" || exit 2\ndotnet='{dotnet.Replace("'", "'\\''")}'\n[ -x \"$dotnet\" ] || dotnet=dotnet\nexec \"$dotnet\" {Program} \"$@\"\n";

    static void Copy(string from, string to) => Write(to, File.ReadAllBytes(from));

    static void Write(string file, string text) => Write(file, Encoding.UTF8.GetBytes(text));

    /// <summary>Not again and again: the program may be running, and then Windows doesn't let its files be replaced.</summary>
    static void Write(string file, byte[] content)
    {
        if (File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(content)) return;
        File.WriteAllBytes(file + SafeFiles.Unfinished, content);
        SafeFiles.Flush(file + SafeFiles.Unfinished);
        SafeFiles.Replace(file + SafeFiles.Unfinished, file);
    }
}
