using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace PlayLog;

/// <summary>
/// Writes down how the game runs while people play, to compare PCs. Every 10 seconds a line in a table, and a second file with single long frames, warnings and errors.
/// Only looks: no patches, nothing sent, no names, places or chat. In singleplayer, client and server each write their own files.
/// </summary>
public sealed class PlayLogSystem : ModSystem, IRenderer
{
    const int EveryMs = 10_000, LongFrame = 100, LongTick = 150, MostProblems = 300;

    ICoreAPI api = null!;
    ICoreClientAPI? capi;
    ICoreServerAPI? sapi;
    Output? table, events;
    readonly Times times = new();
    readonly HashSet<string> problems = [];
    long lastTime, nextLine;
    double pauseBefore, pauseAtLine;
    TimeSpan cpuAtLine;
    long allocatedAtLine, lineAt;
    int gen0, gen1, gen2;
    double x, z, moved;
    bool described, failed;

    /// <summary>First, to see what the other mods write while they start.</summary>
    public override double ExecuteOrder() => -1000;

    public override void StartPre(ICoreAPI api)
    {
        this.api = api;
        (capi, sapi) = (api as ICoreClientAPI, api as ICoreServerAPI);
        try
        {
            string folder = Path.Combine(GamePaths.DataPath, "PlayLog");
            Directory.CreateDirectory(folder);
            string name = Path.Combine(folder, $"{DateTime.UtcNow:yyyy-MM-dd_HHmmss}_{RuntimeEnv.OS}_{api.Side}".ToLowerInvariant());
            table = new(name + ".csv");
            events = new(name + "_events.txt");
        }
        catch (Exception e)
        {
            Mod.Logger.Warning("Can't write in the PlayLog folder, so nothing is written down: {0}", e.Message);
            return;
        }
        table.Write(capi != null ? "utc,fps,low_1_percent,worst_ms,over_50_ms,over_100_ms,paused,view_distance,entities,players,moved_blocks,windows," + Process
            : "utc,ticks_per_second,low_1_percent,worst_ms,over_50_ms,over_100_ms,entities,players,worst_ping_ms," + Process);
        api.Logger.EntryAdded += OnLog;
        StartLine();
    }

    const string Process = "process_mb,heap_mb,garbage_mb_per_s,gc_0,gc_1,gc_2,gc_pause_ms,cpu_cores";

    public override void StartClientSide(ICoreClientAPI api) => api.Event.RegisterRenderer(this, EnumRenderStage.Before, "playlog");

    public override void StartServerSide(ICoreServerAPI api) => api.Event.RegisterGameTickListener(_ => Measure(LongTick), 1);

    // --- Every frame or tick

    public double RenderOrder => 0;
    public int RenderRange => 0;
    public void OnRenderFrame(float dt, EnumRenderStage stage) => Measure(LongFrame);

    /// <summary>A mistake in here may end the log, but never the game.</summary>
    void Measure(int tooLong)
    {
        if (table == null || failed) return;
        try { MeasureNow(tooLong); }
        catch (Exception e)
        {
            failed = true;
            Event("PLAYLOG FAILED, nothing more is measured: " + e);
        }
    }

    void MeasureNow(int tooLong)
    {
        long now = Stopwatch.GetTimestamp();
        double pause = GC.GetTotalPauseDuration().TotalMilliseconds;
        if (lastTime != 0)
        {
            double ms = Stopwatch.GetElapsedTime(lastTime, now).TotalMilliseconds;
            times.Add(ms);
            if (ms >= tooLong) Event($"LONG {(capi != null ? "FRAME" : "TICK")} {ms:0} ms, of that {pause - pauseBefore:0} ms cleaning up memory{Windows(", open: ")}");
        }
        (lastTime, pauseBefore) = (now, pause);
        if (Environment.TickCount64 < nextLine) return;
        WriteLine();
        StartLine();
    }

    void StartLine()
    {
        nextLine = Environment.TickCount64 + EveryMs;
        lineAt = Stopwatch.GetTimestamp();
        (gen0, gen1, gen2) = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        pauseAtLine = GC.GetTotalPauseDuration().TotalMilliseconds;
        cpuAtLine = Environment.CpuUsage.TotalTime;
        allocatedAtLine = GC.GetTotalAllocatedBytes();
        moved = 0;
    }

    void WriteLine()
    {
        if (!described) { described = true; Describe(); }
        var (perSecond, low, worst, over50, over100) = times.Take();
        double seconds = Stopwatch.GetElapsedTime(lineAt).TotalSeconds;
        object[] process = [Environment.WorkingSet >> 20, GC.GetTotalMemory(false) >> 20, (GC.GetTotalAllocatedBytes() - allocatedAtLine) / 1048576.0 / seconds, GC.CollectionCount(0) - gen0, GC.CollectionCount(1) - gen1,
            GC.CollectionCount(2) - gen2, GC.GetTotalPauseDuration().TotalMilliseconds - pauseAtLine, (Environment.CpuUsage.TotalTime - cpuAtLine).TotalSeconds / seconds];
        string utc = DateTime.UtcNow.ToString("HH:mm:ss");
        if (capi != null)
        {
            if (capi.World.Player?.Entity?.Pos is { } pos)
            {
                if (x != 0 || z != 0) moved = Math.Sqrt((pos.X - x) * (pos.X - x) + (pos.Z - z) * (pos.Z - z));
                (x, z) = (pos.X, pos.Z);
            }
            table!.Write(Text.Line([utc, perSecond, low, worst, over50, over100, capi.IsGamePaused ? 1 : 0, capi.Settings.Int.Get("viewDistance", 0), capi.World.LoadedEntities.Count, capi.World.AllOnlinePlayers.Length, moved, Windows(""), .. process]));
        }
        else
        {
            var players = sapi!.World.AllOnlinePlayers.OfType<IServerPlayer>().ToArray();
            double ping = players.Select(p => float.IsFinite(p.Ping) ? p.Ping * 1000.0 : 0).DefaultIfEmpty(0).Max();
            table!.Write(Text.Line([utc, perSecond, low, worst, over50, over100, sapi.World.LoadedEntities.Count, players.Length, ping, .. process]));
        }
    }

    /// <summary>The windows that are open, without those that always are.</summary>
    string Windows(string before)
    {
        if (capi == null) return "";
        var open = capi.Gui.OpenedGuis.Where(g => g.DialogType == EnumDialogType.Dialog).Select(g => g.GetType().Name).Distinct().ToArray();
        return open.Length == 0 ? "" : before + string.Join(" ", open);
    }

    // --- Once, and what other code writes in the log

    void Describe()
    {
        Event($"SYSTEM {RuntimeInformation.OSDescription}, {Processor()}, {Environment.ProcessorCount} threads, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes >> 20} MB memory");
        var mikefix = api.ModLoader.GetMod("mikefix");
        var build = mikefix?.Systems.FirstOrDefault()?.GetType().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Event($"GAME {GameVersion.LongGameVersion}, {api.ModLoader.Mods.Count()} mods, MikeFix {(mikefix == null ? "not installed" : build?.Split('+') is [_, { Length: >= 7 } stamp] ? "build " + stamp[..7] : "of an unknown build")}");
        if (capi == null)
        {
            Event(sapi!.Server.IsDedicated ? "SERVER dedicated" : "SERVER of a singleplayer or LAN world");
            return;
        }
        Event(capi.IsSinglePlayer ? "WORLD singleplayer" : "WORLD multiplayer");
        try { Event("GRAPHICS " + Graphics()); } catch (Exception e) { Event("GRAPHICS unknown: " + e.Message); }
        Event("SETTINGS " + string.Join(", ", new[] { "optimizeRamMode", "viewDistance", "maxFps", "vsyncMode", "gameWindowMode", "shadowMapQuality" }.Where(capi.Settings.Int.Exists).Select(s => s + " " + capi.Settings.Int.Get(s, 0))));
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // a dedicated server has no OpenTK
    static string Graphics() => OpenTK.Graphics.OpenGL.GL.GetString(OpenTK.Graphics.OpenGL.StringName.Renderer) + ", driver " + OpenTK.Graphics.OpenGL.GL.GetString(OpenTK.Graphics.OpenGL.StringName.Version);

    static string Processor()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown processor";
            return File.ReadLines("/proc/cpuinfo").First(l => l.StartsWith("model name")).Split(':', 2)[1].Trim();
        }
        catch (Exception) { return "unknown processor"; }
    }

    static readonly string[] ofMikeFix = ["steps aside", "by the game alone", "Could not patch", "feature is off", "Left ", "can't be built", "Repaired ", "Left out "];

    /// <summary>Each warning and error once, on whatever thread it comes. Never chat.</summary>
    void OnLog(EnumLogType type, string message, params object[] args)
    {
        bool problem = type is EnumLogType.Warning or EnumLogType.Error or EnumLogType.Fatal;
        if (!problem && !(type == EnumLogType.Notification && message.Contains("[mikefix]", StringComparison.OrdinalIgnoreCase))) return;
        string text;
        try { text = args is { Length: > 0 } ? string.Format(message, args) : message; }
        catch (Exception) { text = message; }
        if (!problem && !ofMikeFix.Any(text.Contains)) return;
        text = text.Split('\n')[0].Trim();
        if (text.Length > 400) text = text[..400] + "...";
        lock (problems)
        {
            if (problems.Count >= MostProblems || !problems.Add(text)) return;
        }
        Event($"{type.ToString().ToUpperInvariant()} {text}");
    }

    void Event(string text) => events?.Write($"{DateTime.UtcNow:HH:mm:ss} {Text.WithoutHome(text, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))}");

    public override void Dispose()
    {
        if (table == null) return;
        api.Logger.EntryAdded -= OnLog; // the logger outlives the world
        Event("END");
        table.Dispose();
        events!.Dispose();
        (table, events) = (null, null);
    }
}

/// <summary>A file that is written on a thread of its own, so that a slow disk doesn't cause the long frames it reports.</summary>
sealed class Output : IDisposable
{
    readonly BlockingCollection<string> lines = [];
    readonly Thread thread;

    public Output(string path)
    {
        var file = new StreamWriter(path) { AutoFlush = true };
        thread = new(() =>
        {
            using (file)
            {
                try { foreach (var line in lines.GetConsumingEnumerable()) file.WriteLine(line); }
                catch (IOException) { } // a full disk ends the log, not the game
            }
        }) { IsBackground = true, Name = "playlog" };
        thread.Start();
    }

    public void Write(string line)
    {
        try { lines.Add(line); }
        catch (InvalidOperationException) { } // closed
    }

    public void Dispose()
    {
        lines.CompleteAdding();
        thread.Join(2000);
    }
}
