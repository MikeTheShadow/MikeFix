using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace MikeFix;

/// <summary>The settings that suggestions depend on, as they are at the end of a run.</summary>
internal sealed class StutterSetup
{
    public int OptimizeRam, Shadows, Ssao, ViewDistance, ChunkLimiter;
    /// <summary>Started with DOTNET_gcServer=1 or the like. Then into how many parts memory is divided: one for each core, unless DOTNET_GCHeapCount says less.</summary>
    public bool ServerGc;
    public long GcHeaps;
    public MikeFixConfig Config = new();
}

/// <summary>Turns what a run has found into plain words, and into settings to try. Only where there is a reason for it, see the design.</summary>
internal static class StutterReport
{
    const int MostSuggestions = 3;
    /// <summary>A cause has to take this share of the lost time before anything is suggested for it.</summary>
    const double Share = 0.15;
    const double VeryLong = 500;
    /// <summary>Runs of the same game differ by about this much.</summary>
    const double Differs = 0.25;

    static string N(double number, string format = "0.#") => number.ToString(format, CultureInfo.InvariantCulture);
    static string Time(double ms) => ms >= 1000 ? N(ms / 1000) + "s" : N(ms, "0") + "ms";

    /// <summary>Less than a second in 15 minutes, and nothing that stands out.</summary>
    public static bool IsSmooth(StutterNumbers now) => now.LostPerMinute < 1000 / 15.0 && now.WorstFrame < VeryLong;

    /// <summary>The server hung, or was slow for a twentieth of the time. A single short one is usual.</summary>
    static bool ServerMatters(StutterNumbers now) => now.Silences >= 2 || now.WorstSilence >= 2000 || now.SlowMs >= now.Seconds * 50;

    /// <summary>Time lost while drawing may be the graphics card, or a mod that holds up the game there. Only where the game also waits for the card itself, it is likely the card.</summary>
    static bool IsLikelyTheCard(CauseSum drawing, StutterNumbers now) => now.Causes.Where(c => c.Cause == StutterCause.Screen).Sum(c => c.Lost) * 4 >= drawing.Lost;

    /// <param name="window">For the window: with bold headings, and with its buttons instead of commands. Otherwise plain, for the file.</param>
    public static string Text(StutterNumbers now, StutterNumbers? before, StutterSetup setup, bool window = false)
    {
        var text = new StringBuilder();
        void Heading(string heading)
        {
            if (text.Length > 0) text.AppendLine();
            text.AppendLine(window ? $"<strong>{heading}</strong>" : heading);
        }

        Heading($"Benchmark report: {N(now.Seconds / 60)}m");
        text.AppendLine($"Average FPS: {N(now.AverageFps, "0")}");
        text.AppendLine($"Long frames: {now.LongFrames}");
        if (now.LongFrames > 0)
        {
            text.AppendLine($"Longest frame: {Time(now.WorstFrame)}");
            Heading("Causes:");
            foreach (var cause in now.Causes.Where(c => c.Lost >= now.Lost * 0.03))
                text.AppendLine($"{N(cause.Lost * 100 / now.Lost, "0")}% {Name(cause)} ({cause.Frames}x, worst {Time(cause.WorstFrame)})");
        }

        Heading("Settings to try:");
        bool smooth = IsSmooth(now);
        var suggestions = smooth ? [] : Suggest(now, setup);
        if (smooth) text.AppendLine(ServerMatters(now) ? "None: your game itself hardly stutters. See below." : "None: No significant stutter was detected.");
        else if (suggestions.Count == 0) text.AppendLine("No setting is known that would help with this. Report to @MikeTheShadow on discord if you're still experiencing issues.");
        for (int i = 0; i < suggestions.Count; i++)
        {
            text.AppendLine($"{i + 1}. {suggestions[i].Do}");
            text.AppendLine($"    {suggestions[i].Why}");
        }
        if (!smooth && now.Causes.Any(c => (c.Cause is StutterCause.Regular or StutterCause.Tasks or StutterCause.Overlays || c.Cause == StutterCause.Drawing && !IsLikelyTheCard(c, now)) && Matters(c, now)))
            text.AppendLine("A mod may be behind part of it. It might be best to review what you have installed for anything that could cause lag.");
        if (suggestions.Any(s => s.Change != null))
        {
            text.AppendLine().AppendLine(window ? "The button \"Make changes\" does this for you." : "The window of .mikefix benchmark can make these changes automatically.");
            var byHand = suggestions.Select((s, i) => (s.Change, Number: i + 1)).Where(s => s.Change == null).Select(s => s.Number).ToList();
            if (byHand.Count > 0) text.AppendLine(byHand.Count == 1 ? $"Only number {byHand[0]} has to be done by hand." : $"Numbers {string.Join(" and ", byHand)} have to be done by hand.");
        }

        if (before != null)
        {
            Heading("Compared with last time:");
            text.AppendLine(Compare(before, now));
        }
        if (ServerMatters(now))
        {
            Heading("The server:");
            if (now.Silences > 0) text.AppendLine($"It went silent {(now.Silences == 1 ? "once" : now.Silences + " times")}, for up to {Time(now.WorstSilence)}.");
            if (now.SlowMs >= now.Seconds * 50) text.AppendLine($"It was slow to answer for {Time(now.SlowMs)} in all.");
            text.AppendLine("Animals and blocks then jerk or react late. That is the server or your connection, so settings of your own don't help. Tell the server's admin.");
        }
        if (now.ServerStops > 0)
        {
            Heading("Also noticed:");
            text.AppendLine($"Animals and blocks stood still {(now.ServerStops == 1 ? "once" : now.ServerStops + " times")}, for up to {Time(now.WorstServerStop)}. That is usually the world being saved, and doesn't slow down the picture.");
        }
        return text.ToString().TrimEnd();
    }

    static string Name(CauseSum cause) => cause.Cause switch
    {
        StutterCause.Memory => "Cleaning up memory",
        StutterCause.Screen => "Waiting for the graphics card or screen",
        StutterCause.NewLand => "New land being drawn",
        StutterCause.LandArriving => "Probably new land arriving",
        StutterCause.LandChanges => "Changes to land: building, light, water",
        StutterCause.Window => WindowName(cause.Window),
        StutterCause.Input => "A key or click",
        StutterCause.Overlays => "Hotbar, map and displays of mods",
        StutterCause.Drawing => "Drawing the world",
        StutterCause.Regular => "Regular work of the game or a mod",
        StutterCause.Tasks => "Work left by other threads",
        _ => "Unknown",
    };

    internal static bool IsHandbook(string? window) => window?.EndsWith("Handbook", StringComparison.Ordinal) == true;

    internal static string WindowName(string? window)
    {
        if (window == null) return "A window";
        if (IsHandbook(window)) return "The handbook";
        if (window == "GuiDialogInventory") return "The inventory";
        if (window == "GuiDialogWorldMap") return "The map";
        string name = window;
        foreach (var start in new[] { "GuiDialog", "Gui", "Dialog" })
            if (name.StartsWith(start, StringComparison.Ordinal) && name.Length > start.Length) { name = name[start.Length..]; break; }
        var words = new StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1])) words.Append(' ');
            words.Append(name[i]);
        }
        return CompatTalk.Safe($"The window \"{words}\"");
    }

    static bool Matters(CauseSum cause, StutterNumbers now) => cause.Lost >= now.Lost * Share && (cause.Frames >= 3 || cause.WorstFrame >= VeryLong);

    /// <param name="Do">What to change.</param>
    /// <param name="Change">The same for the button "Make changes", or null if only the player can do it.</param>
    internal readonly record struct Suggestion(string Do, string Why, StutterChange? Change);

    const string NextJoin = " Counts from the next time you join a world.";

    internal static List<Suggestion> Suggest(StutterNumbers now, StutterSetup setup)
    {
        // By what they change, so that none comes twice. Those for the biggest cause first.
        var found = new List<(string About, Suggestion What)>();
        void Add(string about, string what, string why, StutterSetting? setting = null, int from = 0, int to = 0)
        {
            if (found.All(f => f.About != about)) found.Add((about, new(what, why, setting is { } s ? new() { What = s, From = from, To = to } : null)));
        }
        int lowerView = setup.ViewDistance * 3 / 4 / 32 * 32; // the slider goes in steps of 32
        void AddView(string why)
        {
            if (setup.ViewDistance > 256) Add("view", $"View Distance: {setup.ViewDistance} to {lowerView}", why + " Counts at once.", StutterSetting.ViewDistance, setup.ViewDistance, lowerView);
        }

        foreach (var cause in now.Causes.Where(c => Matters(c, now)))
        {
            switch (cause.Cause)
            {
                case StutterCause.Memory:
                    // What saves time here needs more memory, which would make it worse then.
                    bool full = cause.WithMemoryNearlyFull * 3 >= cause.Frames;
                    if (full) Add("memory", "Close other programs", "The memory of your computer was nearly full.");
                    if (full) AddView("The game then needs less memory.");
                    if (!full && setup.OptimizeRam == 2)
                        Add("ram", "Optimize RAM: set it to \"Optimize somewhat\"", "The stronger level cleans up more often, and the game itself warns of lag spikes. Needs more memory." + NextJoin, StutterSetting.OptimizeRam, 2, 1);
                    if (setup.ServerGc && cause.WorstPause > 100)
                    {
                        if (setup.GcHeaps > 8) Add("gc", "Add DOTNET_GCHeapCount=8 where you start the game", "You already start it with DOTNET_gcServer=1. In our test, 8 parts instead of one for each core meant far fewer long frames.");
                        else Add("gc", "As a test, remove DOTNET_gcServer=1 where you start the game", "It is on now. Without it, cleanups should be shorter, but there are more of them, and worlds load more slowly. If that isn't better, put it back.");
                    }
                    if (!full && now.Singleplayer && setup.Config.RestIdleChunkThread)
                        Add("rest", "Type: .mikefix config RestIdleChunkThread off", "Cleanups are then shorter, but more frequent." + NextJoin, StutterSetting.RestIdleChunkThread, 1, 0);
                    break;
                case StutterCause.Drawing when !IsLikelyTheCard(cause, now): break;
                case StutterCause.Screen or StutterCause.Drawing:
                    if (setup.Shadows > 1) Add("shadows", "Shadows: one step lower", "Less work for the graphics card. Counts at once.", StutterSetting.Shadows, setup.Shadows, setup.Shadows - 1);
                    if (setup.Ssao > 0) Add("ssao", setup.Ssao == 1 ? "SSAO: off" : "SSAO: one step lower, or off", "The game itself says that it costs a lot. Counts at once.", StutterSetting.Ssao, setup.Ssao, setup.Ssao - 1);
                    AddView("There is less to draw then.");
                    break;
                case StutterCause.NewLand:
                    // From here on, more than half of what the game hands over in a frame comes from the part that the setting divides.
                    if (setup.ChunkLimiter is >= 0 and <= 5 && cause.ChunksWaiting > 3 << setup.ChunkLimiter)
                        Add("limiter", $"Type: .clientconfig chunkVerticesUploadRateLimiter {setup.ChunkLimiter + 1}", $"It is {setup.ChunkLimiter} now. New land then comes in smaller portions, so it takes a little longer to appear. Counts at once.", StutterSetting.ChunkLimiter, setup.ChunkLimiter, setup.ChunkLimiter + 1);
                    AddView("New land then comes in smaller portions, and there is less of it.");
                    break;
                case StutterCause.Window when IsHandbook(cause.Window):
                    foreach (var (on, setting) in new[] { (setup.Config.LoadHandbookLazily, StutterSetting.LoadHandbookLazily), (setup.Config.NarrowHandbookPages, StutterSetting.NarrowHandbookPages) })
                        if (!on) Add(setting.ToString(), $"Type: .mikefix config {setting} on", "Pages of the handbook then open faster." + NextJoin, setting, 0, 1);
                    break;
            }
        }
        return [.. found.Take(MostSuggestions).Select(f => f.What)];
    }

    internal static string Compare(StutterNumbers before, StutterNumbers now)
    {
        double then = before.LostPerMinute, today = now.LostPerMinute;
        var text = new StringBuilder($"Lost per minute of play: {Time(then)} then, {Time(today)} now. ");
        text.Append(Math.Abs(today - then) < Differs * Math.Max(then, today) || Math.Max(then, today) < 1 ? "That is no clear difference." : today < then ? "That is better." : "That is worse.");
        if (before.ViewDistance != now.ViewDistance) text.Append($" The view distance was {before.ViewDistance} then and is {now.ViewDistance} now.");
        double less = Math.Min(before.BlocksMoved / Math.Max(before.Seconds, 1), now.BlocksMoved / Math.Max(now.Seconds, 1)), more = Math.Max(before.BlocksMoved / Math.Max(before.Seconds, 1), now.BlocksMoved / Math.Max(now.Seconds, 1));
        if (before.Singleplayer != now.Singleplayer) text.Append(" The two are hard to compare: one was in singleplayer, the other in multiplayer.");
        else if (Math.Max(before.BlocksMoved, now.BlocksMoved) >= 200 && more > less * 2) text.Append(" The two are hard to compare, because you travelled much more in one of them.");
        return text.ToString();
    }
}
