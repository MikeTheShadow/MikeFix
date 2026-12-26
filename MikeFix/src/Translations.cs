using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace MikeFix;

/// <summary>
/// Finds the wildcard translation for a key without trying every one of them. Entries like "item-ingot-*"
/// are looked up by their beginning; a pattern with a * elsewhere only runs if the key starts with the
/// plain text it starts with. As in the game, the entry listed first wins.
/// </summary>
internal sealed class WildcardIndex
{
    readonly Dictionary<string, string> wildcards;
    readonly Dictionary<string, KeyValuePair<Regex, string>> patterns;
    readonly int wildcardCount, patternCount;

    readonly Dictionary<string, (int Order, string Value)> byBeginning = [];
    readonly Dictionary<string, List<int>> patternsByBeginning = [];
    readonly KeyValuePair<Regex, string>[] ordered;
    readonly int[] lengths, patternLengths;

    public WildcardIndex(Dictionary<string, string> wildcards, Dictionary<string, KeyValuePair<Regex, string>> patterns)
    {
        this.wildcards = wildcards;
        this.patterns = patterns;
        wildcardCount = wildcards.Count;
        patternCount = patterns.Count;

        foreach (var (beginning, value) in wildcards) byBeginning.TryAdd(beginning, (byBeginning.Count, value));
        ordered = patterns.Values.ToArray();
        int i = 0;
        foreach (var pattern in patterns.Keys)
        {
            var beginning = PlainBeginning(pattern);
            if (!patternsByBeginning.TryGetValue(beginning, out var same)) patternsByBeginning[beginning] = same = [];
            same.Add(i++);
        }
        lengths = byBeginning.Keys.Select(k => k.Length).Distinct().Order().ToArray();
        patternLengths = patternsByBeginning.Keys.Select(k => k.Length).Distinct().Order().ToArray();
    }

    /// <summary>False once the game has loaded other translations or added some.</summary>
    public bool IsFor(Dictionary<string, string> currentWildcards, Dictionary<string, KeyValuePair<Regex, string>> currentPatterns) =>
        ReferenceEquals(wildcards, currentWildcards) && ReferenceEquals(patterns, currentPatterns)
        && wildcardCount == currentWildcards.Count && patternCount == currentPatterns.Count;

    public bool TryFind(string key, out string value)
    {
        var best = (Order: int.MaxValue, Value: "");
        var beginnings = byBeginning.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (int length in lengths)
        {
            if (length > key.Length) break;
            if (beginnings.TryGetValue(key.AsSpan(0, length), out var found) && found.Order < best.Order) best = found;
        }
        value = best.Value;
        if (best.Order != int.MaxValue) return true;

        List<int>? candidates = null;
        var patternBeginnings = patternsByBeginning.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (int length in patternLengths)
        {
            if (length > key.Length) break;
            if (patternBeginnings.TryGetValue(key.AsSpan(0, length), out var some)) (candidates ??= []).AddRange(some);
        }
        if (candidates == null) return false;
        candidates.Sort();
        foreach (int i in candidates)
        {
            if (!ordered[i].Key.IsMatch(key)) continue;
            value = ordered[i].Value;
            return true;
        }
        return false;
    }

    /// <summary>
    /// The text every match must start with. The game puts the pattern into a regex as it is, so anything
    /// that means something in a regex ends it.
    /// </summary>
    internal static string PlainBeginning(string pattern)
    {
        if (pattern.Contains('|')) return "";
        int end = pattern.AsSpan().IndexOfAny(@"*\+?{[()^$.");
        if (end < 0) return pattern;
        // These say how often the character before them occurs, which can be not at all.
        if (pattern[end] is '?' or '+' or '{' && end > 0) end--;
        return pattern[..end];
    }
}

/// <summary>
/// The name and description of most blocks and items come from wildcard entries. The game tries thousands
/// of them one by one, twice, for every lookup, which is most of the time the handbook takes to load.
/// </summary>
internal static class TranslationPatch
{
    static readonly ConditionalWeakTable<TranslationService, WildcardIndex> indexes = new();
    static readonly System.Func<TranslationService, string, object[], string> format =
        AccessTools.MethodDelegate<System.Func<TranslationService, string, object[], string>>(AccessTools.Method(typeof(TranslationService), "Format"));

    public static void Apply(Harmony harmony)
    {
        var find = AccessTools.Method(typeof(TranslationService), nameof(TranslationService.GetMatchingIfExists), [typeof(string), typeof(object[])])
            ?? throw new MissingMethodException("TranslationService.GetMatchingIfExists");
        var has = AccessTools.Method(typeof(TranslationService), nameof(TranslationService.HasTranslation), [typeof(string), typeof(bool), typeof(bool)])
            ?? throw new MissingMethodException("TranslationService.HasTranslation");
        harmony.Patch(find, prefix: new HarmonyMethod(typeof(TranslationPatch), nameof(FindPrefix)));
        harmony.Patch(has, prefix: new HarmonyMethod(typeof(TranslationPatch), nameof(HasPrefix)));
    }

    static WildcardIndex IndexFor(TranslationService service, Dictionary<string, string> wildcards, Dictionary<string, KeyValuePair<Regex, string>> patterns)
    {
        if (indexes.TryGetValue(service, out var index) && index.IsFor(wildcards, patterns)) return index;
        index = new WildcardIndex(wildcards, patterns);
        indexes.AddOrUpdate(service, index);
        return index;
    }

    static string WithDomain(string key) => key.Contains(':') ? key : "game:" + key;

    static bool FindPrefix(TranslationService __instance, string key, object[] args, bool ___loaded, Dictionary<string, string> ___entryCache,
        Dictionary<string, string> ___wildcardCache, Dictionary<string, KeyValuePair<Regex, string>> ___regexCache, ref string? __result)
    {
        if (!MF.Config.SpeedUpTranslations || !___loaded || key == null) return true;
        key = WithDomain(key);
        if (___entryCache.ContainsKey(key)) return true;
        __result = IndexFor(__instance, ___wildcardCache, ___regexCache).TryFind(key, out var value) ? format(__instance, value, args) : null;
        return false;
    }

    static bool HasPrefix(TranslationService __instance, string key, bool findWildcarded, bool logErrors, bool ___loaded, Dictionary<string, string> ___entryCache,
        Dictionary<string, string> ___wildcardCache, Dictionary<string, KeyValuePair<Regex, string>> ___regexCache, HashSet<string> ___notFound, ILogger ___logger, ref bool __result)
    {
        if (!MF.Config.SpeedUpTranslations || !findWildcarded || !___loaded || key == null) return true;
        key = WithDomain(key);
        if (___entryCache.ContainsKey(key)) return true;
        __result = IndexFor(__instance, ___wildcardCache, ___regexCache).TryFind(key, out _);
        // Logged once, as in the game. Its own code would first try every entry again.
        if (!__result && logErrors && !key.Contains("desc-") && ___notFound.Add(key)) ___logger.VerboseDebug("Lang key not found: " + key.Replace("{", "{{").Replace("}", "}}"));
        return false;
    }
}
