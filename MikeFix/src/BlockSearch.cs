using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.Common;

namespace MikeFix;

/// <summary>
/// Replaces O(N) linear scans in <see cref="BlockList.Search"/> and <see cref="GameMain.SearchItems"/> with
/// an O(1) dictionary lookup for exact codes and a sorted-prefix binary search for wildcards, returning results
/// in the exact same ID order as the game.
/// </summary>
internal sealed class CollectiblePrefixIndex<T> where T : CollectibleObject
{
    readonly record struct Entry(string Path, int Id, T Obj);

    readonly Dictionary<string, Entry[]> byDomain = new(StringComparer.Ordinal);
    readonly Entry[] all;
    /// <summary>What was indexed under each number, null where nothing was.</summary>
    readonly T?[] indexed;
    public int Count => indexed.Length;

    public CollectiblePrefixIndex(IList<T> list)
    {
        indexed = new T?[list.Count];
        var allList = new List<Entry>(list.Count);
        var perDomain = new Dictionary<string, List<Entry>>(StringComparer.Ordinal);
        for (int i = 0; i < list.Count; i++)
        {
            var obj = list[i];
            if (!Counts(obj, i)) continue;
            indexed[i] = obj;
            var entry = new Entry(obj.Code.Path, i, obj);
            allList.Add(entry);
            string domain = obj.Code.Domain;
            if (!perDomain.TryGetValue(domain, out var bucket)) perDomain[domain] = bucket = [];
            bucket.Add(entry);
        }
        allList.Sort(CompareEntry);
        all = allList.ToArray();
        foreach (var (domain, bucket) in perDomain)
        {
            bucket.Sort(CompareEntry);
            byDomain[domain] = bucket.ToArray();
        }
    }

    static bool Counts(T? obj, int id) => obj?.Code?.Path != null && !obj.IsMissing && obj.Id == id;

    /// <summary>
    /// Whether the list still holds the same things in the same places. The game gives blocks and items other numbers after mods may
    /// have searched already, and a mod can replace one at any time. An old answer could then generate other land than the game's.
    /// </summary>
    public bool IsUpToDate(ReadOnlySpan<T> list)
    {
        if (list.Length != indexed.Length) return false;
        for (int i = 0; i < list.Length; i++)
        {
            if (!ReferenceEquals(list[i], indexed[i]) && (indexed[i] != null || Counts(list[i], i))) return false;
        }
        return true;
    }

    static int CompareEntry(Entry a, Entry b)
    {
        int c = string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        return c != 0 ? c : a.Id.CompareTo(b.Id);
    }

    public T[] Search(AssetLocation wildcard, IDictionary<AssetLocation, T>? byCode)
    {
        if (wildcard == null || wildcard.Path.Length == 0) return [];
        string path = wildcard.Path;
        bool isRegex = path[0] == '@';
        int star = isRegex ? -1 : path.IndexOf('*');
        bool anyDomain = wildcard.Domain == "*";

        // Exact match (no wildcard and not regex and specific domain)
        if (!isRegex && star < 0 && !anyDomain && byCode != null)
        {
            if (byCode.TryGetValue(wildcard, out var exact) && exact != null && !exact.IsMissing && exact.Id >= 0 && exact.Id < Count)
                return [exact];
            return [];
        }

        Entry[] pool;
        if (anyDomain) pool = all;
        else if (!byDomain.TryGetValue(wildcard.Domain, out pool!)) return [];

        int start = 0, end = pool.Length;
        if (!isRegex && star > 0)
        {
            // Narrow to entries whose path starts with the literal prefix before the first '*'.
            ReadOnlySpan<char> prefix = path.AsSpan(0, star);
            start = LowerBound(pool, prefix);
            end = UpperBoundPrefix(pool, start, prefix);
        }
        else if (!isRegex && star < 0)
        {
            // Exact path with "*" domain.
            ReadOnlySpan<char> exactPath = path.AsSpan();
            start = LowerBound(pool, exactPath);
            var matches = new List<Entry>();
            for (int i = start; i < pool.Length && pool[i].Path.Equals(path, StringComparison.OrdinalIgnoreCase); i++)
                matches.Add(pool[i]);
            return SortById(matches);
        }

        var found = new List<Entry>();
        bool prefixOnly = !isRegex && star == path.Length - 1;
        if (prefixOnly)
        {
            for (int i = start; i < end; i++) found.Add(pool[i]);
        }
        else
        {
            for (int i = start; i < end; i++)
            {
                if (WildcardUtil.Match(path, pool[i].Path)) found.Add(pool[i]);
            }
        }
        return SortById(found);
    }

    static T[] SortById(List<Entry> found)
    {
        if (found.Count == 0) return [];
        if (found.Count == 1) return [found[0].Obj];
        found.Sort((a, b) => a.Id.CompareTo(b.Id));
        var result = new T[found.Count];
        for (int i = 0; i < found.Count; i++) result[i] = found[i].Obj;
        return result;
    }

    static int LowerBound(Entry[] pool, ReadOnlySpan<char> prefix)
    {
        int lo = 0, hi = pool.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (pool[mid].Path.AsSpan().CompareTo(prefix, StringComparison.OrdinalIgnoreCase) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    static int UpperBoundPrefix(Entry[] pool, int start, ReadOnlySpan<char> prefix)
    {
        int lo = start, hi = pool.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var p = pool[mid].Path.AsSpan();
            bool starts = p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            if (starts || p.CompareTo(prefix, StringComparison.OrdinalIgnoreCase) < 0) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}

internal static class BlockSearchPatch
{
    static readonly ConditionalWeakTable<BlockList, CollectiblePrefixIndex<Block>> blockIndexes = new();
    static readonly ConditionalWeakTable<GameMain, CollectiblePrefixIndex<Item>> itemIndexes = new();
    static readonly AccessTools.FieldRef<BlockList, GameMain> gameOf = AccessTools.FieldRefAccess<BlockList, GameMain>("game");

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(BlockList), nameof(BlockList.Search), [typeof(AssetLocation)]),
            prefix: new HarmonyMethod(typeof(BlockSearchPatch), nameof(SearchBlocksPrefix)));
        harmony.Patch(AccessTools.Method(typeof(GameMain), nameof(GameMain.SearchItems), [typeof(AssetLocation)]),
            prefix: new HarmonyMethod(typeof(BlockSearchPatch), nameof(SearchItemsPrefix)));
    }

    internal static bool SearchBlocksPrefix(BlockList __instance, AssetLocation wildcard, ref Block[] __result)
    {
        if (!MF.Config.SpeedUpBlockSearch || wildcard?.Path == null) return true;
        var game = gameOf(__instance);
        var byCode = game?.BlocksByCode;
        bool isRegex = wildcard.Path.Length > 0 && wildcard.Path[0] == '@';
        int star = isRegex ? -1 : wildcard.Path.IndexOf('*');
        // For blocks, unlike for items, the game takes a star as the mod literally. It doesn't mind the case, which the lookups below do.
        if (wildcard.Domain == "*" || HasOtherThanLowerAscii(wildcard.Path)) return true;
        // Exact match doesn't even need the sorted index!
        if (wildcard.Path.Length > 0 && !isRegex && star < 0 && byCode != null)
        {
            if (byCode.TryGetValue(wildcard, out var exact) && exact != null && !exact.IsMissing && exact.Id >= 0 && exact.Id < __instance.Count && __instance.BlocksFast[exact.Id] == exact)
                __result = [exact];
            else
                __result = [];
            return false;
        }
        // In this order, as the game first makes room and then counts.
        int count = __instance.Count;
        var blocks = __instance.BlocksFast;
        CollectiblePrefixIndex<Block>? index;
        lock (blockIndexes) blockIndexes.TryGetValue(__instance, out index);
        if (index?.IsUpToDate(blocks.AsSpan(0, count)) != true)
        {
            index = new CollectiblePrefixIndex<Block>(new ArraySegment<Block>(blocks, 0, count));
            lock (blockIndexes) blockIndexes.AddOrUpdate(__instance, index);
        }
        __result = index.Search(wildcard, byCode);
        return false;
    }

    static bool HasOtherThanLowerAscii(string path) => path.AsSpan().ContainsAnyInRange('A', 'Z') || path.AsSpan().ContainsAnyExceptInRange('\0', '\u007f');

    static bool SearchItemsPrefix(GameMain __instance, AssetLocation wildcard, ref Item[] __result)
    {
        if (!MF.Config.SpeedUpBlockSearch || wildcard?.Path == null || __instance.Items == null) return true;
        var byCode = __instance.ItemsByCode;
        if (wildcard.Path.Length > 0 && wildcard.Path[0] != '@' && wildcard.Path.IndexOf('*') < 0 && wildcard.Domain != "*" && byCode != null)
        {
            if (byCode.TryGetValue(wildcard, out var exact) && exact != null && !exact.IsMissing && exact.Id >= 0 && exact.Id < __instance.Items.Count && __instance.Items[exact.Id] == exact)
                __result = [exact];
            else if (HasOtherThanLowerAscii(wildcard.Path))
                return true; // the game doesn't mind the case here
            else
                __result = [];
            return false;
        }
        if (__instance.Items is not List<Item> items) return true;
        CollectiblePrefixIndex<Item>? index;
        lock (itemIndexes) itemIndexes.TryGetValue(__instance, out index);
        if (index?.IsUpToDate(CollectionsMarshal.AsSpan(items)) != true)
        {
            index = new CollectiblePrefixIndex<Item>(items);
            lock (itemIndexes) itemIndexes.AddOrUpdate(__instance, index);
        }
        __result = index.Search(wildcard, byCode);
        return false;
    }
}
