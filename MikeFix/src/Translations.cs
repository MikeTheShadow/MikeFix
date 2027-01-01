using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Util;

namespace MikeFix;

/// <summary>
/// Finds the wildcard translation for a key without trying every one of them: only those that begin with the same plain text.
/// As in the game, the entry listed first wins, and those with a * come before regular expressions.
/// </summary>
internal sealed class WildcardIndex
{
    readonly Dictionary<string, string> wildcards;
    readonly Dictionary<string, KeyValuePair<Regex, string>> patterns;
    readonly Beginnings byWildcard, byPattern;

    public WildcardIndex(TranslationEntriesBucket bucket)
    {
        (wildcards, patterns) = (bucket.wildcardCache, bucket.regexCache);
        byWildcard = new([.. wildcards.Keys], key => key.StartsWith('@') ? "" : key[..Math.Max(0, key.IndexOf('*'))]);
        byPattern = new([.. patterns.Keys], key => PlainBeginning(key[1..]));
    }

    /// <summary>False once the game has loaded other translations or added some.</summary>
    public bool IsFor(TranslationEntriesBucket bucket) =>
        ReferenceEquals(wildcards, bucket.wildcardCache) && ReferenceEquals(patterns, bucket.regexCache) && byWildcard.Count == wildcards.Count && byPattern.Count == patterns.Count;

    public bool TryFind(string key, out string value)
    {
        // The text itself is not kept here: another mod's translation can take the place of one.
        if (byWildcard.First(key, one => WildcardUtil.Match(one, key)) is { } wildcard) return wildcards.TryGetValue(wildcard, out value!);
        value = "";
        if (byPattern.First(key, one => patterns.TryGetValue(one, out var pattern) && pattern.Key.IsMatch(key)) is not { } first) return false;
        value = patterns[first].Value;
        return true;
    }

    /// <summary>Entries by the plain text that everything they match begins with. The game doesn't tell upper from lower case there.</summary>
    sealed class Beginnings
    {
        readonly string[] entries;
        readonly Dictionary<string, List<int>> places = new(StringComparer.OrdinalIgnoreCase);
        readonly int[] lengths;

        public int Count => entries.Length;

        public Beginnings(string[] entries, System.Func<string, string> beginningOf)
        {
            this.entries = entries;
            for (int i = 0; i < entries.Length; i++)
            {
                string beginning = beginningOf(entries[i]);
                if (!places.TryGetValue(beginning, out var same)) places[beginning] = same = [];
                same.Add(i);
            }
            lengths = [.. places.Keys.Select(k => k.Length).Distinct().Order()];
        }

        public string? First(string key, Predicate<string> matches)
        {
            int first = int.MaxValue;
            var beginnings = places.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (int length in lengths)
            {
                if (length > key.Length) break;
                if (!beginnings.TryGetValue(key.AsSpan(0, length), out var same)) continue;
                foreach (int place in same)
                {
                    if (place >= first) break;
                    if (matches(entries[place])) { first = place; break; }
                }
            }
            return first == int.MaxValue ? null : entries[first];
        }
    }

    /// <summary>
    /// The text every match must start with. Anything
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
/// of them one by one for every lookup, which is most of the time the handbook takes to load.
/// </summary>
internal static class TranslationPatch
{
    static readonly ConditionalWeakTable<TranslationEntriesBucket, WildcardIndex> indexes = new();
    static readonly System.Func<TranslationService, Dictionary<string, TranslationEntriesBucket>, string, TranslationEntriesBucket> bucketOf =
        AccessTools.MethodDelegate<System.Func<TranslationService, Dictionary<string, TranslationEntriesBucket>, string, TranslationEntriesBucket>>(AccessTools.Method(typeof(TranslationService), "getBucketForKey"));

    public static void Apply(Harmony harmony)
    {
        var find = AccessTools.Method(typeof(TranslationService), nameof(TranslationService.GetMatchingIfExists), [typeof(string), typeof(object[])])
            ?? throw new MissingMethodException("TranslationService.GetMatchingIfExists");
        var has = AccessTools.Method(typeof(TranslationService), nameof(TranslationService.HasTranslation), [typeof(string), typeof(bool), typeof(bool)])
            ?? throw new MissingMethodException("TranslationService.HasTranslation");
        harmony.Patch(find, prefix: new HarmonyMethod(typeof(TranslationPatch), nameof(FindPrefix)));
        harmony.Patch(has, prefix: new HarmonyMethod(typeof(TranslationPatch), nameof(HasPrefix)));
    }

    static WildcardIndex IndexFor(TranslationEntriesBucket bucket)
    {
        if (indexes.TryGetValue(bucket, out var index) && index.IsFor(bucket)) return index;
        index = new WildcardIndex(bucket);
        indexes.AddOrUpdate(bucket, index);
        return index;
    }

    static string WithDomain(string key) => key.Contains(':') ? key : "game:" + key;

    static bool FindPrefix(TranslationService __instance, string key, object[] args, bool ___loaded, Dictionary<string, TranslationEntriesBucket> ___buckets, ref string? __result)
    {
        if (!MF.Config.SpeedUpTranslations || !___loaded || key == null) return true;
        var bucket = bucketOf(__instance, ___buckets, key);
        key = WithDomain(key);
        if (bucket.entryCache.ContainsKey(key)) return true;
        __result = IndexFor(bucket).TryFind(key, out var value) ? __instance.Format(value, args) : null;
        return false;
    }

    static bool HasPrefix(TranslationService __instance, string key, bool findWildcarded, bool logErrors, bool ___loaded, Dictionary<string, TranslationEntriesBucket> ___buckets,
        HashSet<string> ___notFound, ILogger ___logger, ref bool __result)
    {
        if (!MF.Config.SpeedUpTranslations || !findWildcarded || !___loaded || key == null) return true;
        var bucket = bucketOf(__instance, ___buckets, key);
        key = WithDomain(key);
        if (bucket.entryCache.ContainsKey(key)) return true;
        __result = IndexFor(bucket).TryFind(key, out _);
        // Logged once, as in the game. Its own code would first try every entry again.
        if (!__result && logErrors && !key.Contains("desc-") && ___notFound.Add(key)) ___logger.VerboseDebug("Lang key not found: " + key.Replace("{", "{{").Replace("}", "}}"));
        return false;
    }
}
