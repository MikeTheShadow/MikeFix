using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace MikeFix;

/// <summary>
/// Spreads loading work over the cores. Parallel.For can't: the game limits the shared thread pool to ten
/// threads and fills it with loading jobs that take seconds, so often no other thread was left to help.
/// The threads here end when there has been nothing to do for a while.
/// </summary>
internal static class Threads
{
    const int IdleMs = 3000;

    /// <summary>Leaves some room for the game's window and the other loading threads.</summary>
    static readonly int most = Math.Clamp(Environment.ProcessorCount * 2 / 3, 1, 16);
    static readonly List<Job> jobs = [];
    static int alive;

    /// <summary>Runs body(0) to body(count - 1) in any order. The calling thread takes part, so this can be nested.</summary>
    /// <param name="first">What the calling thread does before it takes part.</param>
    public static void For(int count, Action<int> body, Action? first = null)
    {
        if (count <= 0)
        {
            first?.Invoke();
            return;
        }
        var job = new Job(count, body);
        bool shared = count > 1 || first != null;
        if (shared)
        {
            lock (jobs)
            {
                jobs.Add(job);
                try
                {
                    for (int wanted = Math.Min(first == null ? count - 1 : count, most); alive < wanted; alive++)
                    {
                        new Thread(Help) { IsBackground = true, Name = "mikefix-loading" }.Start();
                    }
                }
                catch (Exception) { } // no more threads to be had: those there are do it, or the calling one alone
                Monitor.PulseAll(jobs);
            }
        }
        try { first?.Invoke(); }
        finally
        {
            job.Work();
            if (shared) lock (jobs) jobs.Remove(job);
            job.Wait(); // also if the caller's own part failed: the helpers may still be writing to what the caller uses
        }
        job.ThrowError();
    }

    static void Help()
    {
        while (true)
        {
            Job? job;
            lock (jobs)
            {
                while ((job = jobs.FirstOrDefault(j => j.HasMore)) == null)
                {
                    if (Monitor.Wait(jobs, IdleMs)) continue;
                    alive--;
                    return;
                }
            }
            job.Work();
        }
    }

    sealed class Job(int count, Action<int> body)
    {
        readonly ManualResetEventSlim finished = new();
        int next, done;
        Exception? error;

        public bool HasMore => Volatile.Read(ref next) < count;

        public void Work()
        {
            while (HasMore)
            {
                int i = Interlocked.Increment(ref next) - 1;
                if (i >= count) return;
                try { body(i); }
                catch (Exception e) { Interlocked.CompareExchange(ref error, e, null); }
                if (Interlocked.Increment(ref done) == count) finished.Set();
            }
        }

        /// <summary>Waits until the helpers are done too.</summary>
        public void Wait() => finished.Wait();

        /// <summary>Throws the first exception, if any.</summary>
        public void ThrowError()
        {
            if (error != null) ExceptionDispatchInfo.Throw(error);
        }
    }
}
