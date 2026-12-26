using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Server;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The server of a singleplayer world saves on a background thread. "Leave world" shows a screen until that is done,
/// but when the window is closed, the game tells the server to stop and then ends without waiting, which can cut the
/// save off. This keeps the window open, on that same screen, until the server has stopped.
/// </summary>
internal static class SaveOnClosePatch
{
    static readonly SaveGuard guard = new();

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ClientPlatformWindows), "window_Closing"),
            postfix: new HarmonyMethod(typeof(SaveOnClosePatch), nameof(ClosingPostfix)));
        harmony.Patch(AccessTools.Method(typeof(ClientProgram), "OnExit"),
            prefix: new HarmonyMethod(typeof(SaveOnClosePatch), nameof(SignalPrefix)));
    }

    static void ClosingPostfix(ClientPlatformWindows __instance, CancelEventArgs e)
    {
        if (!MF.Config.FinishSavingBeforeClosing || e.Cancel) return;
        // A server that hasn't been told to stop is still loading its world: there is nothing to wait for.
        bool saving = __instance.IsServerRunning && __instance.ServerExitState is { Mode: not EnumExitMode.None };
        if (!guard.KeepOpen(saving, Environment.TickCount64, out bool first)) return;
        e.Cancel = true;
        if (!first) return;
        __instance.Logger.Notification("[mikefix] The window closes as soon as the world is saved");
        // Doesn't rely on a patch: closing the world runs the Dispose of every mod, and some remove patches there.
        Task.Run(async () =>
        {
            while (__instance.IsServerRunning) await Task.Delay(50);
            ScreenManager.EnqueueMainThreadTask(() =>
            {
                guard.Done();
                __instance.WindowExit("window close event, the world is saved", EnumExitMode.SoftExit);
            });
        });
    }

    /// <summary>
    /// Logging out or shutting down: the game would close the world on the thread the signal came in on, while the main thread is still drawing it. That can cut the save off, and it often
    /// crashes, also on somebody else's server.
    /// </summary>
    static bool SignalPrefix(ClientProgram __instance, PosixSignalContext ctx)
    {
        if (!MF.Config.FinishSavingBeforeClosing || ScreenManager.Platform is not { } platform) return true;
        ctx.Cancel = true;
        OnMainThreadOrHere(ScreenManager.EnqueueMainThreadTask, () => platform.WindowExit("SIGTERM or SIGINT received", EnumExitMode.HardExit), TimeSpan.FromSeconds(10));
        return false;
    }

    /// <summary>If the main thread hangs, the world is still closed and saved, on another thread as the game does it.</summary>
    internal static Task OnMainThreadOrHere(Action<Action> enqueue, Action exit, TimeSpan patience)
    {
        int begun = 0;
        void Once() { if (Interlocked.Exchange(ref begun, 1) == 0) exit(); }
        enqueue(Once);
        return Task.Delay(patience).ContinueWith(_ => Once(), TaskScheduler.Default);
    }

    public sealed class SaveGuard
    {
        /// <summary>After this, closing the window again closes it, in case the server hangs.</summary>
        public const long GiveUpAfterMs = 120_000;

        long since = -1;

        public bool KeepOpen(bool saving, long now, out bool first)
        {
            first = saving && since < 0;
            if (first) since = now;
            return saving && now - since < GiveUpAfterMs;
        }

        public void Done() => since = -1;
    }
}
