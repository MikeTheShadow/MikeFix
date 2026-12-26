using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace MikeFix;

/// <summary>
/// Runs long main-thread work in slices, so the game keeps drawing in between. The work gets a thread of
/// its own, but only ever runs while the main thread waits for it inside Step(), so game code in it needs
/// no locking. It stops at a Pause() once its time is up. Never pause while holding a lock: the main
/// thread carries on and may want the same one.
/// </summary>
internal sealed class SlicedWork
{
    sealed class CancelledException : Exception;

    [ThreadStatic] static SlicedWork? current;

    readonly Action work;
    readonly SemaphoreSlim workersTurn = new(0), mainsTurn = new(0);
    Thread? thread;
    Action? mainThreadJob;
    Exception? mainThreadError;
    long started;
    TimeSpan budget;
    bool cancelled;

    public SlicedWork(Action work) => this.work = work;

    /// <summary>True on a thread that is running sliced work.</summary>
    public static bool Inside => current != null;

    public bool Done { get; private set; }
    public Exception? Error { get; private set; }

    /// <summary>Lets the work run until the first pause after the given time, or until it is done.</summary>
    public void Step(TimeSpan time)
    {
        if (Done) return;
        budget = time;
        started = Stopwatch.GetTimestamp();
        if (thread == null)
        {
            var culture = CultureInfo.CurrentCulture;
            thread = new Thread(() => Run(culture)) { IsBackground = true, Name = "MikeFix sliced work" };
            thread.Start();
        }
        else workersTurn.Release();

        while (true)
        {
            mainsTurn.Wait();
            if (mainThreadJob is not { } job) return;
            mainThreadJob = null;
            try { job(); }
            catch (Exception e) { mainThreadError = e; }
            workersTurn.Release();
        }
    }

    /// <summary>Ends the work at the pause it is waiting in and returns once it has stopped.</summary>
    public void Cancel()
    {
        cancelled = true;
        if (thread == null) Done = true;
        while (!Done) Step(TimeSpan.Zero);
    }

    void Run(CultureInfo culture)
    {
        CultureInfo.CurrentCulture = culture;
        current = this;
        try { work(); }
        catch (CancelledException) { }
        catch (Exception e) { if (!cancelled) Error = e; }
        current = null;
        Done = true;
        mainsTurn.Release();
    }

    void HandOver()
    {
        mainsTurn.Release();
        workersTurn.Wait();
    }

    /// <summary>A place where the work may stop for now. Does nothing on any other thread.</summary>
    public static void Pause()
    {
        if (current is not { } me) return;
        if (!me.cancelled && Stopwatch.GetElapsedTime(me.started) >= me.budget) me.HandOver();
        if (me.cancelled) throw new CancelledException();
    }

    /// <summary>For things only the main thread may do, such as uploading a texture.</summary>
    public static void OnMainThread(Action job)
    {
        if (current is not { } me)
        {
            job();
            return;
        }
        me.mainThreadJob = job;
        me.HandOver();
        if (me.mainThreadError is not { } error) return;
        me.mainThreadError = null;
        ExceptionDispatchInfo.Capture(error).Throw();
    }
}
