using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.API.Datastructures;

namespace MikeFix;

internal static class HeapCompactor
{
    static readonly object gate = new();

    public static void Compact(string reason, ILogger log)
    {
        lock (gate)
        {
            var before = GC.GetGCMemoryInfo();
            var sw = Stopwatch.StartNew();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            var after = GC.GetGCMemoryInfo();
            log.Notification("Compacted heap ({0}) in {1} ms: heap {2} -> {3}, committed {4} -> {5}, process {6}",
                reason, sw.ElapsedMilliseconds, Mb(before.HeapSizeBytes), Mb(after.HeapSizeBytes),
                Mb(before.TotalCommittedBytes), Mb(after.TotalCommittedBytes), Mb(Environment.WorkingSet));
        }
        FreedMemory.ReturnInBackground(log);
    }

    /// <summary>
    /// Also frees what only a finalizer still leads to. The first collection keeps all of that, however much it
    /// is, until the finalizers have run. Waits for them, so not for the main thread; outside the lock, so that
    /// one that hangs can't stop the game at the next compaction.
    /// </summary>
    public static void CompactFully(string reason, ILogger log)
    {
        Compact(reason, log);
        GC.WaitForPendingFinalizers();
        Compact(reason + ", after finalizers", log);
    }

    public static string Mb(long bytes) => $"{bytes / (1024 * 1024):N0} MB";
}

internal static class AssetUnloader
{
    public static void Run(ICoreClientAPI capi, ILogger log)
    {
        // The game reads shapes and models while this drops their files, and only the patches of that feature read them again if need be.
        if (!Patches.WillStay(ShapeUnloadingPatch.Name))
        {
            log.Notification("Kept the client assets, because {0} is off", Patches.IsOn(ShapeUnloadingPatch.Name) ? "ScopeGlobalUnpatchAll" : ShapeUnloadingPatch.Name);
            return;
        }
        var categories = new HashSet<string>(MF.Config.ClientAssetCategoriesToUnload ?? []);
        long bytes = 0;
        int count = 0, kept = 0;
        foreach (var asset in capi.Assets.AllAssets.Values.ToArray())
        {
            var data = asset.Data;
            if (data == null) continue;
            var category = asset.Location?.Category?.Code;
            if (category == null || !categories.Contains(category)) continue;
            if (!CanReadAgain(asset))
            {
                kept++;
                continue;
            }
            asset.Data = null;
            bytes += data.Length;
            count++;
        }
        log.Notification("Unloaded {0:N0} client assets ({1}); kept {2:N0} that are patched or have no file", count, HeapCompactor.Mb(bytes), kept);
    }

    /// <summary>
    /// JSON patches only exist in memory, so reading the file again would lose them. Some mods also make whole
    /// assets while loading; those borrow the origin of another one, but have no file.
    /// </summary>
    public static bool CanReadAgain(IAsset asset) => !asset.IsPatched && HasFile(asset);

    public static bool HasFile(IAsset asset) => asset is not Asset { FilePath: null };
}

internal static class LineInfoStripper
{
    static readonly Type? annotationType = typeof(JToken).GetNestedType("LineInfoAnnotation", BindingFlags.NonPublic);

    /// <summary>
    /// The prefix patch stops new line-info records from being created, but JSON parsed before it was
    /// applied, or inside methods the JIT inlined, can still carry them. Remove those from block and item
    /// attributes, which hold most of the game's JSON.
    /// </summary>
    public static void StripCollectibles(ICoreAPI api, ILogger log)
    {
        if (annotationType == null) return;
        var seen = new HashSet<JToken>(ReferenceEqualityComparer.Instance);
        long removed = 0;
        foreach (var coll in api.World.Collectibles)
        {
            var root = coll?.Attributes?.Token;
            if (root == null || !seen.Add(root)) continue;
            removed += Strip(root);
        }
        log.Notification("[{0}] Removed {1:N0} leftover JSON line-info records from block/item attributes", api.Side, removed);
    }

    static long Strip(JToken root)
    {
        long n = 0;
        var stack = new Stack<JToken>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var t = stack.Pop();
            if (t.Annotation(annotationType!) != null)
            {
                t.RemoveAnnotations(annotationType!);
                n++;
            }
            if (t is JContainer c)
            {
                foreach (var child in c.Children()) stack.Push(child);
            }
        }
        return n;
    }
}

/// <summary>
/// Many block/item variants carry byte-for-byte identical attribute JSON (each variant got its own
/// deep copy at load time). Point every collectible at one shared JsonObject per distinct content.
/// </summary>
internal static class AttributeSharing
{
    public static void Run(ICoreAPI api, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var pool = new JsonPool();
        int total = Share(api.World.Collectibles, pool);
        log.Notification("[{0}] Shared attributes: {1:N0} of {2:N0} blocks/items now reuse one of {3:N0} distinct copies (~{4:N0} chars of JSON no longer duplicated) in {5} ms",
            api.Side, pool.Replaced, total, pool.Distinct, pool.CharsShared, sw.ElapsedMilliseconds);
    }

    /// <returns>How many have attributes.</returns>
    public static int Share(IEnumerable<CollectibleObject?> collectibles, JsonPool pool)
    {
        int total = 0;
        foreach (var collectible in collectibles)
        {
            if (collectible?.Attributes?.Token == null) continue;
            total++;
            pool.ShareIn(ref collectible.Attributes);
        }
        return total;
    }
}

/// <summary>
/// Every slot of a grid recipe holds its own clone of the slot's ingredient, so a 3x3 recipe made of one
/// material keeps nine copies, and recipes generated per variant repeat the same ingredients thousands of
/// times. Point every slot with identical content at one shared ingredient object. Outputs are left alone:
/// they rarely repeat, and crafting code is more likely to touch them.
/// Only plain CraftingRecipeIngredient objects are shared: a mod's subclass may carry fields this can't see.
/// </summary>
internal static class RecipeIngredientSharing
{
    static readonly AccessTools.FieldRef<CraftingRecipeIngredient, ItemStack?> resolvedStackField = AccessTools.FieldRefAccess<CraftingRecipeIngredient, ItemStack?>("resolvedItemStack");
    static readonly FieldInfo? dedupIndexField = typeof(CraftingRecipeIngredient).GetField("deduplicationIndex", BindingFlags.NonPublic | BindingFlags.Instance);

    public static void Run(ICoreAPI api, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var recipes = api.World.GridRecipes;
        if (recipes == null) return;
        var canonical = new Dictionary<string, CraftingRecipeIngredient>();
        var keyOf = new Dictionary<CraftingRecipeIngredient, string?>(ReferenceEqualityComparer.Instance);
        int slots = 0, replaced = 0, skipped = 0;
        using var ms = new System.IO.MemoryStream();
        using var writer = new System.IO.BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        CraftingRecipeIngredient? Share(CraftingRecipeIngredient? ing)
        {
            if (ing == null) return null;
            slots++;
            if (!keyOf.TryGetValue(ing, out var key))
            {
                key = Key(ing, ms, writer);
                keyOf[ing] = key;
            }
            if (key == null) { skipped++; return ing; }
            if (canonical.TryGetValue(key, out var first))
            {
                if (!ReferenceEquals(first, ing)) replaced++;
                return first;
            }
            canonical[key] = ing;
            return ing;
        }

        foreach (var recipe in recipes.ToArray())
        {
            var slotsArr = recipe?.ResolvedIngredients;
            if (slotsArr != null)
            {
                for (int i = 0; i < slotsArr.Length; i++) slotsArr[i] = Share(slotsArr[i]);
            }
        }
        log.Notification("[{0}] Shared recipe ingredients: {1:N0} of {2:N0} grid recipe slots now reuse one of {3:N0} distinct ingredients ({4:N0} left alone) in {5} ms",
            api.Side, replaced, slots, canonical.Count, skipped, sw.ElapsedMilliseconds);
    }

    /// <summary>A content key covering everything that can differ between two ingredients, or null to leave it alone.</summary>
    internal static string? Key(CraftingRecipeIngredient ing, System.IO.MemoryStream ms, System.IO.BinaryWriter w)
    {
        if (ing.GetType() != typeof(CraftingRecipeIngredient)) return null;
        try
        {
            ms.SetLength(0);
            ing.ToBytes(w);
            // Fields ToBytes leaves out (or only writes for exact matches).
            w.Write(ing.Name ?? "\0");
            // The game also uses a read-only kind of JsonObject, and a whole number can be an int or a long, which looks the same as text.
            w.Write(ing.Attributes?.GetType().FullName ?? "\0");
            w.Write(ing.Attributes?.Token?.ToString(Formatting.None) ?? "\0");
            w.Write(ing.ResolvedAttributes != null);
            ing.ResolvedAttributes?.ToBytes(w);
            w.Write(ing.RecipeAttributes?.GetType().FullName ?? "\0");
            w.Write(ing.ReturnedStack?.GetType().FullName ?? "\0");
            w.Write(ing.ReturnedStack?.Attributes?.GetType().FullName ?? "\0");
            ing.ReturnedStack?.ToBytes(w);
            var stack = resolvedStackField(ing);
            w.Write(stack != null);
            if (stack != null && ing.MatchingType != EnumRecipeMatchType.Exact) return null; // ToBytes only writes the stack of exact ones
            w.Write(ing.StackSize);
            w.Write(ing.IsTool);
            w.Write(ing.ToolDurabilityCost);
            w.Write(ing.Break);
            w.Write(dedupIndexField?.GetValue(ing) is int idx ? idx : -2);
            w.Flush();
            return Convert.ToHexString(SHA256.HashData(ms.GetBuffer().AsSpan(0, (int)ms.Length)));
        }
        catch
        {
            return null;
        }
    }
}
