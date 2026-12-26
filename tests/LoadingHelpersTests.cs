using System;
using System.Linq;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

public class LoadingHelpersTests
{
    static Block[] Blocks()
    {
        var random = new Random(3);
        string[] words = ["log", "plank", "oak", "ore", "granite", "slab", "-", "stairs", "up", "a"];
        return Enumerable.Range(0, 3000).Select(i => new Block
        {
            Code = new AssetLocation("game", string.Join("-", Enumerable.Range(0, random.Next(1, 5)).Select(_ => words[random.Next(words.Length)])) + i % 7),
            IsMissing = i % 97 == 0
        }).ToArray();
    }

    [Theory]
    [InlineData("")]
    [InlineData("log")]
    [InlineData("log-oak")]
    [InlineData("-")]
    [InlineData("a")]
    [InlineData("3")]
    [InlineData("stairs-up-ore")]
    [InlineData("nothing")]
    [InlineData("Log")]
    [InlineData("a\nb")]
    public void Finds_the_collectibles_the_game_finds_in_the_same_order(string part)
    {
        var blocks = Blocks();
        var game = blocks.Where(b => !b.IsMissing).Where(b => b.Code?.Path != null && b.Code.Path.Contains(part)).Cast<CollectibleObject>().ToList();
        var ours = new CodeSearch(blocks).Containing(part);
        Assert.Equal(game.Count, ours.Count);
        for (int i = 0; i < game.Count; i++) Assert.Same(game[i], ours[i]);
    }

    [Fact]
    public void Deduplicated_strings_are_the_interned_ones()
    {
        var random = new Random(9);
        for (int i = 0; i < 50000; i++)
        {
            string text = "mikefix-test-" + random.Next(9000);
            string? result = null;
            Assert.False(LoadingHelpersPatch.DeDuplicatePrefix(text, ref result));
            Assert.Same(string.Intern(text), result);
        }
    }

    [Theory]
    [InlineData("a-{wood}-b", "wood", "oak")]
    [InlineData("{wood}{wood}", "wood", "oak")]
    [InlineData("{metal|wood}-x", "wood", "oak")]
    [InlineData("{wood|metal}-x", "wood", "oak")]
    [InlineData("{a|wood|b}", "wood", "oak")]
    [InlineData("{awood}", "wood", "oak")]
    [InlineData("{{wood}}", "wood", "oak")]
    [InlineData("{wood", "wood", "oak")]
    [InlineData("wood}", "wood", "oak")]
    [InlineData("{x{wood}", "wood", "oak")]
    [InlineData("", "wood", "oak")]
    [InlineData("{wood}", "wood", "")]
    [InlineData("{Wood}", "wood", "oak")]
    public void Fills_placeholders_like_the_game(string text, string name, string value)
    {
        Assert.True(Placeholders.TryFill(text, name, value, out var ours));
        Assert.Equal(RegistryObject.FillPlaceHolder(text, name, value), ours);
    }

    [Theory]
    [InlineData("wo.d", "oak")]
    [InlineData("wood", "$1")]
    [InlineData("(wood)", "oak")]
    [InlineData("", "oak")]
    public void Leaves_names_and_values_with_a_regex_meaning_to_the_game(string name, string value) =>
        Assert.False(Placeholders.TryFill("{wood}", name, value, out _));
}
