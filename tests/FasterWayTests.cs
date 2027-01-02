using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace MikeFix.Tests;

public class FasterWayTests
{
    static List<double> Times(double usual, params double[] odd) => Enumerable.Repeat(usual, 8 - odd.Length).Concat(odd).ToList();

    [Fact]
    public void The_faster_way_is_kept()
    {
        Assert.True(FasterWay.Decide(false, Times(2.3), Times(1.5)));
        Assert.True(FasterWay.Decide(true, Times(2.3), Times(1.5)));
        Assert.False(FasterWay.Decide(true, Times(0.86), Times(0.88)));
        Assert.False(FasterWay.Decide(false, Times(0.86), Times(0.88)));
    }

    [Fact]
    public void A_small_difference_changes_nothing()
    {
        Assert.False(FasterWay.Decide(false, Times(1.00), Times(0.98)));
        Assert.True(FasterWay.Decide(true, Times(1.00), Times(0.98)));
    }

    [Fact]
    public void Single_slow_frames_do_not_count() => Assert.True(FasterWay.Decide(false, Times(2.3), Times(1.5, 40, 50, 60)));

    [Fact]
    public void Without_a_clock_the_game_draws_as_always()
    {
        Assert.False(FasterWay.Decide(true, Times(0), Times(0)));
        Assert.False(FasterWay.Decide(true, [], []));
    }

    [Fact]
    public void A_steady_answer_is_asked_for_less_often()
    {
        long pause = 4000;
        for (int i = 0; i < 5; i++) pause = FasterWay.NextPause(pause, true);
        Assert.Equal(32000, pause);
        Assert.Equal(4000, FasterWay.NextPause(pause, false));
    }
}
