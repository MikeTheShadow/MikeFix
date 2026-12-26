using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MikeFix.Tests;

public class SessionReleaseTests
{
    [Fact]
    public async Task Cleaning_up_waits_until_the_server_has_stopped()
    {
        bool stopped = false;
        var wait = SessionRelease.WaitUntil(() => Volatile.Read(ref stopped), 5, 0);
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);
        Volatile.Write(ref stopped, true);
        await wait.WaitAsync(System.TimeSpan.FromSeconds(5));
    }

    /// <summary>Without it, what mods still hold on to stays, however often the heap is cleaned up. Each time stops the menu for a moment.</summary>
    [Fact]
    public void The_menu_is_only_held_up_again_if_that_can_help()
    {
        Assert.Equal(2, SessionRelease.Retries(new MikeFixConfig { ClearStaleStaticReferences = true }).Length);
        Assert.Empty(SessionRelease.Retries(new MikeFixConfig { ClearStaleStaticReferences = false }));
    }
}
