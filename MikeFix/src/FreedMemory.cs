using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Vintagestory.API.Common;

namespace MikeFix;

/// <summary>
/// Memory that libraries outside of .NET have freed mostly stays with the process on Linux, for the next time they need some. This
/// gives it back to the system. Windows has no such thing, and neither do Linux systems without glibc.
/// </summary>
internal static class FreedMemory
{
    public const int EveryMs = 5 * 60_000;

    static int unavailable = OperatingSystem.IsLinux() ? 0 : 1, running;
    static bool reported;

    [DllImport("libc", EntryPoint = "malloc_trim")]
    static extern int MallocTrim(nuint keep);

    /// <summary>Each of the library's areas is locked while it is searched, so this is not for the main thread.</summary>
    public static void ReturnInBackground(ILogger log)
    {
        if (!MF.Config.ReturnFreedMemory || Volatile.Read(ref unavailable) == 1 || Interlocked.Exchange(ref running, 1) == 1) return;
        new Thread(() =>
        {
            try { Return(log); }
            catch (Exception e)
            {
                Volatile.Write(ref unavailable, 1);
                log.Warning("Stopped returning freed memory to the system: {0}", e);
            }
            finally { Volatile.Write(ref running, 0); }
        }) { IsBackground = true, Name = "mikefix-freed-memory" }.Start();
    }

    /// <summary>False if this system can't.</summary>
    internal static bool Return(ILogger? log)
    {
        if (Volatile.Read(ref unavailable) == 1) return false;
        try
        {
            long before = Environment.WorkingSet;
            var sw = Stopwatch.StartNew();
            MallocTrim(0);
            log?.Log(reported ? EnumLogType.VerboseDebug : EnumLogType.Notification, "Returned freed memory to the system in {0} ms: process {1} -> {2}",
                sw.ElapsedMilliseconds, HeapCompactor.Mb(before), HeapCompactor.Mb(Environment.WorkingSet));
            reported = true;
            return true;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Volatile.Write(ref unavailable, 1);
            return false;
        }
    }
}
