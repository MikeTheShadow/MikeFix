using System;
using System.Collections.Generic;
using System.Linq;

namespace MikeFix;

/// <summary>What a frame is made of. Each part is timed by itself, and together they are the whole frame.</summary>
internal enum FramePart
{
    /// <summary>The game sleeps to keep to the highest frame rate that is set.</summary>
    Limiter,
    /// <summary>Handing the finished picture over, which waits for the graphics card and the screen.</summary>
    Screen,
    /// <summary>Keys and mouse buttons.</summary>
    Input,
    /// <summary>What the game and mods do in every tick.</summary>
    Regular,
    /// <summary>Handing finished chunks to the graphics card.</summary>
    Chunks,
    /// <summary>What other threads have left for the main thread, such as chunks that have arrived.</summary>
    Tasks,
    /// <summary>Windows, and what is always on the screen.</summary>
    Flat,
    Drawing,
    Rest,
}

public enum StutterCause { Unknown, Memory, Screen, NewLand, LandArriving, LandChanges, Window, Input, Overlays, Drawing, Regular, Tasks }

/// <summary>One frame that counts. The same object is filled again for each.</summary>
internal sealed class Frame
{
    public static readonly int PartCount = Enum.GetValues<FramePart>().Length;

    public readonly double[] Parts = new double[PartCount];
    public double Total;
    /// <summary>How long .NET stopped the game to clean up memory, in all and while waiting for the screen.</summary>
    public double Pause, PauseInScreen;
    public bool NewLandRecently, NewLandNow;

    public double this[FramePart part]
    {
        get => Parts[(int)part];
        set => Parts[(int)part] = value;
    }
}

/// <summary>What is only looked up for a long frame.</summary>
/// <param name="Window">The class of the window that was open, or null.</param>
/// <param name="MemoryNearlyFull">On the computer, not only in the game.</param>
/// <param name="ChunksWaiting">Finished chunks that wait to be handed over.</param>
internal readonly record struct Around(string? Window, bool MemoryNearlyFull, int ChunksWaiting);

/// <summary>What one cause took over all long frames.</summary>
public sealed class CauseSum
{
    public StutterCause Cause;
    public string? Window;
    public int Frames;
    /// <summary>More than these frames usually take, in milliseconds.</summary>
    public double Lost;
    public double WorstFrame, WorstPause;
    public int WithMemoryNearlyFull;
    public double ChunksWaiting;
}

/// <summary>What a run has found. Saved, to compare the next one with it.</summary>
public sealed class StutterNumbers
{
    public double Seconds;
    public double AverageFps;
    /// <summary>The median frame, in milliseconds.</summary>
    public double UsualFrame;
    public int LongFrames;
    public double Lost, WorstFrame;
    /// <summary>The biggest first.</summary>
    public List<CauseSum> Causes = [];
    public bool Singleplayer;
    public int ViewDistance;
    public double BlocksMoved;
    public int ServerStops;
    public double WorstServerStop;

    /// <summary>What the report suggests and ".mikefix stutter fix" can do.</summary>
    public List<StutterChange> Suggested = [];

    public double LostPerMinute => Seconds <= 0 ? 0 : Lost * 60 / Seconds;
}

/// <summary>
/// Finds the frames that took much longer than usual, and what made each of them long. Knows nothing of the game, so that it can be tested.
/// Makes no garbage for ordinary frames, since garbage is one of the causes it looks for.
/// </summary>
internal sealed class StutterTally
{
    public const int Remembered = 240, MedianEvery = 60;
    /// <summary>A long frame takes this many times the usual, and this many milliseconds more.</summary>
    public const double Times = 2, More = 25;

    // The last frames: one row for each part, and one for the whole.
    readonly double[][] last = [.. Enumerable.Range(0, Frame.PartCount + 1).Select(_ => new double[Remembered])];
    readonly double[] usual = new double[Frame.PartCount + 1];
    readonly double[] sorted = new double[Remembered];
    readonly Dictionary<(StutterCause, string?), CauseSum> causes = [];
    int seen;
    double milliseconds, lost, worst;
    int longFrames;
    /// <summary>The usual frame at each time it was worked out, for the one that stands for the whole run.</summary>
    readonly List<double> usuals = [];

    public double Seconds => milliseconds / 1000;
    public double UsualFrame => usual[Frame.PartCount];

    /// <summary>Whether this frame is long. Nothing is before enough frames were seen. Doesn't count it yet.</summary>
    public bool IsLong(Frame frame) => seen >= Remembered && frame.Total >= UsualFrame * Times && frame.Total >= UsualFrame + More;

    public void Count(Frame frame)
    {
        milliseconds += frame.Total;
        int at = seen % Remembered;
        for (int i = 0; i < Frame.PartCount; i++) last[i][at] = frame.Parts[i];
        last[Frame.PartCount][at] = frame.Total;
        if (++seen < Remembered || seen % MedianEvery != 0) return;
        for (int i = 0; i <= Frame.PartCount; i++)
        {
            Array.Copy(last[i], sorted, Remembered);
            Array.Sort(sorted);
            usual[i] = sorted[Remembered / 2];
        }
        usuals.Add(UsualFrame);
    }

    /// <summary>Call before <see cref="Count"/>.</summary>
    public void CountLong(Frame frame, Around around)
    {
        double more = frame.Total - UsualFrame;
        longFrames++;
        lost += more;
        worst = Math.Max(worst, frame.Total);
        var cause = CauseOf(frame, around.Window != null);
        var window = cause == StutterCause.Window ? around.Window : null;
        if (!causes.TryGetValue((cause, window), out var sum)) causes[(cause, window)] = sum = new() { Cause = cause, Window = window };
        sum.Frames++;
        sum.Lost += more;
        sum.WorstFrame = Math.Max(sum.WorstFrame, frame.Total);
        sum.WorstPause = Math.Max(sum.WorstPause, frame.Pause);
        if (around.MemoryNearlyFull) sum.WithMemoryNearlyFull++;
        sum.ChunksWaiting += (around.ChunksWaiting - sum.ChunksWaiting) / sum.Frames;
    }

    double Grew(Frame frame, FramePart part) => frame[part] - usual[(int)part];

    internal StutterCause CauseOf(Frame frame, bool windowOpen)
    {
        double more = frame.Total - UsualFrame, before = frame.Pause - frame.PauseInScreen;
        if (frame.Pause >= more / 2)
        {
            // With vsync the main thread mostly waits for the screen, so a cleanup that another thread started usually falls into that. Only if the wait
            // is a good deal longer than the cleanup, there was something else as well, and nobody can say which of them mattered.
            bool somethingElse = before < more / 2 && Grew(frame, FramePart.Screen) - frame.PauseInScreen > Math.Max(UsualFrame, more / 4);
            return somethingElse ? StutterCause.Unknown : StutterCause.Memory;
        }
        var most = FramePart.Rest;
        for (var part = (FramePart)0; (int)part < Frame.PartCount; part++)
            if (Grew(frame, part) > Grew(frame, most)) most = part;
        // The cleanup may have happened in that part. If it isn't enough without it, it isn't certain.
        if (Grew(frame, most) - (most == FramePart.Screen ? frame.PauseInScreen : before) < more / 2) return StutterCause.Unknown;
        return most switch
        {
            FramePart.Screen => StutterCause.Screen,
            FramePart.Chunks => frame.NewLandRecently ? StutterCause.NewLand : StutterCause.LandChanges,
            FramePart.Tasks => frame.NewLandNow ? StutterCause.LandArriving : StutterCause.Tasks,
            FramePart.Input => windowOpen ? StutterCause.Window : StutterCause.Input,
            FramePart.Flat => windowOpen ? StutterCause.Window : StutterCause.Overlays,
            FramePart.Drawing => StutterCause.Drawing,
            FramePart.Regular => StutterCause.Regular,
            _ => StutterCause.Unknown, // a limiter that sleeps too long only means that something else kept the processor busy
        };
    }

    /// <summary>What was found so far. What only the game knows is left empty.</summary>
    public StutterNumbers Result()
    {
        usuals.Sort();
        return new()
        {
            Seconds = Seconds,
            AverageFps = milliseconds <= 0 ? 0 : seen / Seconds,
            UsualFrame = usuals.Count == 0 ? 0 : usuals[usuals.Count / 2],
            LongFrames = longFrames,
            Lost = lost,
            WorstFrame = worst,
            Causes = [.. causes.Values.OrderByDescending(c => c.Lost)],
        };
    }
}
