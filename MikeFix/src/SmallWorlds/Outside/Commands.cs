using System;
using System.IO;
using System.Linq;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>What a player can ask for. Each says what it is going to do, and does it only after a yes.</summary>
internal sealed class Commands(TextReader input, TextWriter output, bool yes)
{
    public const int Good = 0, NotSound = 1, CouldNot = 2;

    public int Check(string world) => Check(world, out _);

    public int Check(string world, out Verdict verdict)
    {
        verdict = Verdict.Unavailable;
        if (File.Exists(SafeFiles.Real(world) + Exchange.Note)) return Say($"Another world was being put in the place of {Path.GetFileName(world)}, and that was cut off. Use finish", NotSound);
        var report = Report.Of(world);
        foreach (var line in report.Lines()) output.WriteLine(line);
        foreach (var line in Report.Backups(world, Report.StandardBackups(world))) output.WriteLine(line);
        verdict = report.Whole.Verdict;
        return verdict switch
        {
            Verdict.Sound => Good,
            Verdict.UnknownFormat or Verdict.Unavailable => CouldNot,
            _ => NotSound
        };
    }

    public int Finish(string world) => Exchange.Continue(world) switch
    {
        Exchange.Outcome.Nothing => Say("There is nothing to finish", CouldNot),
        Exchange.Outcome.Cleared => Say("The world had not been exchanged yet. It stays as it was", Good),
        Exchange.Outcome.Done => Say("The new world is in place now, and the old one lies beside it", Good),
        _ => Say("The new file was lost or damaged, so the old world is back in its place", Good)
    };

    public int Restore(string world, string backup) => Change(world, "before-restore", () =>
    {
        Ways.Restore(world, backup);
        var written = File.GetLastWriteTime(SafeFiles.Real(backup));
        output.WriteLine($"This puts the backup {Path.GetFileName(backup)} from {written:yyyy-MM-dd HH:mm} ({Age(DateTime.Now - written)}) in the place of {Path.GetFileName(world)}.");
        output.WriteLine("Everything that was built and collected since then is not in it.");
        if (BackupFolders.NumberOf(world) is { } one && BackupFolders.NumberOf(world + Exchange.New) is { } other && !one.AsSpan().SequenceEqual(other)) output.WriteLine("CAREFUL: this is a backup of ANOTHER world.");
    });

    public int WithoutRest(string world) => Change(world, "with-damaged-log", () =>
    {
        var loss = Ways.WithoutRest(world);
        string log = Path.GetFileName(world) + "-wal";
        if (loss.Bytes == 0) output.WriteLine($"All {loss.Kept} saves in {log} could be read again. Nothing is lost.");
        else
        {
            output.WriteLine($"{log} holds what was saved last. {(loss.Kept == 0 ? "None of it" : $"The first {loss.Kept} saves of it")} can be used; the rest, {Report.Readable(loss.Bytes)}, is left out.");
            output.WriteLine($"The world is then as it was at some time before {File.GetLastWriteTime(SafeFiles.Real(world) + "-wal"):yyyy-MM-dd HH:mm}. If you have a newer backup, that is the better choice.");
        }
    });

    public int ToNormal(string world) => Change(world, "small", () =>
    {
        int records = Ways.ToNormal(world);
        output.WriteLine($"This makes {Path.GetFileName(world)} a normal world again, which opens without MikeFix. All {records} records have been compared, and all are the same.");
        output.WriteLine($"It becomes {Report.Readable(Report.Size(SafeFiles.Real(world) + Exchange.New))} big.");
    });

    public int Rescue(string world, string backup) => Change(world, "damaged", () =>
    {
        var replaced = Ways.Rescue(world, backup);
        output.WriteLine($"{replaced.Count} damaged {(replaced.Count == 1 ? "record is" : "records are")} in the backup exactly as last saved: {string.Join(", ", replaced.Take(10))}{(replaced.Count > 10 ? " …" : "")}");
        output.WriteLine("With them the world is sound again, and nothing is lost.");
    });

    /// <param name="prepare">Makes the new file and says what it is</param>
    int Change(string world, string oldName, Action prepare)
    {
        world = SafeFiles.Real(world);
        // Until the end: nobody else may put anything there while the player thinks about the question.
        using var alone = Exchange.Alone(world);
        if (Exchange.Continue(world, alone: true) != Exchange.Outcome.Nothing) return Say("Something from last time was cut off, and is finished now. Look at the world with check, and start again if you still want this", CouldNot);
        var made = Exchange.StateOf(world);
        output.WriteLine("This can take a while. The world itself isn't touched yet.");
        try
        {
            prepare();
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
            if (!File.Exists(world + Exchange.Note)) Exchange.RemovePrepared(world);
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
