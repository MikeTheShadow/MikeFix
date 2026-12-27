using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace MikeFix.SmallWorlds.Outside;

/// <summary>What is known about a world without changing anything.</summary>
/// <param name="World">The file itself, also if a link was given</param>
/// <param name="Whole">With the log beside it, as the game would read it</param>
/// <param name="Alone">Without that log. Null if there is none, or if both together are sound</param>
internal sealed record Report(string World, Result Whole, Result? Alone)
{
    const int MostShown = 20;

    public static Report Of(string world)
    {
        world = SafeFiles.Real(world);
        string name = Path.GetFileName(world);
        if (!File.Exists(world)) return new(world, new(Verdict.Unavailable, [$"There is no file {world}"]), null);
        // SQLite would undo that step as soon as it reads the world.
        if (Size(world + "-journal") > 0) return new(world, new(Verdict.Unavailable, [$"{name}-journal is beside it, so a step was cut off while the world itself was being changed. The game undoes that step when it opens the world"]), null);
        var whole = WorldCheck.Check(world);
        bool more = Size(world + "-wal") > 0 && whole.Verdict is Verdict.Damaged or Verdict.BadLog or Verdict.DamagedLog;
        return new(world, whole, more ? WorldCheck.CheckWithoutLog(world) : null);
    }

    public IEnumerable<string> Lines()
    {
        string name = Path.GetFileName(World), log = name + "-wal";
        yield return $"{name}: {Word(Whole)}";
        foreach (var line in Problems(Whole)) yield return line;
        foreach (var file in new[] { World, World + "-wal" })
        {
            if (Size(file) > 0) yield return $"  {Path.GetFileName(file)}  {Readable(Size(file))}{(file == World ? "" : ", the newest saves")}";
        }
        if (Alone == null) yield break;
        yield return $"{name} without {log}: {Word(Alone)}";
        foreach (var line in Problems(Alone)) yield return line;
    }

    static string Word(Result result) => result.Verdict switch
    {
        Verdict.Sound => "sound. Everything in it is there and can be read",
        Verdict.BadLog => "damaged together with the log beside it. That log belongs to another copy, or is damaged",
        Verdict.DamagedLog => "the log beside it is damaged in the middle",
        Verdict.UnknownFormat or Verdict.Unavailable => "can't be checked",
        _ => $"DAMAGED, {result.Problems.Count} {(result.Problems.Count == 1 ? "problem" : "problems")}"
    };

    static IEnumerable<string> Problems(Result result)
    {
        foreach (var problem in result.Problems.Take(MostShown)) yield return "  - " + problem;
        if (result.Problems.Count > MostShown) yield return $"  ... and {result.Problems.Count - MostShown} more";
    }

    public static long Size(string file) => new FileInfo(file) is { Exists: true } info ? info.Length : 0;

    public static string Readable(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1024d).ToString("0.0", CultureInfo.InvariantCulture) + " KB"
    };
}
