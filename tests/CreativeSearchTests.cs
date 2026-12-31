using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class CreativeSearchTests
{
    [Fact]
    public void Descriptions_wait_until_every_mod_is_loaded()
    {
        var world = new object();
        var done = new List<int>();
        Assert.True(CreativeSearchPatch.Wait(world, () => done.Add(1)));
        Assert.True(CreativeSearchPatch.Wait(world, () => done.Add(2)));
        Assert.Empty(done);
        CreativeSearchPatch.Finished(world, work => work());
        Assert.Equal([1, 2], done);
        CreativeSearchPatch.Finished(world, work => work());
        Assert.Equal([1, 2], done);
    }

    [Fact]
    public void In_a_loaded_world_nothing_waits()
    {
        var world = new object();
        CreativeSearchPatch.Finished(world, _ => { });
        Assert.False(CreativeSearchPatch.Wait(world, () => { }));
        Assert.True(CreativeSearchPatch.Wait(new object(), () => { })); // the next world does
    }

    [Fact]
    public void Nothing_is_lost_when_both_happen_at_once()
    {
        for (int i = 0; i < 2000; i++)
        {
            var world = new object();
            int ran = 0;
            Parallel.Invoke(
                () => { if (!CreativeSearchPatch.Wait(world, () => System.Threading.Interlocked.Increment(ref ran))) System.Threading.Interlocked.Increment(ref ran); },
                () => CreativeSearchPatch.Finished(world, work => work()));
            Assert.Equal(1, ran);
        }
    }

    [Fact]
    public void Compacting_waits_from_the_moment_the_search_is_queued_until_it_is_done()
    {
        Assert.False(CreativeSearchPatch.Running);
        bool during = false;
        var work = CreativeSearchPatch.Counted(() => during = CreativeSearchPatch.Running);
        Assert.True(CreativeSearchPatch.Running);
        work();
        Assert.True(during);
        Assert.False(CreativeSearchPatch.Running);
    }

    [Fact]
    public void A_search_that_fails_does_not_keep_compacting_waiting()
    {
        var work = CreativeSearchPatch.Counted(() => throw new InvalidOperationException());
        Assert.Throws<InvalidOperationException>(work);
        Assert.False(CreativeSearchPatch.Running);
    }

    [Fact]
    public void The_games_own_run_counts_as_well()
    {
        bool before = MF.Config.PrepareCreativeSearchLater;
        MF.Config.PrepareCreativeSearchLater = false;
        try
        {
            Assert.True(CreativeSearchPatch.Prefix(null!, null!, out bool runs));
            Assert.True(CreativeSearchPatch.Running);
            CreativeSearchPatch.Finalizer(runs);
            Assert.False(CreativeSearchPatch.Running);
            CreativeSearchPatch.Finalizer(false);
            Assert.False(CreativeSearchPatch.Running);
        }
        finally { MF.Config.PrepareCreativeSearchLater = before; }
    }
}
