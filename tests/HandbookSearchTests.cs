using System.Linq;
using HarmonyLib;
using Vintagestory.API.Client;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class HandbookSearchTests
{
    static HandbookSearchTests() => HandbookSearch.Apply(new Harmony("mikefix-tests-search"));

    static readonly string[] texts = ["", "a", "Iron ingot", "two\nlines\r\n", " ()  \t", "Compôte", "e\u0301", "\U0001F525 fire", "\uD83D", "()"];

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("()")]
    [InlineData("iron ingot")]
    [InlineData("o")]
    public void CountsLikeTheGame(string search)
    {
        foreach (bool strict in new[] { false, true })
        {
            var regex = GuiDialog.RegexFromSearchText(search, strict);
            Assert.Equal(texts.Select(t => regex.Matches(t).Count), texts.Select(t => GuiDialog.CountMatches(t, regex)));
        }
    }

    [Fact]
    public void AnEmptySearchIsNotCounted()
    {
        bool before = MF.Config.SpeedUpHandbookSearch;
        try
        {
            var regex = new CountingRegex();
            MF.Config.SpeedUpHandbookSearch = true;
            Assert.Equal(4, GuiDialog.CountMatches("abc", regex));
            MF.Config.SpeedUpHandbookSearch = false;
            Assert.Equal(1, GuiDialog.CountMatches("abc", regex));
        }
        finally { MF.Config.SpeedUpHandbookSearch = before; }
    }

    /// <summary>Looks like an empty search but only matches once, to tell the two ways apart.</summary>
    sealed class CountingRegex() : System.Text.RegularExpressions.Regex("abc")
    {
        public override string ToString() => "()";
    }
}
