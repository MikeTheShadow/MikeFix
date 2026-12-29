using System;
using System.IO;
using System.Linq;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>What a player can ask for. Each says what it is going to do, and does it only after a yes.</summary>
/// <param name="program">The folder of the program, if it is known. In the data folder, the backups are beside it</param>
internal sealed class Commands(TextReader input, TextWriter output, bool yes, string? program = null)
{
    /// <summary>Beside the world, as in the data folder, and beside the program: a server can have its world anywhere.</summary>
    public string[] Standards(string world) =>
        [Report.StandardBackups(world), .. program == null ? (string[])[] : [Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(program))) ?? "", "Backups", "MikeFix")]];

    public const int Good = 0, NotSound = 1, CouldNot = 2;

    public int Check(string world) => Check(world, out _);

    public int Check(string world, out Verdict verdict)
    {
        verdict = Verdict.Unavailable;
        if (File.Exists(SafeFiles.Real(world) + Exchange.Note)) return Say($"Another world was being put in the place of {Path.GetFileName(world)}, and that was cut off. Use finish", NotSound);
        var report = Report.Of(world);
        foreach (var line in report.Lines()) output.WriteLine(line);
        foreach (var line in Report.Backups(world, Standards(world))) output.WriteLine(line);
        verdict = report.Whole.Verdict;
        return verdict switch
        {
            Verdict.Sound => Good,
            Verdict.UnknownFormat or Verdict.Unavailable => CouldNot,
            _ => NotSound
        };
    }

    public int Finish(string world)
    {
        var outcome = Exchange.Continue(world, out string? kept);
        string beside = kept == null ? "" : $". The {(outcome == Exchange.Outcome.Stayed ? "world as it was before that" : "old one")} lies beside it as {Path.GetFileName(kept)}";
        return outcome switch
        {
            Exchange.Outcome.Nothing => Say("There is nothing to finish", CouldNot),
            Exchange.Outcome.Cleared => Say("The world had not been exchanged yet. It stays as it was", Good),
            Exchange.Outcome.Stayed => Say("The world was changed after this was cut off, so it stays as it is now" + beside, Good),
            Exchange.Outcome.Done => Say("The new world is in place now" + beside, Good),
            _ => Say("The new file was lost or damaged, so the old world is back in its place", Good)
        };
    }

    public int Restore(string world, string backup) => Change(world, "before-restore", world =>
    {
        Ways.Restore(world, backup);
        string real = SafeFiles.Real(backup);
        // What was saved last can be in its log.
        var written = new[] { real, real + "-wal" }.Where(file => Report.Size(file) > 0).Max(File.GetLastWriteTime);
        // Copied to another disk, the file would be from today.
        if (Report.Size(real + "-wal") == 0 && BackupName.Of(Path.GetFileName(real)) is { } name) written = name.Written;
        output.WriteLine($"This puts the backup {Path.GetFileName(backup)} from {written:yyyy-MM-dd HH:mm} ({Age(DateTime.Now - written)}) in the place of {Path.GetFileName(world)}.");
        output.WriteLine("Everything that was built and collected since then is not in it.");
        if (BackupFolders.NumberOf(world + Exchange.New) is not { } other) output.WriteLine("This is a normal world (not a small one), and opens without MikeFix.");
        else if (BackupFolders.NumberOf(world) is { } one && !one.AsSpan().SequenceEqual(other)) output.WriteLine("CAREFUL: this is a backup of ANOTHER world.");
    });

    public int WithoutRest(string world) => Change(world, "with-damaged-log", world =>
    {
        var loss = Ways.WithoutRest(world);
        string log = Path.GetFileName(world) + "-wal";
        if (loss.Bytes == 0) output.WriteLine($"All {loss.Kept} saves in {log} could be read again. Nothing is lost.");
        else
        {
            output.WriteLine($"{log} holds what was saved last. {(loss.Kept == 0 ? "None of it" : $"The first {loss.Kept} saves of it")} can be used; the rest, {Report.Readable(loss.Bytes)}, is left out.");
            // Of the world file: when the log was folded last. So that is what is there without the log.
            var from = File.GetLastWriteTime(world);
            string when = loss.Kept == 0 ? $"at {from:yyyy-MM-dd HH:mm}" : $"at some time between {from:yyyy-MM-dd HH:mm} and {File.GetLastWriteTime(world + "-wal"):yyyy-MM-dd HH:mm}";
            output.WriteLine($"The world is then as it was {when}. A backup made after {(loss.Kept == 0 ? $"{from:yyyy-MM-dd HH:mm}" : "that")} is the better choice.");
        }
    });

    public int ToNormal(string world) => Change(world, "small", world =>
    {
        int records = Ways.ToNormal(world);
        output.WriteLine($"This makes {Path.GetFileName(world)} a normal world again, which opens without MikeFix. All {records} records have been compared, and all are the same.");
        output.WriteLine($"It becomes {Report.Readable(Report.Size(world + Exchange.New))} big.");
    });

    public int Rescue(string world, string backup) => Change(world, "damaged", world =>
    {
        var replaced = Ways.Rescue(world, backup);
        output.WriteLine($"{replaced.Count} damaged {(replaced.Count == 1 ? "record is" : "records are")} in the backup exactly as last saved: {string.Join(", ", replaced.Take(10))}{(replaced.Count > 10 ? " …" : "")}");
        output.WriteLine("With them the world is sound again, and nothing is lost.");
    });

    /// <param name="prepare">Makes the new file and says what it is. Gets the real file, if the world is a link</param>
    int Change(string world, string oldName, Action<string> prepare)
    {
        world = SafeFiles.Real(world);
        // Until the end: nobody else may put anything there while the player thinks about the question.
        using var alone = Exchange.Alone(world);
        if (Exchange.Continue(world, alone: true) != Exchange.Outcome.Nothing) return Say("Something from last time was cut off, and is finished now. Look at the world with check, and start again if you still want this", CouldNot);
        var made = Exchange.StateOf(world);
        output.WriteLine("This can take a while. The world itself isn't touched yet.");
        try
        {
            prepare(world);
            if (!Agreed()) return Say("Nothing was changed.", CouldNot);
            string old = Exchange.Put(world, oldName, made: made, alone: true);
            return Say($"Done. {(File.Exists(old) ? $"The old world is kept as {Path.GetFileName(old)}, beside it. Delete it when you are sure that all is well" : "")}", Good);
        }
        catch (NotPossibleException e)
        {
            return Say(e.Message + ". Nothing was changed.", CouldNot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(world + Exchange.Note))
        {
            return Say($"This was stopped in the middle: {e.Message}. Nothing is lost. Use finish when that is out of the way", CouldNot);
        }
        finally
        {
            // If anything is still there, it wasn't used.
            try
            {
                if (!File.Exists(world + Exchange.Note)) Exchange.RemovePrepared(world);
            }
            // The next start takes it away.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    bool Agreed()
    {
        if (yes) return true;
        output.Write("The old world is kept. Do it? Type yes: ");
        output.Flush();
        string answer = input.ReadLine() ?? "";
        output.WriteLine();
        return answer.Trim().Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    static string Age(TimeSpan age) => age.TotalMinutes switch
    {
        < 0 => "in the future: the clock was changed",
        < 90 => $"{age.TotalMinutes:0} minutes ago",
        < 60 * 36 => $"{age.TotalHours:0} hours ago",
        _ => $"{age.TotalDays:0} days ago"
    };

    int Say(string text, int code)
    {
        output.WriteLine(text);
        return code;
    }
}
