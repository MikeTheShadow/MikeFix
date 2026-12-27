using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>For whoever starts the program without knowing its commands: shows the worlds, says how one is, and offers only what can help.</summary>
/// <param name="program">The folder of the program. In the data folder, the worlds are beside it</param>
internal sealed class Menu(TextReader input, TextWriter output, string program)
{
    readonly Commands commands = new(input, output, false, program);

    string Data => Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(program))) ?? "";

    public int Show()
    {
        output.WriteLine("MikeFix, for worlds that were made smaller. Close the game or the server first.");
        while (true)
        {
            var worlds = Worlds();
            output.WriteLine();
            for (int i = 0; i < worlds.Count; i++) output.WriteLine($"  {i + 1}  {Path.GetFileNameWithoutExtension(worlds[i])}   ({worlds[i]})");
            if (worlds.Count == 0) output.WriteLine("  No world that was made smaller was found.");
            if (Ask("Which world? Its number, or the path of another one. Only Enter ends this") is not { } answer) return Commands.Good;
            if (Pick(worlds, answer) is { } world) One(world);
            else output.WriteLine($"There is no {answer}.");
        }
    }

    /// <summary>One world, until the player has enough of it.</summary>
    void One(string world)
    {
        while (true)
        {
            output.WriteLine();
            var ways = new List<(string text, Action work)>();
            Safely(() => ways = Ways(world));
            if (ways.Count == 0) return;
            output.WriteLine();
            for (int i = 0; i < ways.Count; i++) output.WriteLine($"  {i + 1}  {ways[i].text}");
            if (Ask("What shall be done? Its number. Only Enter goes back, and changes nothing") is not { } answer) return;
            if (Pick(ways, answer) is { work: { } work }) Safely(work);
            else output.WriteLine($"There is no {answer}.");
        }
    }

    /// <summary>Says how the world is. What it needs most comes first.</summary>
    List<(string, Action)> Ways(string world)
    {
        if (File.Exists(SafeFiles.Real(world) + Exchange.Note))
        {
            commands.Check(world);
            return [("finish what was cut off", () => commands.Finish(world))];
        }
        if (File.Exists(world) && IsNormal(world))
        {
            output.WriteLine($"{Path.GetFileName(world)} is a normal world. The game opens it without MikeFix.");
            return [];
        }
        var restore = ("put a backup, or an old world that was kept, in its place", (Action)(() => WithCopy(world, copy => commands.Restore(world, copy))));
        var normal = ("make it a normal world again, which opens without MikeFix", (Action)(() => commands.ToNormal(world)));
        var withoutRest = ("leave out the part of the log that can't be used", (Action)(() => commands.WithoutRest(world)));
        commands.Check(world, out var verdict);
        if (verdict == Verdict.Unavailable && File.Exists(world))
        {
            output.WriteLine("That says nothing about the world itself. Close the game or the server, and look at who may read and change the file.");
            output.WriteLine("If the disk is broken: each backup is a complete world, and can be copied to another disk.");
        }
        return verdict switch
        {
            Verdict.Sound => [normal, restore],
            Verdict.DamagedLog or Verdict.BadLog => [withoutRest, restore],
            Verdict.Damaged => [("replace only the damaged records, from a backup that still has them", () => WithCopy(world, copy => commands.Rescue(world, copy))),
                .. Report.Size(SafeFiles.Real(world) + "-wal") > 0 ? new[] { withoutRest } : [], restore],
            // A backup would only take something away from a world that may well be sound.
            Verdict.Unavailable when File.Exists(world) => [("look again", () => { })],
            // Empty, or something else. A small world of a later version of MikeFix is sound, and only needs that version.
            Verdict.UnknownFormat when !IsSmall(world) => [restore],
            _ => []
        };
    }

    void WithCopy(string world, Action<string> work)
    {
        var copies = Copies(world);
        output.WriteLine();
        for (int i = 0; i < copies.Count; i++) output.WriteLine($"  {i + 1}  {copies[i].text}");
        if (copies.Count == 0) output.WriteLine("  No backup by MikeFix was found.");
        if (Ask("Which one? Its number, or the path of another one. Only Enter goes back") is not { } answer) return;
        if (Pick(copies, answer) is { file: { } file }) work(file);
        else if (Path_(answer) is { } other) work(other);
        else output.WriteLine($"There is no {answer}.");
    }

    /// <summary>The backups, the newest first, and then what was kept beside the world.</summary>
    List<(string text, string file)> Copies(string world)
    {
        world = SafeFiles.Real(world);
        var copies = BackupFolders.Of(world, commands.Standards(world))
            .Select(backup => ($"backup from {backup.Name.Written:yyyy-MM-dd HH:mm}, {Report.Readable(Report.Size(backup.File))}", backup.File)).ToList();
        string name = Path.GetFileName(world);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(world)!, name + ".*").Where(file => Regex.IsMatch(Path.GetFileName(file)[name.Length..], @"^\.[a-z-]+-\d+$")).OrderByDescending(File.GetLastWriteTimeUtc))
        {
            copies.Add(($"{Path.GetFileName(file)}, kept beside the world, last changed {File.GetLastWriteTime(file):yyyy-MM-dd HH:mm}", file));
        }
        return copies;
    }

    /// <summary>All small worlds, and those of which nobody can say what they are.</summary>
    List<string> Worlds()
    {
        string known = Path.Combine(program, WayIn.Known), saves = Path.Combine(Data, "Saves");
        var all = Directory.Exists(saves) ? Directory.GetFiles(saves, "*.vcdbs").Order(StringComparer.OrdinalIgnoreCase).ToList() : [];
        if (File.Exists(known)) all.AddRange(File.ReadAllLines(known).Where(line => line.Length > 0));
        return [.. all.Distinct().Where(world => File.Exists(SafeFiles.Real(world) + Exchange.Note) || File.Exists(world) && !IsNormal(world))];
    }

    static bool IsSmall(string world)
    {
        try
        {
            using var connection = WorldCheck.Open(world, SqliteOpenMode.ReadOnly, 1);
            return WorldCheck.IsSmall(connection);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The log of a normal world can make a small one look normal. The game asks in the same way.</summary>
    static bool IsNormal(string world)
    {
        try
        {
            if (WorldCheck.IsSmallWithoutLog(world)) return false;
            using var connection = WorldCheck.Open(world, SqliteOpenMode.ReadOnly, 1);
            // SQLite takes an empty file for a world without anything in it.
            using var command = connection.CreateCommand();
            command.CommandText = "select count(*) from sqlite_master";
            return Convert.ToInt64(command.ExecuteScalar()) > 0 && !WorldCheck.IsSmall(connection);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- questions

    /// <summary>Null if nothing was typed, or if there is nobody to type any more.</summary>
    string? Ask(string question)
    {
        output.WriteLine();
        output.Write(question + ": ");
        output.Flush();
        string answer = (input.ReadLine() ?? "").Trim();
        output.WriteLine();
        return answer.Length > 0 ? answer : null;
    }

    static T? Pick<T>(List<T> all, string answer) => int.TryParse(answer, out int number) && number >= 1 && number <= all.Count ? all[number - 1] : default;

    string? Pick(List<string> all, string answer) => Pick<string>(all, answer) ?? Path_(answer);

    /// <summary>Dragged into the window, a path often comes in quotes, or with a backslash before each space. While something is cut off, there may be no world.</summary>
    static string? Path_(string answer)
    {
        string file = answer.Trim('"', '\'');
        foreach (var each in OperatingSystem.IsWindows() ? [file] : new[] { file, Regex.Replace(file, @"\\(.)", "$1") })
        {
            if (File.Exists(each) || File.Exists(SafeFiles.Real(each) + Exchange.Note)) return Path.GetFullPath(each);
        }
        return null;
    }

    void Safely(Action work)
    {
        try { work(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or WorldDamagedException) { output.WriteLine($"That didn't work: {e.Message}"); }
    }
}
