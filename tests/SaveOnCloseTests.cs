using System.ComponentModel;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class SaveOnCloseTests
{
    [Fact]
    public void Keeps_the_window_open_only_while_saving_and_not_for_ever()
    {
        var guard = new SaveOnClosePatch.SaveGuard();
        Assert.False(guard.KeepOpen(false, 1000, out bool first));
        Assert.False(first);
        Assert.True(guard.KeepOpen(true, 2000, out first));
        Assert.True(first);
        Assert.True(guard.KeepOpen(true, 3000, out first)); // closed a second time while it saves
        Assert.False(first);
        Assert.False(guard.KeepOpen(false, 4000, out _)); // saved
        Assert.False(guard.KeepOpen(true, 2000 + SaveOnClosePatch.SaveGuard.GiveUpAfterMs, out _));
        guard.Done();
        Assert.True(guard.KeepOpen(true, 500_000, out first)); // another world
        Assert.True(first);
    }

    [Fact]
    public void The_games_methods_can_be_patched()
    {
        var harmony = new Harmony("mikefix-test-close");
        try { SaveOnClosePatch.Apply(harmony); }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    /// <summary>The game alone closes the world on the signal's thread, which works even if the window hangs.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async System.Threading.Tasks.Task A_signal_closes_the_world_once_even_if_the_main_thread_hangs(bool hangs)
    {
        int closed = 0;
        System.Action? late = null;
        await SaveOnClosePatch.OnMainThreadOrHere(run => { if (hangs) late = run; else run(); }, () => closed++, System.TimeSpan.FromMilliseconds(20));
        Assert.Equal(1, closed);
        late?.Invoke();
        Assert.Equal(1, closed);
    }
}
