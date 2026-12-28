using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MikeFix.SmallWorlds.Outside;

namespace MikeFix.SmallWorlds;

/// <summary>What /smallworld answers. Nothing happens to the world itself in here: only a wish for the next start is left beside it.</summary>
/// <param name="id">Of the savegame</param>
/// <param name="isSmall">If the world that is open is a small one</param>
/// <param name="readsPastUs">See <see cref="SmallWorldStart.ReadsPastUs"/></param>
internal sealed partial class SmallWorldTalk(string world, string id, bool isSmall, string gameVersion, bool readsPastUs, MikeFixConfig config, Func<string, long?>? free = null)
{
    const string Next = "at the next start of the world";

    string Name => Path.GetFileName(world);

    /// <summary>Why a small world couldn't be opened here, or null.</summary>
    public static string? WhyNotHere(string gameVersion, bool readsPastUs) =>
        !SmallWorldStart.TestedVersions.Contains(gameVersion) ? $"this version of MikeFix has only been tested with Vintage Story {string.Join(", ", SmallWorldStart.TestedVersions)}, not with {gameVersion}"
        : readsPastUs ? "this server reads chunks past MikeFix. Set \"Enabled\" to false below \"ChunkIo\" in stratum-performance.json first" : null;

    public string State()
    {
        string now = (isSmall ? $"{Name} is a small world: {Size()}." : $"{Name} is a normal world: {Size()}.") + Kept();
        return Wish.Read(world) is { } wish && wish.id == id && wish.aim == Aim.Small != isSmall
            ? $"{now} It is made {(wish.aim == Aim.Small ? "smaller" : "a normal one again")} {Next}. /smallworld cancel takes that back."
            : $"{now} {(isSmall ? "/smallworld disable tells how to make it a normal one again." : "/smallworld enable tells how to make it smaller.")}";
    }

    /// <summary>Old worlds of earlier conversions. They are the largest files there are, and easily forgotten.</summary>
    string Kept()
    {
        try
        {
            string real = SafeFiles.Real(world), its = Path.GetFileName(real);
            var old = Directory.GetFiles(Path.GetDirectoryName(real)!, its + ".*").Where(file => Old().IsMatch(Path.GetFileName(file)[its.Length..])).Order(StringComparer.Ordinal).ToList();
            if (old.Count == 0) return "";
            string size = Report.Readable(old.Sum(file => Report.Size(file) + Report.Size(file + "-wal")));
            return $" Of earlier times, {string.Join(" and ", old.Select(Path.GetFileName))} {(old.Count == 1 ? "is" : "are")} kept beside it ({size}). Delete {(old.Count == 1 ? "it" : "them")} when you are sure that all is well.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    [GeneratedRegex(@"^\.(before-mikefix|small)-\d+$")]
    private static partial Regex Old();

    string Size() => Report.Readable(Report.Size(world) + Report.Size(world + "-wal"));

    public string Enable(string? word)
    {
        if (isSmall) return "This world is small already.";
        if (!config.SmallWorlds) return "Small worlds are switched off. Set \"SmallWorlds\" to true in mikefix.json first, and start the world again.";
        if ((WhyNotHere(gameVersion, readsPastUs) ?? SafeFiles.WhyNotThisLink(world)) is { } not) return $"That doesn't work here: {not}.";
        if (Ways.WhyNotSmall(world, quick: true) is { } why) return $"This world can't be made smaller: {why}.";
        if (Ways.NoRoomToChange(world, free) is { } room) return $"{room}.";
        if (!IsConfirmed(word)) return $"""
            {Name} takes {Size()}, and would take about a fifth of that.
            - It can then only be opened with MikeFix. /smallworld disable makes it a normal world again.
            - It happens {Next}, which takes some minutes once. Everything is compared before the new file counts.
            - The old world is kept beside it. Delete it when you are sure that all is well.
            - Programs that read worlds, and other mods that open the file themselves, can't read it any more.
            - Make backups. MikeFix can make them while you play: "SmallWorldBackups" in mikefix.json, off by default.
            If you want this: /smallworld enable confirm
            """;
        return Leave(Aim.Small, $"{Name} is made smaller {Next}, which then takes some minutes. /smallworld cancel takes it back.");
    }

    public string Disable(string? word)
    {
        if (!isSmall) return "This is a normal world already." + (Wish.Read(world) is { aim: Aim.Small } ? " /smallworld cancel keeps it like that." : "");
        if (!IsConfirmed(word)) return $"""
            {Name} becomes a normal world again {Next}, which opens without MikeFix and takes about five times as much room.
            The small one is kept beside it. Nothing that was built since is lost.
            If you want this: /smallworld disable confirm
            """;
        return Leave(Aim.Normal, $"{Name} is made a normal world again {Next}. /smallworld cancel takes it back.");
    }

    public string Cancel()
    {
        try
        {
            Wish.Remove(world);
            return $"{Name} stays as it is.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"{Name}{Wish.Name} beside the world can't be deleted: {e.Message}. Delete it yourself, and the world stays as it is.";
        }
    }

    static bool IsConfirmed(string? word) => "confirm".Equals(word?.Trim(), StringComparison.OrdinalIgnoreCase);

    string Leave(Aim aim, string text)
    {
        try
        {
            Wish.Write(world, aim, id);
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Nothing can be written beside the world: {e.Message}.";
        }
    }
}
