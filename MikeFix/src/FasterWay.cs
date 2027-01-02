using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL;

namespace MikeFix;

/// <summary>
/// Finds out by measuring whether a way of drawing that shows the same picture is faster on this graphics card and for what is in view right now: every now and then, a few frames are drawn in both ways,
/// in turns, and the faster one is kept. Never waits for the graphics card: the times are picked up when they are ready.
/// </summary>
internal sealed class FasterWay
{
    /// <summary>In both halves each way comes first and last once, so a trend cancels out.</summary>
    static readonly bool[] order = [true, false, false, true, false, true, true, false, true, false, false, true, false, true, true, false];
    /// <summary>In milliseconds. While the answer stays the same, it asks less and less often, so that frames drawn the slower way are far less than one in a hundred.</summary>
    const long ShortPause = 4000, LongPause = 32000;

    readonly Queue<(int From, int To, bool Other)> waiting = new();
    readonly Stack<int> free = new();
    readonly List<double> usual = [], other = [];
    int step = order.Length, from;
    long last = -ShortPause, pause = ShortPause;
    bool drawnOther, open, works, asked;

    /// <summary>Whether the other way is the faster one, as far as we know.</summary>
    public bool Better { get; private set; }

    /// <summary>Right before drawing. True: draw it the other way this time.</summary>
    public bool Begin()
    {
        if (!asked)
        {
            asked = true;
            GL.GetQuery(QueryTarget.Timestamp, GetQueryParam.QueryCounterBits, out int bits);
            works = bits > 0;
        }
        if (!works) return false;
        Collect();
        if (step >= order.Length && waiting.Count == 0 && Environment.TickCount64 - last >= pause)
        {
            usual.Clear();
            other.Clear();
            step = 0;
        }
        open = step < order.Length;
        if (!open) return Better;
        drawnOther = order[step++];
        from = Stamp();
        return drawnOther;
    }

    /// <summary>Right after drawing.</summary>
    public void End()
    {
        if (!open) return;
        open = false;
        waiting.Enqueue((from, Stamp(), drawnOther));
    }

    int Stamp()
    {
        int query = free.Count > 0 ? free.Pop() : GL.GenQuery();
        GL.QueryCounter(query, QueryCounterTarget.Timestamp);
        return query;
    }

    void Collect()
    {
        while (waiting.TryPeek(out var one))
        {
            GL.GetQueryObject(one.To, GetQueryObjectParam.QueryResultAvailable, out int ready);
            if (ready == 0) return;
            waiting.Dequeue();
            GL.GetQueryObject(one.From, GetQueryObjectParam.QueryResult, out long start);
            GL.GetQueryObject(one.To, GetQueryObjectParam.QueryResult, out long end);
            free.Push(one.From);
            free.Push(one.To);
            (one.Other ? other : usual).Add(end - start);
            if (usual.Count + other.Count < order.Length) continue;
            bool before = Better;
            Better = Decide(before, usual, other);
            pause = NextPause(pause, Better == before);
            last = Environment.TickCount64;
        }
    }

    /// <summary>What is in view is different now, so the answer may be too.</summary>
    public void AskSoon() => pause = ShortPause;

    internal static long NextPause(long pause, bool same) => same ? Math.Min(pause * 2, LongPause) : ShortPause;

    /// <summary>Changes only for a clear difference. Goes by the middle values, as single frames can be far off.</summary>
    internal static bool Decide(bool better, List<double> usual, List<double> other)
    {
        double without = Middle(usual), with = Middle(other);
        if (!(without > 0) || !(with > 0)) return false; // the driver has no real clock
        return better ? with < without : with < without * 0.96;
    }

    static double Middle(List<double> times)
    {
        if (times.Count == 0) return 0;
        times.Sort();
        return (times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2;
    }
}
