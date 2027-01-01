using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class TranslationTests
{
    static TranslationTests() => TranslationPatch.Apply(new Harmony("mikefix-tests-translations"));

    static readonly MethodInfo load = AccessTools.Method(typeof(TranslationService), "LoadEntries");

    static TranslationService Service(params (string Key, string Value)[] entries)
    {
        var service = new TranslationService("en", DispatchProxy.Create<ILogger, HandbookMatchingTests.NullApi>());
        Add(service, entries);
        AccessTools.Field(typeof(TranslationService), "loaded").SetValue(service, true);
        return service;
    }

    static void Add(TranslationService service, params (string Key, string Value)[] entries)
    {
        load.Invoke(service, [AccessTools.Field(typeof(TranslationService), "buckets").GetValue(service), entries.ToDictionary(e => e.Key, e => e.Value), "game"]);
    }

    /// <summary>What the game itself answers, next to what it answers with the index.</summary>
    static void AssertSame(TranslationService service, params string[] keys)
    {
        foreach (var key in keys)
        {
            string?[] Ask() => [service.GetMatchingIfExists(key, "x"), service.GetMatching(key, "x"), service.Get(key, "x"),
                service.HasTranslation(key).ToString(), service.HasTranslation(key, true, false).ToString(), service.HasTranslation(key, false).ToString()];
            try
            {
                MF.Config.SpeedUpTranslations = false;
                var game = Ask();
                MF.Config.SpeedUpTranslations = true;
                Assert.Equal(game, Ask());
            }
            finally { MF.Config.SpeedUpTranslations = true; }
        }
    }

    [Fact]
    public void The_first_listed_wildcard_wins_not_the_longest()
    {
        var service = Service(("item-ingot-*", "Ingot"), ("item-ingot-copper*", "Copper {0}"), ("item-*", "Item"));

        Assert.Equal("Ingot", service.GetMatchingIfExists("item-ingot-copper"));
        AssertSame(service, "item-ingot-copper", "game:item-ingot-copper", "item-ingot", "item-", "item", "other:item-ingot-copper", "");
    }

    [Fact]
    public void Exact_entries_win_over_wildcards_and_wildcards_over_patterns()
    {
        var service = Service(("a-*-c", "pattern"), ("a-*", "wildcard"), ("a-b-c", "exact"), ("z-*-c", "only pattern"));

        AssertSame(service, "a-b-c", "a-x-c", "a-x", "z-x-c", "z-x", "z-c", "z--c");
        Assert.Equal("only pattern", service.GetMatchingIfExists("z-x-c"));
    }

    [Fact]
    public void The_first_listed_pattern_wins_however_long_its_beginning_is()
    {
        var service = Service(("a-b-*-c", "first"), ("a-*-c", "second"), ("q-*-c", "third"), ("q-b-*-c", "fourth"));

        Assert.Equal("first", service.GetMatchingIfExists("a-b-x-c"));
        Assert.Equal("third", service.GetMatchingIfExists("q-b-x-c"));
        AssertSame(service, "a-b-x-c", "a-x-c", "q-b-x-c");
    }

    [Fact]
    public void Keys_with_regex_characters_behave_as_they_do_in_the_game()
    {
        var service = Service(("ab?c-*-x", "a question mark"), ("^ab?c-.*-x$", "optional b"), ("^a.c-.*-y$", "any middle"), ("^one|two-.*-z$", "either"), ("^(p|q)-.*-w$", "group"),
            ("^n+-.*-v$", "many"), ("*-end", "suffix"), ("^d{2}-.*-u$", "twice"), ("other:*-mid-*", "domain"), ("^Case-.$", "exactly this case"), ("any-Case-*", "any case"), ("^item-.*x$", "of an item"));

        AssertSame(service, "ac-1-x", "abc-1-x", "ab?c-1-x", "abc-1-y", "axc-1-y", "one", "game:one", "two-1-z", "p-1-w", "q-1-w", "n-1-v", "nnn-1-v",
            "front-end", "dd-1-u", "d{2}-1-u", "other:a-mid-b", "a-mid-b",
            "Case-1", "case-1", "ANY-case-1", "any-Case-", "item-ax", "other:item-ax", "item-a");
    }

    [Fact]
    public void An_empty_translation_counts_as_found()
    {
        var service = Service(("quiet-*", ""), ("quiet-pattern-*-x", "loud"));

        AssertSame(service, "quiet-1", "quiet-pattern-1-x");
    }

    [Fact]
    public void Entries_added_later_are_found()
    {
        var service = Service(("a-*", "A"));
        Assert.Null(service.GetMatchingIfExists("b-1"));

        Add(service, ("b-*", "B"), ("c-*-c", "C"));

        Assert.Equal("B", service.GetMatchingIfExists("b-1"));
        AssertSame(service, "a-1", "b-1", "c-1-c");
    }

    /// <summary>Another mod's file for the same language, or one of a resource pack.</summary>
    [Fact]
    public void An_entry_that_takes_the_place_of_another_counts_at_once()
    {
        var service = Service(("a-*", "old"), ("^b-.$", "old"));
        Assert.Equal("old", service.GetMatchingIfExists("a-1"));
        Assert.Equal("old", service.GetMatchingIfExists("b-1"));

        Add(service, ("a-*", "new"), ("^b-.$", "new"));

        Assert.Equal("new", service.GetMatchingIfExists("a-1"));
        AssertSame(service, "a-1", "b-1");
    }

    [Fact]
    public void Random_keys_get_the_same_answer_as_from_the_game()
    {
        var random = new Random(4);
        string Word() => new[] { "a", "b", "ab", "ba", "aab", "-", "a-b", "B", "item-", "block-" }[random.Next(10)];
        string Key(bool stars) => string.Concat(Enumerable.Range(0, random.Next(1, 6)).Select(_ => stars && random.Next(3) == 0 ? "*" : Word()));
        var service = Service(Enumerable.Range(0, 120).Select(_ => Key(true)).Distinct().Select((k, i) => (i % 4 == 0 ? "^" + k.Replace("*", ".*") + "$" : k, "text " + i)).ToArray());

        AssertSame(service, Enumerable.Range(0, 1500).Select(_ => Key(false)).ToArray());
    }

    public class Log : HandbookMatchingTests.NullApi
    {
        public readonly List<string> Lines = [];
        protected override object? Invoke(MethodInfo? m, object?[]? args)
        {
            if (m!.Name == nameof(ILogger.VerboseDebug)) Lines.Add((string)args![0]!);
            return base.Invoke(m, args);
        }
    }

    [Fact]
    public void A_missing_translation_is_logged_once_and_like_the_game_does()
    {
        List<string> Lines(bool index)
        {
            MF.Config.SpeedUpTranslations = index;
            var log = DispatchProxy.Create<ILogger, Log>();
            var service = new TranslationService("en", log);
            Add(service, ("a-*", "A"));
            AccessTools.Field(typeof(TranslationService), "loaded").SetValue(service, true);
            foreach (var key in new[] { "a-1", "b-1", "b-1", "other:b-{0}", "blockdesc-b", "game:b-1" }) service.HasTranslation(key);
            service.HasTranslation("c-1", true, false);
            return ((Log)(object)log).Lines;
        }
        try
        {
            var game = Lines(false);
            Assert.Equal(2, game.Count);
            Assert.Equal(game, Lines(true));
        }
        finally { MF.Config.SpeedUpTranslations = true; }
    }
}
