using System;
using System.Linq;
using System.Threading;
using Xunit;

namespace MikeFix.Tests;

public class ThreadsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5000)]
    public void Runs_every_index_once(int count)
    {
        var runs = new int[count];
        Threads.For(count, i => Interlocked.Increment(ref runs[i]));
        Assert.All(runs, n => Assert.Equal(1, n));
    }

    [Fact]
    public void Can_be_nested_and_used_from_several_threads()
    {
        int total = 0;
        var callers = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
            Threads.For(20, _ => Threads.For(50, _ => Interlocked.Increment(ref total))))).ToArray();
        foreach (var caller in callers) caller.Start();
        foreach (var caller in callers) Assert.True(caller.Join(20000));
        Assert.Equal(8 * 20 * 50, total);
    }

    [Fact]
    public void Finishes_the_rest_and_throws_the_exception_itself()
    {
        int ran = 0;
        var e = Assert.Throws<FormatException>(() => Threads.For(100, i =>
        {
            Interlocked.Increment(ref ran);
            if (i == 7) throw new FormatException("seven");
        }));
        Assert.Equal("seven", e.Message);
        Assert.Equal(100, ran);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(300)]
    public void Does_the_callers_own_part_on_the_calling_thread(int count)
    {
        int ran = 0;
        Thread? on = null;
        Threads.For(count, _ => Interlocked.Increment(ref ran), () => on = Thread.CurrentThread);
        Assert.Same(Thread.CurrentThread, on);
        Assert.Equal(count, ran);
        Assert.Throws<FormatException>(() => Threads.For(count, _ => Interlocked.Increment(ref ran), () => throw new FormatException()));
        Assert.Equal(2 * count, ran);
    }
}
