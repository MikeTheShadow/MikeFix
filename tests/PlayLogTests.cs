using System.Globalization;
using PlayLog;
using Xunit;

namespace MikeFix.Tests;

/// <summary>For the test mod in tools/play-log.</summary>
public class PlayLogTests
{
    [Fact]
    public void Times_are_summed_up_and_start_again()
    {
        var times = new Times();
        for (int i = 0; i < 198; i++) times.Add(10);
        times.Add(60);
        times.Add(200);
        var (perSecond, low, worst, over50, over100) = times.Take();
        Assert.Equal(200 * 1000 / 2240.0, perSecond, 6);
        Assert.Equal(2 * 1000 / 260.0, low, 6);
        Assert.Equal((200, 2, 1), (worst, over50, over100));
        Assert.Equal(default, times.Take());
    }

    /// <summary>German Windows writes 1,5, which would be two cells.</summary>
    [Fact]
    public void Lines_are_the_same_in_every_language()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("12:00:00,1.5,7,a; b c", Text.Line("12:00:00", 1.499999, 7, "a, b\nc"));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData(@"No file C:\Users\Alice\a.json", @"C:\Users\Alice", @"No file ~\a.json")]
    [InlineData("No file c:/users/alice/a.json", @"C:\Users\Alice", "No file ~/a.json")]
    [InlineData("No file", "", "No file")]
    public void The_players_folder_is_left_out(string text, string home, string expected) => Assert.Equal(expected, Text.WithoutHome(text, home));
}
