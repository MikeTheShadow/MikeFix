using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// How the game ran over time: a line for every ten seconds of a run, with the frames, what they were made of, and what the game and the computer were doing.
/// Kept in memory until the run is over, so that no disk can cause the long frames it reports.
/// </summary>
internal sealed class StutterSamples
{
    public const int EverySeconds = 10;

    static readonly string[] ofFrames = ["clock", "at", "counted s", "fps", "fps low 1%", "worst ms", "long", "lost ms", .. Enum.GetNames<FramePart>().Select(p => p.ToLowerInvariant())];
    static readonly string[] ofGame = ["cleanup ms", "gc0", "gc1", "gc2", "garbage MB/s", "heap MB", "game MB", "PC MB used", "cpu cores", "entities", "players", "moved", "chunks to build", "chunks to hand over", "server/s", "server longest ms", "view", "windows"];
    public static readonly string[] Columns = [.. ofFrames, .. ofGame];

    readonly List<double> times = new(8192);
    readonly double[] parts = new double[Frame.PartCount];
    double lost;
    int longFrames;
    public readonly List<string[]> Rows = [];

    public bool Any => times.Count > 0;
    double Counted => times.Sum() / 1000;

    public void Add(Frame frame)
    {
        times.Add(frame.Total);
        for (int i = 0; i < parts.Length; i++) parts[i] += frame.Parts[i];
    }

    public void AddLong(double more)
    {
        longFrames++;
        lost += more;
    }

    static string N(double number, string format = "0.0") => number.ToString(format, CultureInfo.InvariantCulture);

    /// <param name="at">Seconds into the run that count.</param>
    /// <param name="game">What belongs to the columns about the game.</param>
    public void Write(DateTime when, double at, string[] game)
    {
        if (!Any) return;
        times.Sort();
        int slowest = Math.Max(1, times.Count / 100);
        double all = times.Sum(), slow = 0;
        for (int i = times.Count - slowest; i < times.Count; i++) slow += times[i];
        Rows.Add([when.ToString("HH:mm:ss", CultureInfo.InvariantCulture), At(at), N(all / 1000), N(times.Count * 1000 / all), N(slowest * 1000 / slow), N(times[^1]), $"{longFrames}", N(lost, "0"), .. parts.Select(p => N(p / times.Count, "0.00")), .. game]);
        Clear();
    }

    public void Clear()
    {
        times.Clear();
        Array.Clear(parts);
        (lost, longFrames) = (0, 0);
    }

    internal static string At(double seconds) => $"{(int)seconds / 60}:{(int)seconds % 60:00}";

    // --- What the game and the computer were doing since the last line

    long since = Stopwatch.GetTimestamp(), allocated = GC.GetTotalAllocatedBytes();
    int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
    double pause = GC.GetTotalPauseDuration().TotalMilliseconds;
    TimeSpan cpu = Environment.CpuUsage.TotalTime;

    public bool IsTime => Any && Stopwatch.GetElapsedTime(since).TotalSeconds >= EverySeconds;

    /// <param name="server">Ticks of the own server or packets of another, and the longest time without one.</param>
    public void Write(ICoreClientAPI capi, double at, double moved, (int Count, double Longest) server)
    {
        double seconds = Math.Max(0.001, Stopwatch.GetElapsedTime(since).TotalSeconds);
        if (Any)
        {
            var windows = capi.Gui.OpenedGuis.Where(g => g.DialogType == EnumDialogType.Dialog).Select(g => g.GetType().Name).Distinct();
            Write(DateTime.Now, at, [N(GC.GetTotalPauseDuration().TotalMilliseconds - pause, "0"), $"{GC.CollectionCount(0) - gen0}", $"{GC.CollectionCount(1) - gen1}", $"{GC.CollectionCount(2) - gen2}",
                N((GC.GetTotalAllocatedBytes() - allocated) / 1048576.0 / seconds), $"{GC.GetTotalMemory(false) >> 20}", $"{Environment.WorkingSet >> 20}", $"{GC.GetGCMemoryInfo().MemoryLoadBytes >> 20}", N((Environment.CpuUsage.TotalTime - cpu).TotalSeconds / seconds),
                $"{capi.World.LoadedEntities.Count}", $"{capi.World.AllOnlinePlayers.Length}", N(moved, "0"), $"{RuntimeStats.chunksAwaitingTesselation}", $"{RuntimeStats.chunksAwaitingPooling}",
                N(server.Count / Math.Max(0.001, Counted)), N(server.Longest, "0"), $"{ClientSettings.ViewDistance}", string.Join(" ", windows) is { Length: > 0 } open ? open : "-"]);
        }
        Begin();
    }

    /// <summary>From here on, for the next line. Called when the first frame that counts is over, so that no pause is in it.</summary>
    public void Begin()
    {
        (since, allocated, pause, cpu) = (Stopwatch.GetTimestamp(), GC.GetTotalAllocatedBytes(), GC.GetTotalPauseDuration().TotalMilliseconds, Environment.CpuUsage.TotalTime);
        (gen0, gen1, gen2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    }
}

/// <summary>Each warning and error that comes into the log during a run, once. They come on any thread.</summary>
internal sealed class StutterProblems
{
    const int Most = 200, Longest = 300;
    readonly HashSet<string> known = [];
    readonly List<(DateTime When, EnumLogType Type, string Text)> lines = [];
    volatile bool full;

    public void OnLog(EnumLogType type, string message, params object[] args)
    {
        if (full || type is not (EnumLogType.Warning or EnumLogType.Error or EnumLogType.Fatal)) return;
        string text = message ?? "";
        try { if (args is { Length: > 0 }) text = string.Format(text, args); }
        catch (Exception) { } // as it is, then
        int end = text.IndexOf('\n');
        if (end >= 0) text = text[..end];
        if (text.Length > 1000) text = text[..1000];
        lock (known)
        {
            if (known.Count < Most && known.Add(text)) lines.Add((DateTime.Now, type, text.Trim()));
            full = known.Count >= Most;
        }
    }

    /// <param name="hidden">What must not be in the file, and what stands there instead.</param>
    public List<string> Lines(IReadOnlyList<(string What, string Instead)> hidden)
    {
        lock (known)
        {
            return [.. lines.Select(l =>
            {
                string text = Without(l.Text, hidden);
                return $"{l.When.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {l.Type}: {(text.Length > Longest ? text[..Longest] + "..." : text)}";
            })];
        }
    }

    internal static string Without(string text, IEnumerable<(string What, string Instead)> hidden)
    {
        foreach (var (what, instead) in hidden.Where(h => h.What is { Length: > 2 }).OrderByDescending(h => h.What.Length))
            foreach (string form in new[] { what, what.Replace('\\', '/'), what.Replace(" ", "%20") }.Distinct()) text = text.Replace(form, instead, StringComparison.OrdinalIgnoreCase);
        text = Regex.Replace(text, @"[^/\\:*?""<>|]+\.vcdbs", "(world).vcdbs");
        return Regex.Replace(text, @"\b\d{1,3}(\.\d{1,3}){3}(:\d+)?\b", "(address)");
    }

    /// <summary>The player's folder often has a name in it.</summary>
    public static List<(string, string)> Hidden(ClientMain game)
    {
        List<(string, string)> hidden = [(GamePaths.DataPath, "(data)"), (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "~"), (Environment.UserName, "(user)")];
        hidden.AddRange(game.AllOnlinePlayers.Select(p => (p.PlayerName, "(player)")));
        if (game.Connectdata is { } server) hidden.AddRange([(server.HostRaw, "(server)"), (server.Host, "(server)")]);
        return hidden;
    }
}
