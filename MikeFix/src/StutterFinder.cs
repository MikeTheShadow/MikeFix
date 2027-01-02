using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// Looks at the clock before and after the steps the game makes in each frame, for <see cref="StutterRun"/>. Changes nothing, and while nothing is being measured each
/// only compares one field. The game's own profiler doesn't know about cleaning up memory, loses a frame's numbers when the mouse is clicked, and makes garbage itself.
/// </summary>
internal static class StutterPatch
{
    public const string Name = "stutter finder";

    public static void Apply(Harmony harmony)
    {
        // What is called comes before what calls it, or .NET could copy the unpatched code into the caller.
        Time(typeof(EventManager), nameof(EventManager.TriggerGameTick), nameof(BeforeTick), nameof(AfterTick));
        Time(typeof(ChunkTesselatorManager), nameof(ChunkTesselatorManager.OnBeforeFrame), nameof(Before), nameof(AfterChunks));
        Time(typeof(ClientMain), nameof(ClientMain.ExecuteMainThreadTasks), nameof(Before), nameof(AfterTasks));
        Time(typeof(ClientMain), nameof(ClientMain.RenderToDefaultFramebuffer), nameof(Before), nameof(AfterFlat));
        foreach (var name in new[] { nameof(ClientMain.OnKeyDown), nameof(ClientMain.OnKeyPress), nameof(ClientMain.OnMouseDownRaw), nameof(ClientMain.OnMouseUpRaw), nameof(ClientMain.OnMouseWheel) })
            Time(typeof(ClientMain), name, nameof(Before), nameof(AfterInput));
        Time(typeof(ScreenManager), nameof(ScreenManager.OnNewFrame), nameof(BeforeNewFrame), nameof(AfterNewFrame));
        Time(typeof(ClientPlatformWindows), "window_RenderFrame", nameof(BeforeFrame), nameof(AfterFrame));

        void Time(Type type, string method, string before, string after) => harmony.Patch(AccessTools.Method(type, method) ?? throw new MissingMethodException(type.Name, method),
            // Around the patches of other mods, so that their time counts for the step they belong to.
            prefix: new HarmonyMethod(typeof(StutterPatch), before) { priority = Priority.First }, postfix: new HarmonyMethod(typeof(StutterPatch), after) { priority = Priority.Last });
    }

    // The run is read once in each, since it may end on another thread's time. One that starts within a step doesn't see that step: its state is 0.

    static void Before(out long __state) => __state = StutterRun.Current == null ? 0 : Stopwatch.GetTimestamp();
    static void AfterChunks(long __state) => Add(FramePart.Chunks, __state);
    static void AfterTasks(long __state) => Add(FramePart.Tasks, __state);
    static void AfterFlat(long __state) => Add(FramePart.Flat, __state);
    static void AfterInput(long __state) => Add(FramePart.Input, __state);

    /// <summary>The server's ticks go through the same method, on its own thread.</summary>
    static void BeforeTick(EventManager __instance, out long __state) => __state = StutterRun.Current is { } run && ReferenceEquals(run.Events, __instance) ? Stopwatch.GetTimestamp() : 0;
    static void AfterTick(long __state) => Add(FramePart.Regular, __state);

    static void Add(FramePart part, long since)
    {
        if (since != 0) StutterRun.Current?.Add(part, Stopwatch.GetTimestamp() - since);
    }

    static void BeforeFrame() => StutterRun.Current?.FrameStarts();
    static void BeforeNewFrame() => StutterRun.Current?.WorkStarts();
    static void AfterNewFrame() => StutterRun.Current?.WorkEnds();
    static void AfterFrame()
    {
        StutterRun.Current?.FrameEnds();
        if (betweenFrames != null) RunBetweenFrames();
    }

    static Action? betweenFrames;

    /// <summary>
    /// Runs something once the current frame is done. The game decides at the start of a frame what it will draw, so if the shadows or the SSAO are changed within one,
    /// it looks for buffers that are gone, and crashes. A typed command comes between two frames anyway, but one that a mod or macro starts may not.
    /// </summary>
    public static void BetweenFrames(Action what) => betweenFrames += what;

    /// <summary>When the world is left: nothing may run after that.</summary>
    public static void ForgetBetweenFrames() => betweenFrames = null;

    static void RunBetweenFrames()
    {
        var what = betweenFrames;
        betweenFrames = null;
        what?.Invoke();
    }
}

/// <summary>How long the animals and blocks of a singleplayer world stood still. The server's thread writes, the client's reads.</summary>
internal static class ServerStops
{
    const double Long = 500;
    static volatile bool counting;
    static volatile int round;
    static int count;
    static long worst;
    // Only the server's thread.
    static long lastTick;
    static int lastRound;
    static double lastPause;

    /// <summary>With each change, the time until the server's next tick is not counted: a pause is no freeze.</summary>
    public static void Count(bool on)
    {
        if (counting == on) return;
        counting = on;
        Interlocked.Increment(ref round);
    }

    public static void Clear()
    {
        Interlocked.Exchange(ref count, 0);
        Interlocked.Exchange(ref worst, 0);
    }

    public static (int Count, double Worst) Read() => (Volatile.Read(ref count), Interlocked.Read(ref worst) * 1000.0 / Stopwatch.Frequency);

    public static void Tick() => Tick(Stopwatch.GetTimestamp(), GC.GetTotalPauseDuration().TotalMilliseconds);

    /// <param name="pause">All cleanups of memory so far, in milliseconds. They stop everything, so they are long frames as well, and not counted here.</param>
    internal static void Tick(long now, double pause)
    {
        if (!counting) { lastTick = 0; return; }
        int current = round;
        long stood = now - lastTick - (long)((pause - lastPause) * Stopwatch.Frequency / 1000);
        if (lastTick != 0 && lastRound == current && stood * 1000.0 / Stopwatch.Frequency > Long)
        {
            Interlocked.Increment(ref count);
            if (stood > Interlocked.Read(ref worst)) Interlocked.Exchange(ref worst, stood);
        }
        (lastTick, lastRound, lastPause) = (now, current, pause);
    }
}

/// <summary>One run of the command "mikefix stutter start". Everything in here happens on the main thread.</summary>
internal sealed class StutterRun
{
    public const int UsualMinutes = 10, MostMinutes = 120, LeastMinutes = 2;
    /// <summary>After a pause, the menu or a changed setting, the next frames still belong to that.</summary>
    const double SettleMs = 1000;
    const double NewLandMs = 3000, NewLandMostMs = 15_000;

    static StutterRun? current;
    /// <summary>The one that is measuring. The patches reach it only through this, so that no closed world is kept.</summary>
    public static StutterRun? Current => Volatile.Read(ref current);

    public readonly EventManager Events;
    readonly ClientMain game;
    readonly ICoreClientAPI capi;
    readonly Action<StutterNumbers?, StutterRun> done;
    readonly int minutes;
    readonly StutterTally tally = new();
    readonly Frame frame = new();
    readonly long[] parts = new long[Frame.PartCount];

    long frameStarted, workStarted, workEnded, lastEnd, countFrom;
    double lastPause, pauseAtWorkEnd;
    List<GuiDialog> windowsBefore = [], windowsNow = [];
    (int, int, int, int, int, float, int, int) graphics;
    long newLandAt;
    bool newLandNow, chunksWaited;
    double x, z, moved;
    int frames;

    StutterRun(ICoreClientAPI capi, int minutes, double settleMs, Action<StutterNumbers?, StutterRun> done)
    {
        (this.capi, this.minutes, this.done) = (capi, minutes, done);
        game = (ClientMain)capi.World;
        Events = game.eventManager;
        countFrom = In(settleMs);
        graphics = Graphics();
    }

    public double SecondsLeft => Math.Max(0, minutes * 60 - tally.Seconds);
    public double Seconds => tally.Seconds;

    /// <param name="minutes">Of play that counts.</param>
    /// <param name="done">Called once, when it has run for long enough, or with null if it failed. Not from within a frame's drawing.</param>
    public static StutterRun Start(ICoreClientAPI capi, int minutes, double settleMs, Action<StutterNumbers?, StutterRun> done)
    {
        var run = new StutterRun(capi, minutes, settleMs, done);
        Current?.Stop();
        ServerStops.Clear();
        capi.Event.ChunkDirty += run.ChunkDirty;
        Volatile.Write(ref current, run);
        return run;
    }

    /// <summary>Ends the run, if it is still the one that is measuring.</summary>
    public bool Stop()
    {
        if (Interlocked.CompareExchange(ref current, null, this) != this) return false;
        ServerStops.Count(false);
        try { capi.Event.ChunkDirty -= ChunkDirty; }
        catch (Exception) { } // the world is gone, and with it what would call us
        return true;
    }

    static long In(double ms) => Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000);
    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    void ChunkDirty(Vec3i at, IWorldChunk chunk, EnumChunkDirtyReason reason)
    {
        if (reason == EnumChunkDirtyReason.NewlyLoaded) newLandNow = true;
    }

    // --- Each frame

    public void Add(FramePart part, long ticks) => parts[(int)part] += ticks;
    public void FrameStarts() => frameStarted = Stopwatch.GetTimestamp();
    public void WorkStarts() => workStarted = Stopwatch.GetTimestamp();

    public void WorkEnds()
    {
        workEnded = Stopwatch.GetTimestamp();
        pauseAtWorkEnd = GC.GetTotalPauseDuration().TotalMilliseconds;
    }

    /// <summary>A mistake in here may end the run, but never the game.</summary>
    public void FrameEnds()
    {
        try { MeasureFrame(); }
        catch (Exception e)
        {
            Stop(); // first: whatever else fails, this must not go on
            try
            {
                capi.Logger.Warning("[mikefix] Stopped looking for stutter: {0}", e);
                capi.Event.EnqueueMainThreadTask(() => done(null, this), "mikefix-stutter");
            }
            catch (Exception) { } // the world is gone, so nobody waits for an answer
        }
    }

    void MeasureFrame()
    {
        long now = Stopwatch.GetTimestamp();
        double pause = GC.GetTotalPauseDuration().TotalMilliseconds;
        (windowsBefore, windowsNow) = (windowsNow, windowsBefore);
        windowsNow.Clear();
        bool inMenu = false;
        var open = capi.Gui.OpenedGuis;
        for (int i = 0; i < open.Count; i++)
        {
            if (open[i].DialogType != EnumDialogType.Dialog) continue; // the others are always there
            windowsNow.Add(open[i]);
            inMenu |= open[i].GetType().Name == "GuiDialogEscapeMenu"; // the game keeps that class to itself
        }
        if (newLandNow)
        {
            newLandAt = now;
            chunksWaited = true;
        }
        // After a jump, chunks go on being drawn and handed over long after the last one has arrived.
        else if (RuntimeStats.chunksAwaitingTesselation + RuntimeStats.chunksAwaitingPooling == 0) chunksWaited = false;

        // The frame in which the run started is not whole.
        bool whole = lastEnd != 0 && frameStarted > lastEnd && workStarted >= frameStarted && workEnded >= workStarted;
        bool playing = !capi.IsGamePaused && !inMenu && ScreenManager.Platform.IsFocused;
        if (!playing) countFrom = Math.Max(countFrom, In(SettleMs)); // the time after joining isn't cut short by that
        bool counts = whole && playing && now >= countFrom;
        ServerStops.Count(playing && now >= countFrom && capi.IsSinglePlayer);
        if (counts)
        {
            Fill(now, pause);
            bool isLong = tally.IsLong(frame);
            if (isLong && SettingsChanged()) countFrom = Math.Max(countFrom, In(SettleMs)); // that is what took so long
            else
            {
                if (isLong) tally.CountLong(frame, new(Window(), MemoryNearlyFull(), RuntimeStats.chunksAwaitingPooling));
                tally.Count(frame);
            }
        }
        if (++frames % StutterTally.MedianEvery == 0)
        {
            graphics = Graphics();
            Move(counts);
        }
        // Also after frames that don't count, so that the next one starts from here.
        Array.Clear(parts);
        newLandNow = false;
        (lastEnd, lastPause) = (now, pause);
        if (tally.Seconds < minutes * 60) return;
        var numbers = Result();
        if (Stop()) capi.Event.EnqueueMainThreadTask(() => done(numbers, this), "mikefix-stutter");
    }

    void Fill(long now, double pause)
    {
        for (int i = 0; i < parts.Length; i++) frame.Parts[i] = Ms(parts[i]);
        frame.Total = Ms(now - lastEnd);
        frame[FramePart.Limiter] = Ms(workStarted - frameStarted);
        frame[FramePart.Screen] = Ms(now - workEnded);
        double work = Ms(workEnded - workStarted);
        frame[FramePart.Drawing] = Math.Max(0, work - frame[FramePart.Regular] - frame[FramePart.Chunks] - frame[FramePart.Tasks] - frame[FramePart.Flat]);
        frame[FramePart.Rest] = Math.Max(0, Ms(frameStarted - lastEnd) - frame[FramePart.Input]);
        frame.Pause = pause - lastPause;
        frame.PauseInScreen = pause - pauseAtWorkEnd;
        frame.NewLandNow = newLandNow;
        frame.NewLandRecently = newLandAt != 0 && (Ms(now - newLandAt) < NewLandMs || chunksWaited && Ms(now - newLandAt) < NewLandMostMs);
    }

    /// <summary>The window that opened or closed in this frame, else the one in use, else any.</summary>
    string? Window()
    {
        // Two that swap places: what was opened last is what took the time.
        foreach (var window in windowsNow) if (!windowsBefore.Contains(window)) return window.GetType().Name;
        foreach (var window in windowsBefore) if (!windowsNow.Contains(window)) return window.GetType().Name;
        foreach (var window in windowsNow) if (window.Focused) return window.GetType().Name;
        return windowsNow.Count > 0 ? windowsNow[0].GetType().Name : null;
    }

    static bool MemoryNearlyFull()
    {
        var info = GC.GetGCMemoryInfo();
        return info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes;
    }

    /// <summary>What stops the game for a moment when it is changed.</summary>
    static (int, int, int, int, int, float, int, int) Graphics()
    {
        var size = ScreenManager.Platform.WindowSize;
        return (ClientSettings.ViewDistance, ClientSettings.ShadowMapQuality, ClientSettings.SSAOQuality, ClientSettings.MaxFPS, ClientSettings.VsyncMode, ClientSettings.SSAA, size.Width, size.Height);
    }

    bool SettingsChanged()
    {
        var before = graphics;
        graphics = Graphics();
        return graphics != before;
    }

    void Move(bool counts)
    {
        if (capi.World.Player?.Entity?.Pos is not { } pos) return;
        if (counts && (x != 0 || z != 0)) moved += Math.Sqrt((pos.X - x) * (pos.X - x) + (pos.Z - z) * (pos.Z - z));
        (x, z) = (pos.X, pos.Z);
    }

    // --- At the end

    public StutterNumbers Result()
    {
        var numbers = tally.Result();
        (numbers.Singleplayer, numbers.ViewDistance, numbers.BlocksMoved) = (capi.IsSinglePlayer, ClientSettings.ViewDistance, moved);
        if (capi.IsSinglePlayer) (numbers.ServerStops, numbers.WorstServerStop) = ServerStops.Read();
        return numbers;
    }

    public static StutterSetup Setup() => new()
    {
        OptimizeRam = ClientSettings.OptimizeRamMode,
        Shadows = ClientSettings.ShadowMapQuality,
        Ssao = ClientSettings.SSAOQuality,
        ViewDistance = ClientSettings.ViewDistance,
        ChunkLimiter = ClientSettings.ChunkVerticesUploadRateLimiter,
        ServerGc = GCSettings.IsServerGC,
        GcHeaps = GC.GetConfigurationVariables().TryGetValue("HeapCount", out var heaps) && heaps is long count ? count : 0,
        Config = MF.Config,
    };
}

/// <summary>Where the last report is kept, and its numbers for the next one.</summary>
internal sealed class StutterFiles(string folder)
{
    string Report => Path.Combine(folder, "stutter.txt");
    string Numbers => Path.Combine(folder, "stutter.json");

    /// <summary>Null if there is none, or if it can't be read.</summary>
    public StutterNumbers? Before()
    {
        try { return File.Exists(Numbers) ? JsonConvert.DeserializeObject<StutterNumbers>(File.ReadAllText(Numbers)) is { Causes: not null } before && before.Causes.All(c => c != null) && StutterChanges.AreWhole(before.Suggested) ? before : null : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public string? LastReport()
    {
        try { return File.Exists(Report) ? File.ReadAllText(Report) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Null if all went well, else why not.</summary>
    public string? Save(StutterNumbers numbers, string report)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Report, report);
            File.WriteAllText(Numbers, JsonConvert.SerializeObject(numbers, Formatting.Indented));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return e.Message; }
    }
}

internal sealed class StutterCommand(ICoreClientAPI capi)
{
    const double SettleAfterJoiningMs = 60_000, SettleAfterStartMs = 5000;
    const string FolderLink = "mikefixfolder";
    /// <summary>Under each report in the chat.</summary>
    internal const string SendIt = $"\n\nIf Mike asked you to run this, send him the latest log: stutter.txt in <a href=\"{FolderLink}://stutter\">this folder</a>.";
    static string Folder => Path.Combine(GamePaths.DataPath, "MikeFix");
    readonly StutterFiles files = new(Folder);
    readonly StutterChanges changes = StutterChanges.InGame((ClientMain)capi.World, Path.Combine(Folder, "stutter-undo.json"), Path.Combine(GamePaths.ModConfig, MikeFixSystem.ConfigFile));
    long joined;
    StutterRun? run;

    /// <summary>Null if it is switched off.</summary>
    public static StutterCommand? Add(ICoreClientAPI capi)
    {
        if (!MF.Config.StutterCommand) return null;
        var command = new StutterCommand(capi);
        capi.Event.LevelFinalize += () => command.joined = Stopwatch.GetTimestamp();
        capi.Event.LeaveWorld += command.Leave;
        capi.RegisterLinkProtocol(FolderLink, _ => { if (OpenFolder() is { } problem) capi.ShowChatMessage(problem); });
        CompatCommands.Root(capi).BeginSubCommand("stutter").WithDescription("Finds out why the game stutters while you play, and which settings could help")
            .WithArgs(capi.ChatCommands.Parsers.OptionalWord("start, stop, last, folder, fix or undo"), capi.ChatCommands.Parsers.OptionalWord("minutes, for start"))
            .HandleWith(args => TextCommandResult.Success(command.Answer(args[0] as string, args[1] as string))).EndSubCommand();
        return command;
    }

    /// <summary>In singleplayer. The server is in the same process.</summary>
    public static void Add(ICoreServerAPI sapi)
    {
        if (MF.Config.StutterCommand && !sapi.Server.IsDedicated) sapi.Event.RegisterGameTickListener(_ => ServerStops.Tick(), 1);
    }

    static readonly string help = string.Join('\n',
        "<strong>Finds out why your game stutters, and which settings could help</strong>",
        $".mikefix stutter start: watches {StutterRun.UsualMinutes} minutes of play",
        $".mikefix stutter start 30: watches 30 minutes, or any time up to {StutterRun.MostMinutes}",
        ".mikefix stutter stop: ends it early",
        ".mikefix stutter last: shows the last report",
        ".mikefix stutter folder: opens the folder with the report",
        ".mikefix stutter fix: makes the changes the report suggests",
        ".mikefix stutter undo: puts them back");
    const string NoReport = "There is no report yet. .mikefix stutter start makes one.";

    /// <summary>How many minutes to look, or null if the word is no such number.</summary>
    internal static int? Minutes(string? word) => string.IsNullOrEmpty(word) ? StutterRun.UsualMinutes
        : int.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out int minutes) && minutes is >= StutterRun.UsualMinutes and <= StutterRun.MostMinutes ? minutes : null;

    /// <summary>For the chat.</summary>
    /// <param name="time">Only for "start".</param>
    string Answer(string? word, string? time)
    {
        var running = run != null && run == StutterRun.Current ? run : null;
        string left = running == null ? "" : $"Still looking: {(running.SecondsLeft <= 60 ? "less than a minute" : $"about {Math.Ceiling(running.SecondsLeft / 60):0} minutes")} of play left.";
        switch (word?.ToLowerInvariant())
        {
            case "start":
                if (running != null) return $"{left} .mikefix stutter stop ends it now.";
                return Minutes(time) is { } minutes ? Start(minutes) : $"The time has to be a whole number of minutes from {StutterRun.UsualMinutes} to {StutterRun.MostMinutes}, such as .mikefix stutter start 30";
            case "stop":
                if (running == null) return "Nothing is running. .mikefix stutter start begins.";
                running.Stop();
                run = null;
                return running.Seconds < StutterRun.LeastMinutes * 60 ? $"Stopped. Less than {StutterRun.LeastMinutes} minutes of play are too little to say anything." : Report(running.Result());
            case "last": return files.LastReport() is { } last ? CompatTalk.Safe(last) + SendIt : NoReport;
            case "folder": return OpenFolder() ?? "Opened. The latest report is stutter.txt.";
            case "fix" or "undo" when running != null: return $"{left} A change now would mix up the result. .mikefix stutter stop ends it now.";
            case "fix": return files.Before() is { } before ? BetweenFrames(() => changes.Apply(before.Suggested)) : NoReport;
            case "undo": return BetweenFrames(changes.Undo);
            default: return running == null ? help : $"{help}\n\n{left}";
        }
    }

    /// <summary>The answer comes a moment later. Empty until then, which the chat doesn't show.</summary>
    string BetweenFrames(Func<string> what)
    {
        if (!Patches.IsOn(StutterPatch.Name)) return what(); // nobody would call it then, and a typed command is between two frames
        StutterPatch.BetweenFrames(() =>
        {
            try { capi.ShowChatMessage(what()); }
            catch (Exception e) { capi.Logger.Error("[mikefix] The settings couldn't be changed: {0}", e); }
        });
        return "";
    }

    string Start(int minutes)
    {
        if (!Patches.IsOn(StutterPatch.Name)) return "This doesn't work with this version of the game, or another mod has removed what it needs. The log says more.";
        double since = joined == 0 ? 0 : Stopwatch.GetElapsedTime(joined).TotalMilliseconds;
        run = StutterRun.Start(capi, minutes, Math.Max(SettleAfterStartMs, SettleAfterJoiningMs - since), Done);
        return $"<strong>Looking for stutter for {minutes} minutes of play</strong>\n- Play as usual, and do what makes the game stutter.\n- Pauses, the menu and time in other windows don't count.\n- Nothing is changed. The report appears here.\n- To end it sooner: .mikefix stutter stop";
    }

    void Done(StutterNumbers? numbers, StutterRun of)
    {
        if (run == of) run = null;
        capi.ShowChatMessage(numbers == null ? "Looking for stutter has failed. The log says why." : Report(numbers));
    }

    /// <summary>Saves it, and returns it for the chat.</summary>
    string Report(StutterNumbers numbers)
    {
        var (before, setup) = (files.Before(), StutterRun.Setup());
        if (!StutterReport.IsSmooth(numbers)) numbers.Suggested = [.. StutterReport.Suggest(numbers, setup).Select(s => s.Change).OfType<StutterChange>()];
        string text = StutterReport.Text(numbers, before, setup, chat: true);
        return files.Save(numbers, StutterReport.Text(numbers, before, setup)) is { } problem ? $"{text}\n\nThe report couldn't be saved: {CompatTalk.Safe(problem)}" : text + SendIt;
    }

    /// <summary>Null if all went well, else what to say.</summary>
    static string? OpenFolder()
    {
        if (!Directory.Exists(Folder)) return NoReport;
        try
        {
            NetUtil.OpenUrlInBrowser(Folder); // as the game opens its own folders
            return null;
        }
        catch (Exception e) { return CompatTalk.Safe($"The folder couldn't be opened ({e.Message}). It is {Folder}"); }
    }

    /// <summary>Nothing of a closed world may stay, even if the game never said that it was left.</summary>
    public void Dispose()
    {
        run?.Stop();
        run = null;
        StutterPatch.ForgetBetweenFrames();
    }

    /// <summary>Nobody sees the report then, but ".mikefix stutter last" shows it in the next world.</summary>
    void Leave()
    {
        var left = run;
        run = null;
        if (left == null || !left.Stop() || left.Seconds < StutterRun.LeastMinutes * 60) return;
        try { Report(left.Result()); }
        catch (Exception e) { capi.Logger.Warning("[mikefix] The report about stutter couldn't be made: {0}", e.Message); }
    }
}
