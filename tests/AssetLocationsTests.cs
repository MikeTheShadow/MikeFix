using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.Client.NoObf;
using Xunit;

namespace MikeFix.Tests;

public class AssetLocationsTests
{
    [Theory]
    [InlineData("stone", null, "stone")]
    [InlineData("Stone", null, "stone")]
    [InlineData("game:stone", "game", "stone")]
    [InlineData("Game:Block/Basic/Cube", "game", "block/basic/cube")]
    [InlineData("foodshelves:jar-normal", "foodshelves", "jar-normal")]
    [InlineData("*:*", "*", "*")]
    [InlineData("", null, "")]
    [InlineData(":path", "", "path")]
    [InlineData("dom:", "dom", "")]
    public void Resolves_domain_and_path_like_the_game(string input, string? expectedDomain, string expectedPath)
    {
        Assert.False(AssetLocationPatch.ResolvePrefix(input, out var domain, out var path));
        Assert.Equal(expectedDomain, domain);
        Assert.Equal(expectedPath, path);
        if (domain != null) Assert.Same(string.Intern(domain), domain);
    }

    [Fact]
    public void Detects_lowercase_ascii_accurately()
    {
        Assert.True(AssetLocationPatch.IsLowerAscii("game:block/rock-granite-01_a*"));
        Assert.False(AssetLocationPatch.IsLowerAscii("game:Block/rock"));
        Assert.False(AssetLocationPatch.IsLowerAscii("game:café"));
    }

    [Fact]
    public void InternSmall_returns_interned_strings()
    {
        for (int i = 0; i < 1000; i++)
        {
            string s = "mikefix-small-" + (i % 100);
            Assert.Same(string.Intern(s), AssetLocationPatch.InternSmall(s));
        }
    }
}

public class BlockSearchTests
{
    static List<Block> SampleBlocks()
    {
        string[] domains = ["game", "foodshelves", "morepiles"];
        string[] paths =
        [
            "air", "rock-granite", "rock-basalt", "rock-claystone",
            "ore-copper-granite", "ore-copper-basalt", "ore-iron-granite",
            "soil-low-none", "soil-medium-none", "plank-oak", "plank-pine",
            "shelf-oak-north", "shelf-oak-south", "jar-normal"
        ];
        var list = new List<Block>();
        int id = 0;
        foreach (var d in domains)
        {
            foreach (var p in paths)
            {
                list.Add(new Block
                {
                    BlockId = id,
                    Code = new AssetLocation(d, p),
                    IsMissing = id % 17 == 0
                });
                id++;
            }
        }
        return list;
    }

    [Theory]
    [InlineData("game:rock-granite")]
    [InlineData("game:rock-*")]
    [InlineData("game:ore-*-granite")]
    [InlineData("*:rock-*")]
    [InlineData("*:*granite*")]
    [InlineData("foodshelves:shelf-*")]
    [InlineData("game:@rock-(granite|basalt)")]
    [InlineData("game:nonexistent")]
    [InlineData("unknownmod:*")]
    [InlineData("*:air")]
    public void Matches_vanilla_wildcard_search_in_exact_id_order(string pattern)
    {
        var blocks = SampleBlocks();
        var byCode = blocks.Where(b => !b.IsMissing).ToDictionary(b => b.Code);
        var index = new CollectiblePrefixIndex<Block>(blocks);
        var wildcard = new AssetLocation(pattern);

        var expected = blocks.Where(b => !b.IsMissing && b.WildCardMatch(wildcard)).ToArray();
        var actual = index.Search(wildcard, byCode);

        Assert.Equal(expected.Length, actual.Length);
        for (int i = 0; i < expected.Length; i++) Assert.Same(expected[i], actual[i]);
    }

    // The game's rules for blocks are not those for items: here a star as the mod is no wildcard, and matches nothing.
    public static TheoryData<string, string> Searches()
    {
        var data = new TheoryData<string, string>();
        foreach (var domain in new[] { "game", "foodshelves", "unknownmod", "*", "ga*", "Game", "" })
        {
            foreach (var path in new[] { "rock-granite", "rock-*", "ore-*-granite", "*", "**", "*granite*", "*-granite", "r*k-*", "ro*ock-granite", "Rock-*", "ROCK-GRANITE", "@rock-(granite|basalt)", "@Rock-.*", "@.*", "@rock-granite|ore-.*",
                "^rock-*", "rock-granite*", "rock.granite*", "nonexistent", "air", "" }) data.Add(domain, path);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Searches))]
    public void Finds_the_same_blocks_as_the_game(string domain, string path)
    {
        var blocks = SampleBlocks().ToArray();
        var wildcard = new AssetLocation(domain, path);
        // With its codes, as the game has them: whole names are looked up there.
        var game = (ClientMain)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        System.GC.SuppressFinalize(game);
        game.BlocksByCode = blocks.Where(b => !b.IsMissing).ToDictionary(b => b.Code);
        var list = new BlockList(game, blocks);
        var expected = list.Search(wildcard);

        Block[] actual = null!;
        if (BlockSearchPatch.SearchBlocksPrefix(list, wildcard, ref actual)) return; // left to the game

        Assert.Equal(expected.Select(b => b.Code.ToString()), actual.Select(b => b.Code.ToString()));
    }

    [Theory]
    [MemberData(nameof(Searches))]
    public void Finds_the_same_items_as_the_game(string domain, string path)
    {
        var items = SampleBlocks().Select(b => new Item { ItemId = b.Id, Code = b.Code, IsMissing = b.IsMissing }).ToList();
        var wildcard = new AssetLocation(domain, path);
        var game = (ClientMain)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        System.GC.SuppressFinalize(game);
        game.Items = items;
        game.ItemsByCode = items.Where(i => !i.IsMissing).ToDictionary(i => i.Code);
        var expected = game.SearchItems(wildcard);

        object?[] arguments = [game, wildcard, null];
        if ((bool)HarmonyLib.AccessTools.Method(typeof(BlockSearchPatch), "SearchItemsPrefix").Invoke(null, arguments)!) return; // left to the game

        Assert.Equal(expected.Select(i => i.Code.ToString()), ((Item[])arguments[2]!).Select(i => i.Code.ToString()));
    }
}
