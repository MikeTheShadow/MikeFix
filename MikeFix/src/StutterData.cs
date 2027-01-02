using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// What the file has below the report, for whoever helps the player: the computer, the settings, and what was measured. No names of players, worlds or servers and no places, unless a mod writes them into a warning.
/// </summary>
internal static class StutterData
{
    /// <summary>The window shows only what is above it.</summary>
    internal const string Mark = "========== Run data ==========";

    /// <summary>The report alone.</summary>
    public static string WithoutData(string file) => file.IndexOf(Mark, StringComparison.Ordinal) is >= 0 and var at ? file[..at].TrimEnd() : file;

    static string N(double number, string format = "0.0") => number.ToString(format, CultureInfo.InvariantCulture);

    /// <param name="about">Lines about the computer and the settings.</param>
    public static string Text(StutterNumbers now, IEnumerable<string> about)
    {
        var text = new StringBuilder().AppendLine(Mark).AppendLine().AppendLine(Guide.Replace("\r", "")).AppendLine();
        foreach (string line in about) text.AppendLine(line);

        text.AppendLine().AppendLine("Run:");
        text.AppendLine($"{N(now.Seconds)} s counted, {N(now.AverageFps)} fps on average, usual frame {N(now.UsualFrame)} ms");
        text.AppendLine($"{now.LongFrames} long frames, {N(now.Lost)} ms lost to them, {N(now.LostPerMinute)} ms per minute, longest {N(now.WorstFrame)} ms");
        text.AppendLine($"Moved {N(now.BlocksMoved, "0")} blocks");
        text.AppendLine(now.Singleplayer ? $"Singleplayer, server stood still {now.ServerStops}x, longest {N(now.WorstServerStop, "0")} ms"
            : $"Multiplayer, server silent {now.Silences}x, longest {N(now.WorstSilence, "0")} ms, slow for {N(now.SlowMs, "0")} ms");

        text.AppendLine().AppendLine("Causes:");
        Table(text, ["cause", "window", "frames", "lost ms", "worst ms", "worst cleanup ms", "memory nearly full", "chunks waiting"],
            now.Causes.Select(c => (string[])[c.Cause.ToString(), c.Window ?? "-", $"{c.Frames}", N(c.Lost), N(c.WorstFrame), N(c.WorstPause), $"{c.WithMemoryNearlyFull}", N(c.ChunksWaiting, "0")]));

        text.AppendLine().AppendLine($"Over time, every {StutterSamples.EverySeconds} s:");
        Table(text, StutterSamples.Columns, now.Samples);

        var parts = Enum.GetValues<FramePart>();
        text.AppendLine().AppendLine("Long frames, in ms (the first line is the average of all frames, usual is the usual frame at that time):");
        Table(text, ["clock", "at", "usual", "total", "cleanup", .. parts.Select(p => p.ToString().ToLowerInvariant()), "chunks waiting", "cause", "window"],
            now.Frames.Select(f => (string[])[f.Around.When.ToString("HH:mm:ss", CultureInfo.InvariantCulture), StutterSamples.At(f.At), N(f.Usual), N(f.Total), N(f.Pause), .. f.Parts.Select(p => N(p)), $"{f.Around.ChunksWaiting}", f.Cause.ToString(), f.Around.Window ?? "-"])
                .Prepend(["average", "-", N(now.UsualFrame), N(now.AverageFps <= 0 ? 0 : 1000 / now.AverageFps), "-", .. parts.Select((_, i) => i < now.AverageParts.Length ? N(now.AverageParts[i]) : "-"), "-", "-", "-"]));
        if (now.LongFrames > now.Frames.Count) text.AppendLine($"{now.LongFrames - now.Frames.Count} more are left out.");
        text.AppendLine().AppendLine("Warnings and errors in the log meanwhile, each once:");
        foreach (string line in now.Problems.DefaultIfEmpty("none")) text.AppendLine(line);
        return text.ToString();
    }

    /// <summary>So that the file explains itself to someone who knows nothing about it.</summary>
    const string Guide = """
        Written by .mikefix benchmark. MikeFix is a performance mod for the game Vintage Story. It timed every frame while the player played, to find out what makes the game stutter or run slowly.

        How to read it:
        - Only play counts. Pauses, the menu, time in other programs, the first minute after joining and the first seconds of a run are left out.
        - A long frame takes at least twice the usual time and 25 ms more. "Lost" is the time above a usual frame. The usual frame is the median of the last 240.
        - Everything but the server runs one after the other on the main thread, so the parts of a frame add up to all of it:
          limiter: sleeping to keep to the max fps. High means there is time to spare.
          screen: handing over the picture, waiting for the graphics card or vsync. High means the graphics card is the bottleneck, unless vsync is on and the fps are at the refresh rate of the monitor.
          input: keys and clicks.
          regular: what the game and mods do in every tick.
          chunks: handing finished land to the graphics card.
          tasks: work that other threads left for the main thread, such as land that arrived.
          flat: windows, hotbar, map and displays of mods.
          drawing: drawing the world, mostly the processor's side of it, also by mods.
          rest: everything else.
        - cleanup: .NET stopped the whole game to clean up memory (garbage collection). It is contained in the parts, not added to them. gc0, gc1 and gc2 count them by kind, gc2 being the big one. garbage MB/s is how fast new garbage is made.
        - Causes: Memory = cleanup, Screen, NewLand = new land handed to the graphics card, LandArriving, LandChanges = building, light or water, Window = the window named there, Input, Overlays = hotbar, map and displays of mods, Drawing, Regular, Tasks, Unknown.
        - Over time: a line covers 10 s, or less where a pause or the end of the run cut it short. counted s is how much of it was play. limiter to rest are the average ms per frame. cpu cores is how many processor cores the whole game used. chunks to build and to hand over are waiting lines. moved is in blocks.
        - server/s: in singleplayer the ticks of the game's own server per second, in multiplayer the packets that came from the server. Next to it the longest time without one.
        - Clock times are the computer's own, as in the game's logs.
        """;

    static void Table(StringBuilder text, string[] head, IEnumerable<string[]> rows)
    {
        string[][] all = [head, .. rows];
        int[] widths = [.. head.Select((_, i) => all.Max(r => r[i].Length))];
        foreach (var row in all) text.AppendLine(string.Join("  ", row.Select((cell, i) => cell.PadRight(widths[i]))).TrimEnd());
    }

    /// <summary>Asked for on another thread when a run starts: Windows takes a moment to answer.</summary>
    static Task<string>? processor;

    public static void AskForProcessor() => processor ??= Task.Run(() => ScreenManager.Platform.XPlatInterface.GetCpuInfo());

    internal static readonly string[] ToRefreshRate = ["window", "CurrentMonitor", "CurrentVideoMode", "RefreshRate"];

    internal static MemberInfo? Member(Type type, string name) => (MemberInfo?)type.GetProperty(name) ?? type.GetField(name);

    /// <summary>Of the monitor the window is on. By name, as the game's window comes from a library that MikeFix doesn't use otherwise.</summary>
    static string RefreshRate()
    {
        object? at = ScreenManager.Platform;
        foreach (string next in ToRefreshRate) at = at == null ? null : Member(at.GetType(), next) switch
        {
            PropertyInfo property => property.GetValue(at),
            FieldInfo field => field.GetValue(at),
            _ => null,
        };
        return at?.ToString() ?? "unknown";
    }

    /// <summary>On the main thread. What can't be found out is left out.</summary>
    public static List<string> About(ICoreClientAPI capi, StutterSetup setup)
    {
        var lines = new List<string>();
        void Add(Func<string> line)
        {
            try { lines.Add(line()); }
            catch (Exception e) { lines.Add($"({e.GetType().Name})"); }
        }
        Add(() => $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}, MikeFix {capi.ModLoader.GetMod("mikefix")?.Info.Version} ({BrokenPagePatch.Build}), game {GameVersion.LongGameVersion}");
        Add(() => $"System: {RuntimeInformation.OSDescription}, .NET {Environment.Version}");
        Add(() => $"Processor: {(processor is { IsCompletedSuccessfully: true } known ? known.Result.Trim() : "unknown")}, {Environment.ProcessorCount} threads");
        Add(() => $"Graphics card: {ScreenManager.Platform.GetGraphicCardInfos().Replace("\r", "").Trim().Replace("\n", ", ")}");
        Add(() =>
        {
            var info = GC.GetGCMemoryInfo();
            return $"Memory: {info.TotalAvailableMemoryBytes >> 20} MB, {info.MemoryLoadBytes >> 20} MB in use, the game {Environment.WorkingSet >> 20} MB, its heap {info.HeapSizeBytes >> 20} MB";
        });
        Add(() => $"Cleaning up memory: server GC {(setup.ServerGc ? "on" : "off")}, heaps {setup.GcHeaps}, {GCSettings.LatencyMode}, since the start of the game {GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)} of each kind, {N(GC.GetTotalPauseDuration().TotalSeconds)} s in all");
        Add(() => $"Settings of .NET's cleanup: {string.Join(", ", GC.GetConfigurationVariables().Select(v => $"{v.Key} {v.Value}"))}");
        Add(() => $"The game has been running for {N((DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMinutes, "0")} minutes");
        Add(() => $"Game settings: view distance {setup.ViewDistance}, Optimize RAM {setup.OptimizeRam}, shadows {setup.Shadows}, SSAO {setup.Ssao}, chunk upload limiter {setup.ChunkLimiter}, max fps {ClientSettings.MaxFPS}, vsync {ClientSettings.VsyncMode}, SSAA {N(ClientSettings.SSAA, "0.##")}, window {ScreenManager.Platform.WindowSize.Width}x{ScreenManager.Platform.WindowSize.Height}, mode {ClientSettings.GameWindowMode}, monitor {RefreshRate()} Hz");
        Add(() => $"More game settings: graphics preset {ClientSettings.GraphicsPresetId}, FXAA {ClientSettings.FXAA}, bloom {ClientSettings.Bloom}, god rays {ClientSettings.GodRayQuality}, dynamic lights {ClientSettings.MaxDynamicLights}, particles {ClientSettings.ParticleLevel}, waving foliage {ClientSettings.WavingFoliage}, occlusion culling {ClientSettings.Occlusionculling}, smooth shadows {ClientSettings.SmoothShadows}, clouds {ClientSettings.CloudRenderMode}, GUI scale {N(ClientSettings.GUIScale, "0.##")}");
        Add(() => $"MikeFix settings changed: {ConfigTalk.Changed(setup.Config)}");
        Add(() => $"MikeFix features that other mods change too: {(OtherMods.Findings.Select(f => $"{f.Feature} by {f.Owner} ({f.Answer})").Distinct().ToList() is { Count: > 0 } found ? string.Join(", ", found) : "none")}");
        Add(() =>
        {
            var mods = capi.ModLoader.Mods.Select(m => $"{m.Info.ModID} {m.Info.Version}").Order(StringComparer.OrdinalIgnoreCase).ToList();
            return $"Mods ({mods.Count}): {string.Join(", ", mods)}";
        });
        return lines;
    }
}
