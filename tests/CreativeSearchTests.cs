using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace MikeFix.Tests;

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
}
