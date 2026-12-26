using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Fixes O(variants * collectibles) load-time scans and single-threaded asset finalizers in the most
/// expensive mods of large packs. Every patch is looked up dynamically by type name and skipped silently
/// if the mod isn't installed or has changed.
/// </summary>
internal static class ModFixesPatch
{
    static readonly MethodInfo getCollectibles = AccessTools.PropertyGetter(typeof(IWorldAccessor), nameof(IWorldAccessor.Collectibles));
    static readonly MethodInfo getBlocks = AccessTools.PropertyGetter(typeof(IWorldAccessor), nameof(IWorldAccessor.Blocks));
    static readonly MethodInfo getItems = AccessTools.PropertyGetter(typeof(IWorldAccessor), nameof(IWorldAccessor.Items));

    public static void Apply(Harmony harmony, ILogger log)
    {
        TryMod(log, "BlockToolMold", () => PatchBlockToolMold(harmony));
        TryMod(log, "FoodShelves BaseFSContainer", () => PatchContainerScan(harmony, "FoodShelves.BaseFSContainer", "7B6310686CD3E594"));
        TryMod(log, "PurposefulStorage BasePSContainer", () => PatchContainerScan(harmony, "PurposefulStorage.BasePSContainer", "3C715F85E97E258C"));
        TryMod(log, "PostsAndBeams BlockPost", () => PatchCollectibleFilter(harmony, "PostsAndBeams.ModBlock.BlockPost", nameof(CachedTorchholders), "096EA1C8DE83FB07"));
        TryMod(log, "Butchering BlockMeatHook", () => PatchCollectibleFilter(harmony, "Butchering.src.common.block.BlockMeatHook", nameof(CachedSmokables), "8EC0ABE56256EACB"));
        TryMod(log, "Butchering BlockButcherWorkstation", () => PatchCollectibleFilter(harmony, "Butchering.src.common.block.BlockButcherWorkstation", nameof(CachedButcherablesAndTools), "D80F447F44DEEE97"));
        TryMod(log, "A Culinary Artillery ItemExpandedDough", () => PatchExpandedDough(harmony));
        TryMod(log, "FoodShelves FSDataFinalizer", () => PatchDataFinalizer(harmony, "FoodShelves.FSDataFinalizer", nameof(FoodShelvesFinalizePrefix), "B04D31BB1D665E5C"));
        TryMod(log, "PurposefulStorage PSDataFinalizer", () => PatchDataFinalizer(harmony, "PurposefulStorage.PSDataFinalizer", nameof(PurposefulStorageFinalizePrefix), "33838A36FDB5B418"));
        TryMod(log, "MorePiles AssetsFinalize", () => PatchMorePiles(harmony));
        TryMod(log, "SandwichModSystem AssetsFinalize", () => PatchSandwich(harmony));
        TryMod(log, "W4rd0sFurniture RebuildSelectionGrid", () => PatchW4rd0sGrid(harmony));
        TryMod(log, "AttributeRenderingLibrary scan", () => PatchArlScan(harmony));
    }

    // ---------------------------------------------------------------------------------------------
    // Vanilla BlockToolMold.OnLoaded:
    // Keys its ObjectCacheUtil entry by Variant["tooltype"] + "moldBlockInteractions", scanning all
    // 62,842 blocks for BlockSmeltedContainer once per tooltype (~50x with Molds mod). Pre-filter once.
    // ---------------------------------------------------------------------------------------------

    static Rewriters? toolMold;

    static void PatchBlockToolMold(Harmony harmony)
    {
        var nested = typeof(BlockToolMold).GetNestedTypes(BindingFlags.NonPublic);
        MethodInfo? lambda = null;
        foreach (var t in nested)
        {
            lambda = t.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .FirstOrDefault(m => m.Name.Contains("OnLoaded") && m.ReturnType == typeof(Vintagestory.API.Client.WorldInteraction[]));
            if (lambda != null) break;
        }
        if (lambda == null) return;
        toolMold = new(lambda);
        harmony.Patch(lambda, transpiler: new HarmonyMethod(typeof(ModFixesPatch), nameof(ToolMoldTranspiler)));
    }

    static IEnumerable<CodeInstruction> ToolMoldTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var helper = AccessTools.Method(typeof(ModFixesPatch), nameof(CachedSmeltedContainers));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, getBlocks))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, helper).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 Blocks call in BlockToolMold, found {replaced}");
    }

    static IList<Block> CachedSmeltedContainers(IWorldAccessor world)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || world?.Api == null || toolMold?.Any(nameof(MikeFixConfig.SpeedUpModLoadingHooks)) == true) return world!.Blocks;
        return ObjectCacheUtil.GetOrCreate<IList<Block>>(world.Api, "mikefix:smelted-containers", () =>
        {
            var found = new List<Block>();
            foreach (var b in world.Blocks)
                if (b is BlockSmeltedContainer) found.Add(b);
            return found;
        });
    }

    static void TryMod(ILogger log, string name, Action apply)
    {
        try { apply(); }
        catch (Exception e) { log.Notification("[mikefix] Left {0} to the mod: {1}", name, e.Message); }
    }

    /// <summary>
    /// For a mod's method that ours does some or all of the work of. After an update of that mod it may do something else, so ours is
    /// then left out. To add a version: compare ours with its code, then add <see cref="KnownCode.FingerprintWithCalled"/> of it.
    /// </summary>
    static void OnlyIfKnown(MethodBase method, params string[] fingerprints)
    {
        if (!KnownCode.IsSame(method, fingerprints)) throw new NotSupportedException("this version of it has other code than the one the speed-up was written for");
    }

    // ---------------------------------------------------------------------------------------------
    // FoodShelves.BaseFSContainer & PurposefulStorage.BasePSContainer:
    // Both scan all ~80,000 collectibles BEFORE calling ObjectCacheUtil.GetOrCreate(api, Code.FirstCodePart(), ...),
    // throwing the result away on every variant after the first. Skip the scan when the cache key already exists.
    // ---------------------------------------------------------------------------------------------

    static void PatchContainerScan(Harmony harmony, string typeName, string fingerprint)
    {
        var type = AccessTools.TypeByName(typeName);
        if (type == null) return;
        var method = AccessTools.DeclaredMethod(type, "OnLoaded", [typeof(ICoreAPI)]);
        if (method == null) return;
        OnlyIfKnown(method, fingerprint);
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ModFixesPatch), nameof(ContainerScanTranspiler)));
    }

    static IEnumerable<CodeInstruction> ContainerScanTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var helper = AccessTools.Method(typeof(ModFixesPatch), nameof(CollectiblesIfNotCached));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, getCollectibles))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Call, helper);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 Collectibles call, found {replaced}");
    }

    static readonly List<CollectibleObject> emptyCollectibles = [];
    static readonly Dictionary<Type, FieldInfo?> attrCheckFields = [];

    static List<CollectibleObject> CollectiblesIfNotCached(IWorldAccessor world, Block self)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || self?.Code == null || world?.Api == null)
            return world!.Collectibles;
        if (world.Api.ObjectCache?.ContainsKey(self.Code.FirstCodePart()) == true)
            return emptyCollectibles;

        // Even for the first variant of each shelf type, look up collectibles via a one-time inverted
        // index of true boolean fs*/ps* attributes instead of scanning all 82,000 collectibles ~40 times.
        var t = self.GetType();
        if (!attrCheckFields.TryGetValue(t, out var field))
            attrCheckFields[t] = field = AccessTools.Field(t, "WorldInteractionAttributeCheck");
        if (field?.GetValue(self) is string attr && !string.IsNullOrEmpty(attr)
            && !attr.Contains('*') && !attr.Contains(':')
            && (attr.StartsWith("fs", StringComparison.Ordinal) || attr.StartsWith("ps", StringComparison.Ordinal)))
        {
            var index = GetContainerAttrIndex(world);
            return index.TryGetValue(attr, out var matches) ? matches : emptyCollectibles;
        }
        return world.Collectibles;
    }

    static Dictionary<string, List<CollectibleObject>> GetContainerAttrIndex(IWorldAccessor world) =>
        ObjectCacheUtil.GetOrCreate(world.Api, "mikefix:container-attr-index", () =>
        {
            var all = world.Collectibles;
            int n = all.Count;
            var perChunk = new Dictionary<string, List<CollectibleObject>>[Math.Clamp(Environment.ProcessorCount * 2 / 3, 2, 16)];
            int chunks = perChunk.Length;
            Threads.For(chunks, c =>
            {
                var local = new Dictionary<string, List<CollectibleObject>>(StringComparer.OrdinalIgnoreCase);
                int from = (int)((long)c * n / chunks);
                int to = (int)((long)(c + 1) * n / chunks);
                for (int i = from; i < to; i++)
                {
                    var obj = all[i];
                    if (obj?.Attributes?.Token is not JObject jobj) continue;
                    foreach (var prop in jobj.Properties())
                    {
                        string name = prop.Name;
                        if (name.Length <= 2) continue;
                        if (!(name[0] is 'f' or 'F' or 'p' or 'P') || !(name[1] is 's' or 'S')) continue;
                        // Whatever its value is: the mod looks at that itself.
                        if (!local.TryGetValue(name, out var list)) local[name] = list = [];
                        list.Add(obj);
                    }
                }
                perChunk[c] = local;
            });

            var merged = new Dictionary<string, List<CollectibleObject>>(StringComparer.OrdinalIgnoreCase);
            for (int c = 0; c < chunks; c++)
            {
                foreach (var (key, list) in perChunk[c])
                {
                    if (!merged.TryGetValue(key, out var target)) merged[key] = list;
                    else target.AddRange(list);
                }
            }
            return merged;
        });

    // ---------------------------------------------------------------------------------------------
    // PostsAndBeams.BlockPost, Butchering.BlockMeatHook, Butchering.BlockButcherWorkstation:
    // Each variant scans all ~80,000 collectibles to pick out a small fixed subset (~4-100 items).
    // Filter once per ICoreAPI and hand the pre-filtered list to the mod's own loop.
    // ---------------------------------------------------------------------------------------------

    static void PatchCollectibleFilter(Harmony harmony, string typeName, string helperName, string fingerprint)
    {
        var type = AccessTools.TypeByName(typeName);
        if (type == null) return;
        var method = AccessTools.DeclaredMethod(type, "OnLoaded", [typeof(ICoreAPI)]);
        if (method == null) return;
        OnlyIfKnown(method, fingerprint);
        filterHelpers[method] = AccessTools.Method(typeof(ModFixesPatch), helperName);
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ModFixesPatch), nameof(FilterCollectiblesTranspiler)));
    }

    /// <summary>By method: Harmony asks for one again whenever another mod patches it later.</summary>
    static readonly ConcurrentDictionary<MethodBase, MethodInfo> filterHelpers = new();

    static IEnumerable<CodeInstruction> FilterCollectiblesTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var helper = filterHelpers[original];
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, getCollectibles))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, helper).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 Collectibles call, found {replaced}");
    }

    static List<CollectibleObject> CachedTorchholders(IWorldAccessor world)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || world?.Api == null) return world!.Collectibles;
        return ObjectCacheUtil.GetOrCreate(world.Api, "mikefix:postsandbeams-torchholders", () =>
        {
            var found = new List<CollectibleObject>();
            foreach (var c in world.Collectibles)
            {
                if (c?.Code?.Path != null && StringUtil.StartsWithFast(c.Code.Path, "torchholder")) found.Add(c);
            }
            return found;
        });
    }

    static List<CollectibleObject> CachedSmokables(IWorldAccessor world)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || world?.Api == null) return world!.Collectibles;
        return ObjectCacheUtil.GetOrCreate(world.Api, "mikefix:butchering-smokables", () =>
        {
            var found = new List<CollectibleObject>();
            foreach (var c in world.Collectibles)
            {
                if (!string.IsNullOrEmpty(c?.Attributes?["transformsWhenSmoked"].AsString())) found.Add(c);
            }
            return found;
        });
    }

    static List<CollectibleObject> CachedButcherablesAndTools(IWorldAccessor world)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || world?.Api == null) return world!.Collectibles;
        return ObjectCacheUtil.GetOrCreate(world.Api, "mikefix:butchering-workstation-items", () =>
        {
            var butcherable = AccessTools.TypeByName("Butchering.src.common.item.ItemButcherable");
            var found = new List<CollectibleObject>();
            foreach (var c in world.Collectibles)
            {
                if (c == null) continue;
                if (c is ItemKnife || c is ItemCleaver || (butcherable != null && butcherable.IsInstanceOfType(c)))
                    found.Add(c);
            }
            return found;
        });
    }

    // ---------------------------------------------------------------------------------------------
    // ACulinaryArtillery.ItemExpandedDough:
    // Each dough variant scans all ~80,000 collectibles to build an identical ItemStack[] of pieFormingSurface blocks.
    // ---------------------------------------------------------------------------------------------

    static FieldInfo? doughTableStacksField;

    static void PatchExpandedDough(Harmony harmony)
    {
        var type = AccessTools.TypeByName("ACulinaryArtillery.ItemExpandedDough");
        if (type == null) return;
        doughTableStacksField = AccessTools.Field(type, "tableStacks");
        var method = AccessTools.DeclaredMethod(type, "OnLoaded", [typeof(ICoreAPI)]);
        if (doughTableStacksField == null || method == null) return;
        OnlyIfKnown(method, "4208E767CB8987FE");
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(ModFixesPatch), nameof(ExpandedDoughPrefix)));
    }

    static void ExpandedDoughPrefix(object __instance, ICoreAPI api)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || doughTableStacksField == null || api?.World == null) return;
        if (doughTableStacksField.GetValue(__instance) != null) return;
        var stacks = ObjectCacheUtil.GetOrCreate(api, "mikefix:aca-pie-tables", () =>
        {
            var found = new List<ItemStack>();
            foreach (var obj in api.World.Collectibles)
            {
                if (obj is Block && obj.Attributes?["pieFormingSurface"].AsBool(false) == true)
                    found.Add(new ItemStack(obj, 1));
            }
            return found.ToArray();
        });
        doughTableStacksField.SetValue(__instance, stacks);
    }

    // ---------------------------------------------------------------------------------------------
    // FoodShelves.FSDataFinalizer & PurposefulStorage.PSDataFinalizer:
    // Precompute Code.ToString() and type keys once, pre-serialize unique ModelTransform templates once,
    // and run all read-only wildcard/type matching across all cores before writing JSON attributes in order.
    // ---------------------------------------------------------------------------------------------

    static void PatchDataFinalizer(Harmony harmony, string typeName, string prefixName, string fingerprint)
    {
        var type = AccessTools.TypeByName(typeName);
        if (type == null) return;
        var method = AccessTools.DeclaredMethod(type, "FinalizeAssets");
        if (method == null) return;
        OnlyIfKnown(method, fingerprint);
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(ModFixesPatch), prefixName));
    }

    sealed class PreparedRestriction(string key, string attrName, HashSet<string>? types, string[]? blacklisted, string[][]? groupings, string[]? codes, PreparedTransform[]? attachedTransforms)
    {
        public readonly string Key = key;
        public readonly string AttrName = attrName;
        public readonly HashSet<string>? Types = types;
        public readonly string[]? Blacklisted = blacklisted;
        public readonly string[][]? Groupings = groupings;
        public readonly string[]? Codes = codes;
        public readonly PreparedTransform[]? AttachedTransforms = attachedTransforms;
    }

    readonly record struct PreparedTransform(string Pattern, JToken Template);

    static bool FoodShelvesFinalizePrefix(ICoreAPI api, IDictionary restrictions, IDictionary transformations)
    {
        if (!MF.Config.SpeedUpModLoadingHooks) return true;
        RunParallelFinalizer(api, restrictions, transformations, "fs", separateTransforms: false);
        return false;
    }

    static bool PurposefulStorageFinalizePrefix(ICoreAPI api, IDictionary restrictions, IDictionary transformations)
    {
        if (!MF.Config.SpeedUpModLoadingHooks) return true;
        RunParallelFinalizer(api, restrictions, transformations, "ps", separateTransforms: true);
        return false;
    }

    static void RunParallelFinalizer(ICoreAPI api, IDictionary restrictions, IDictionary transformations, string prefix, bool separateTransforms)
    {
        var transformGroups = new Dictionary<string, PreparedTransform[]>();
        var transformGroupList = new List<(string AttrName, PreparedTransform[] Patterns)>();
        var tokenCache = new Dictionary<ModelTransform, JToken>(ReferenceEqualityComparer.Instance);

        foreach (DictionaryEntry entry in transformations)
        {
            string key = (string)entry.Key;
            if (entry.Value is not Dictionary<string, ModelTransform> dict) continue;
            var arr = new PreparedTransform[dict.Count];
            int idx = 0;
            foreach (var (pattern, tf) in dict)
            {
                if (!tokenCache.TryGetValue(tf, out var tok)) tokenCache[tf] = tok = JToken.FromObject(tf);
                arr[idx++] = new PreparedTransform(pattern, tok);
            }
            transformGroups[key] = arr;
            transformGroupList.Add(("on" + key + "Transform", arr));
        }

        var prepRestrictions = new List<PreparedRestriction>(restrictions.Count);
        PropertyInfo? pTypes = null, pCodes = null, pBlack = null, pGroup = null;
        foreach (DictionaryEntry entry in restrictions)
        {
            string key = (string)entry.Key;
            object data = entry.Value!;
            if (pTypes == null)
            {
                var rt = data.GetType();
                pTypes = rt.GetProperty("CollectibleTypes");
                pCodes = rt.GetProperty("CollectibleCodes");
                pBlack = rt.GetProperty("BlacklistedCodes");
                pGroup = rt.GetProperty("GroupingCodes");
            }
            var types = pTypes?.GetValue(data) as string[];
            var codes = pCodes?.GetValue(data) as string[];
            var black = pBlack?.GetValue(data) as string[];
            var groupDict = pGroup?.GetValue(data) as Dictionary<string, string[]>;
            string[][]? groupings = groupDict is { Count: > 0 } ? groupDict.Values.ToArray() : null;
            transformGroups.TryGetValue(key, out var attached);
            prepRestrictions.Add(new PreparedRestriction(
                key,
                prefix + key,
                types != null ? new HashSet<string>(types, StringComparer.Ordinal) : null,
                black,
                groupings,
                codes,
                separateTransforms ? null : attached));
        }

        var collectibles = api.World.Collectibles;
        int n = collectibles.Count;
        var writes = new List<(string Attr, JToken? Token)>?[n];
        var restArr = prepRestrictions.ToArray();
        var tfArr = separateTransforms ? transformGroupList.ToArray() : [];

        const int Chunk = 256;
        int chunks = (n + Chunk - 1) / Chunk;
        Threads.For(chunks, c =>
        {
            int from = c * Chunk;
            int to = Math.Min(n, from + Chunk);
            for (int i = from; i < to; i++)
            {
                var obj = collectibles[i];
                if (obj?.Code == null) continue;
                string codeStr = obj.Code.ToString();
                string? typeKey = null;
                List<(string, JToken?)>? pending = null;

                for (int r = 0; r < restArr.Length; r++)
                {
                    var rest = restArr[r];
                    if (rest.Blacklisted != null && WildcardUtil.Match(rest.Blacklisted, codeStr)) continue;
                    bool matched = false;
                    if (rest.Groupings != null)
                    {
                        for (int g = 0; g < rest.Groupings.Length && !matched; g++)
                        {
                            var pats = rest.Groupings[g];
                            for (int p = 0; p < pats.Length; p++)
                            {
                                if (WildcardUtil.Match(pats[p], codeStr)) { matched = true; break; }
                            }
                        }
                    }
                    else
                    {
                        if (rest.Types != null)
                        {
                            typeKey ??= obj.Code.Domain + ":" + obj.GetType().Name;
                            matched = rest.Types.Contains(typeKey);
                        }
                        if (!matched && rest.Codes != null && WildcardUtil.Match(rest.Codes, codeStr))
                            matched = true;
                    }
                    if (!matched) continue;

                    (pending ??= []).Add((rest.AttrName, null));
                    if (rest.AttachedTransforms != null)
                    {
                        var tok = MatchTransform(rest.AttachedTransforms, codeStr);
                        if (tok != null) pending.Add(("on" + rest.Key + "Transform", tok));
                    }
                }

                for (int t = 0; t < tfArr.Length; t++)
                {
                    var tok = MatchTransform(tfArr[t].Patterns, codeStr);
                    if (tok != null) (pending ??= []).Add((tfArr[t].AttrName, tok));
                }

                if (pending != null) writes[i] = pending;
            }
        });

        for (int i = 0; i < n; i++)
        {
            var pending = writes[i];
            if (pending == null) continue;
            var obj = collectibles[i];
            if (obj.Attributes == null || obj.Attributes.Token == null) obj.Attributes = new JsonObject(new JObject());
            var tok = obj.Attributes.Token!;
            for (int j = 0; j < pending.Count; j++)
            {
                var (attr, tpl) = pending[j];
                tok[attr] = tpl == null ? new JValue(true) : tpl.DeepClone();
            }
        }
    }

    static JToken? MatchTransform(PreparedTransform[] patterns, string codeStr)
    {
        for (int i = 0; i < patterns.Length; i++)
            if (WildcardUtil.Match(patterns[i].Pattern, codeStr)) return patterns[i].Template;
        return null;
    }

    // ---------------------------------------------------------------------------------------------
    // MorePiles.Core.AssetsFinalize:
    // Loops over all 19,634 items and 62,842 blocks calling AssetLocation.Create(key, "game") and
    // WildCardMatch ~8 million times sequentially. Pre-filter in parallel with pre-parsed AssetLocations,
    // then hand only the matching collectibles (in original ID order) to MorePiles' own loop.
    // ---------------------------------------------------------------------------------------------

    static MethodInfo? morePilesGetProps;
    static PropertyInfo? morePilesConfigProp;
    static PropertyInfo? morePilesItemPilesProp;
    static PropertyInfo? morePilesBlockPilesProp;

    static void PatchMorePiles(Harmony harmony)
    {
        var core = AccessTools.TypeByName("MorePiles.Core");
        var dataPile = AccessTools.TypeByName("MorePiles.DataPile");
        if (core == null || dataPile == null) return;
        var method = AccessTools.DeclaredMethod(core, "AssetsFinalize", [typeof(ICoreAPI)]);
        morePilesGetProps = AccessTools.DeclaredMethod(dataPile, "GetPropsFromAll");
        morePilesConfigProp = core.GetProperty("Config");
        if (method == null || morePilesGetProps == null || morePilesConfigProp == null) return;
        var cfgType = morePilesConfigProp.PropertyType;
        morePilesItemPilesProp = cfgType.GetProperty("ItemPiles");
        morePilesBlockPilesProp = cfgType.GetProperty("BlockPiles");
        if (morePilesItemPilesProp == null || morePilesBlockPilesProp == null) return;
        OnlyIfKnown(method, "45A50797F20C7B35");
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ModFixesPatch), nameof(MorePilesTranspiler)));
    }

    static IEnumerable<CodeInstruction> MorePilesTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var filterItems = AccessTools.Method(typeof(ModFixesPatch), nameof(FilterMorePilesItems));
        var filterBlocks = AccessTools.Method(typeof(ModFixesPatch), nameof(FilterMorePilesBlocks));
        int itemsReplaced = 0, blocksReplaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, getItems))
            {
                itemsReplaced++;
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Call, filterItems);
            }
            else if (Equals(ins.operand, getBlocks))
            {
                blocksReplaced++;
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Call, filterBlocks);
            }
            else yield return ins;
        }
        if (itemsReplaced != 1 || blocksReplaced != 1)
            throw new InvalidOperationException($"unexpected MorePiles calls: items={itemsReplaced}, blocks={blocksReplaced}");
    }

    static IList<Item> FilterMorePilesItems(IWorldAccessor world, object coreInstance)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || morePilesGetProps == null) return world.Items;
        var patterns = GetMorePilesPatterns(world.Api, coreInstance, morePilesItemPilesProp!);
        return FilterMatchingCollectibles(world.Items, patterns);
    }

    static IList<Block> FilterMorePilesBlocks(IWorldAccessor world, object coreInstance)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || morePilesGetProps == null) return world.Blocks;
        var patterns = GetMorePilesPatterns(world.Api, coreInstance, morePilesBlockPilesProp!);
        return FilterMatchingCollectibles(world.Blocks, patterns);
    }

    static AssetLocation[] GetMorePilesPatterns(ICoreAPI api, object coreInstance, PropertyInfo pilesProp)
    {
        var cfg = morePilesConfigProp!.GetValue(coreInstance);
        var piles = pilesProp.GetValue(cfg);
        var dict = (IDictionary)morePilesGetProps!.Invoke(null, [api, piles])!;
        var arr = new AssetLocation[dict.Count];
        int i = 0;
        foreach (DictionaryEntry e in dict) arr[i++] = AssetLocation.Create((string)e.Key, "game");
        return arr;
    }

    static List<T> FilterMatchingCollectibles<T>(IList<T> all, AssetLocation[] patterns) where T : CollectibleObject
    {
        int n = all.Count;
        var matched = new bool[n];
        const int Chunk = 256;
        int chunks = (n + Chunk - 1) / Chunk;
        Threads.For(chunks, c =>
        {
            int from = c * Chunk;
            int to = Math.Min(n, from + Chunk);
            for (int i = from; i < to; i++)
            {
                var obj = all[i];
                if (obj?.Code == null || obj.Id == 0) continue;
                for (int p = 0; p < patterns.Length; p++)
                {
                    if (obj.WildCardMatch(patterns[p])) { matched[i] = true; break; }
                }
            }
        });
        var result = new List<T>();
        for (int i = 0; i < n; i++) if (matched[i]) result.Add(all[i]);
        return result;
    }

    // ---------------------------------------------------------------------------------------------
    // sandwich.SandwichModSystem.AssetsFinalize:
    // Checks all ~82,000 collectibles sequentially against wildcard/regex patches. Pre-filter in parallel,
    // preserving exact order, and pass only candidate collectibles to SandwichModSystem's own loop.
    // ---------------------------------------------------------------------------------------------

    static PropertyInfo? sandwichPatchesProp;
    static PropertyInfo? cuttingBoardPatchesProp;
    static PropertyInfo? cuttingBoardStorableProp;

    static void PatchSandwich(Harmony harmony)
    {
        var type = AccessTools.TypeByName("sandwich.SandwichModSystem");
        if (type == null) return;
        var method = AccessTools.DeclaredMethod(type, "AssetsFinalize", [typeof(ICoreAPI)]);
        sandwichPatchesProp = type.GetProperty("SandwichPatches", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        cuttingBoardPatchesProp = type.GetProperty("CuttingBoardPatches", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        cuttingBoardStorableProp = type.GetProperty("CuttingBoardStorablePatches", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (method == null || sandwichPatchesProp == null || cuttingBoardPatchesProp == null || cuttingBoardStorableProp == null) return;
        OnlyIfKnown(method, "5C3D2E68C7F4DC18");
        harmony.Patch(method, transpiler: new HarmonyMethod(typeof(ModFixesPatch), nameof(SandwichTranspiler)));
    }

    static IEnumerable<CodeInstruction> SandwichTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var helper = AccessTools.Method(typeof(ModFixesPatch), nameof(FilterSandwichCollectibles));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, getCollectibles))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Call, helper);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 Collectibles call in SandwichModSystem, found {replaced}");
    }

    static List<CollectibleObject> FilterSandwichCollectibles(IWorldAccessor world, object modSystem)
    {
        if (!MF.Config.SpeedUpModLoadingHooks) return world.Collectibles;
        var keys = new List<string>();
        CollectKeys(sandwichPatchesProp?.GetValue(modSystem) as IDictionary, keys);
        CollectKeys(cuttingBoardPatchesProp?.GetValue(modSystem) as IDictionary, keys);
        CollectKeys(cuttingBoardStorableProp?.GetValue(modSystem) as IDictionary, keys);
        var patterns = keys.Distinct(StringComparer.Ordinal).ToArray();

        var all = world.Collectibles;
        int n = all.Count;
        var matched = new bool[n];
        const int Chunk = 256;
        int chunks = (n + Chunk - 1) / Chunk;
        Threads.For(chunks, c =>
        {
            int from = c * Chunk;
            int to = Math.Min(n, from + Chunk);
            for (int i = from; i < to; i++)
            {
                var obj = all[i];
                if (obj?.Code == null) continue;
                if (obj.Attributes != null && (obj.Attributes.KeyExists("sandwich:whenOnSandwich") || obj.Attributes["sandwich:canPutOnCuttingBoard"].AsBool(false)))
                {
                    matched[i] = true;
                    continue;
                }
                for (int p = 0; p < patterns.Length; p++)
                {
                    if (obj.WildCardMatch(patterns[p])) { matched[i] = true; break; }
                }
            }
        });
        var result = new List<CollectibleObject>();
        for (int i = 0; i < n; i++) if (matched[i]) result.Add(all[i]);
        return result;
    }

    static void CollectKeys(IDictionary? dict, List<string> target)
    {
        if (dict == null) return;
        foreach (DictionaryEntry e in dict) if (e.Key is string s) target.Add(s);
    }

    // ---------------------------------------------------------------------------------------------
    // W4rd0sFurniture.FurnitureDisplayPatches.RebuildSelectionGrid:
    // Rebuilds identical CuboidfWithId[] arrays for every wood variant of the same furniture shape.
    // Cache by PlacementSurfaces geometry + angleDegrees.
    // ---------------------------------------------------------------------------------------------

    static readonly ConcurrentDictionary<string, Vintagestory.API.MathTools.CuboidfWithId[]> w4rd0sGridCache = new(StringComparer.Ordinal);

    static void PatchW4rd0sGrid(Harmony harmony)
    {
        var type = AccessTools.TypeByName("W4rd0sFurniture.FurnitureDisplayPatches");
        if (type == null) return;
        var method = AccessTools.DeclaredMethod(type, "RebuildSelectionGrid");
        if (method == null) return;
        OnlyIfKnown(method, "ACF661259E507589");
        harmony.Patch(method,
            prefix: new HarmonyMethod(typeof(ModFixesPatch), nameof(W4rd0sGridPrefix)),
            postfix: new HarmonyMethod(typeof(ModFixesPatch), nameof(W4rd0sGridPostfix)));
    }

    static string? W4rd0sGridKey(BlockBehaviorDisplay? behavior, float angleDegrees)
    {
        var surfaces = behavior?.PlacementSurfaces;
        if (surfaces == null || surfaces.Length == 0) return null;
        var sb = new System.Text.StringBuilder(64);
        sb.Append(angleDegrees.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
          .Append('/').Append(ShapeLoadingPatch.Divisions(behavior!));
        for (int i = 0; i < surfaces.Length; i++)
        {
            var s = surfaces[i];
            if (s == null) { sb.Append("|n"); continue; }
            sb.Append('|').Append(s.Index).Append(':').Append(s.Size.Width).Append(',').Append(s.Size.Height).Append(',').Append(s.Size.Length)
              .Append('@').Append(s.VoxelPosition.X.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
              .Append(',').Append(s.VoxelPosition.Y.ToString("R", System.Globalization.CultureInfo.InvariantCulture))
              .Append(',').Append(s.VoxelPosition.Z.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    static bool W4rd0sGridPrefix(BlockBehaviorDisplay? behavior, float angleDegrees, out string? __state)
    {
        __state = null;
        if (!MF.Config.SpeedUpModLoadingHooks || behavior == null) return true;
        string? key = W4rd0sGridKey(behavior, angleDegrees);
        if (key == null) return true;
        if (w4rd0sGridCache.TryGetValue(key, out var cached))
        {
            behavior.SelectionBoxes = ShapeLoadingPatch.CopyOf(cached);
            return false;
        }
        __state = key;
        return true;
    }

    static void W4rd0sGridPostfix(BlockBehaviorDisplay? behavior, string? __state)
    {
        if (__state != null && behavior?.SelectionBoxes != null)
            w4rd0sGridCache.TryAdd(__state, ShapeLoadingPatch.CopyOf(behavior.SelectionBoxes));
    }

    // ---------------------------------------------------------------------------------------------
    // AttributeRenderingLibrary.Utility.HarmonyTools.DynamicTargetTools.GetMethodsUsing:
    // Reads every referencing assembly via Mono.Cecil on one thread, and calls GetTypesFromAssembly on every match.
    // Scan each assembly in parallel and cache its types in a dictionary once.
    // ---------------------------------------------------------------------------------------------

    static MethodInfo? arlUsesMethod;
    static MethodInfo? cecilReadAssembly;

    static void PatchArlScan(Harmony harmony)
    {
        var dtt = AccessTools.TypeByName("AttributeRenderingLibrary.Utility.HarmonyTools.DynamicTargetTools");
        if (dtt == null) return;
        var getMethods = AccessTools.DeclaredMethod(dtt, "GetMethodsUsing");
        arlUsesMethod = AccessTools.DeclaredMethod(dtt, "Uses");
        var asmDef = AccessTools.TypeByName("Mono.Cecil.AssemblyDefinition");
        cecilReadAssembly = asmDef?.GetMethod("ReadAssembly", [typeof(string)]);
        if (getMethods == null || arlUsesMethod == null || cecilReadAssembly == null) return;
        OnlyIfKnown(getMethods, "8DC9AFAAD679BC2D");
        harmony.Patch(getMethods, prefix: new HarmonyMethod(typeof(ModFixesPatch), nameof(ArlGetMethodsUsingPrefix)));
    }

    static bool ArlGetMethodsUsingPrefix(MethodBase[]? methods, FieldInfo[]? fields, Assembly[]? exclude, ILogger? logger, ref IEnumerable<MethodBase> __result)
    {
        if (!MF.Config.SpeedUpModLoadingHooks || arlUsesMethod == null || cecilReadAssembly == null) return true;

        var refAssemblies = new HashSet<Assembly>();
        if (methods != null) foreach (var m in methods) if (m?.DeclaringType?.Assembly is { } a) refAssemblies.Add(a);
        if (fields != null) foreach (var f in fields) if (f?.DeclaringType?.Assembly is { } a) refAssemblies.Add(a);
        var refNames = refAssemblies.Select(a => a.GetName().FullName).ToHashSet(StringComparer.Ordinal);
        var excluded = exclude != null ? new HashSet<Assembly>(exclude) : null;

        var targets = new List<Assembly>();
        foreach (var asm in AccessTools.AllAssemblies())
        {
            if (excluded != null && excluded.Contains(asm)) continue;
            if (refNames.Count > 0 && !asm.GetReferencedAssemblies().Any(r => refNames.Contains(r.FullName))) continue;
            try { if (!string.IsNullOrWhiteSpace(asm.Location)) targets.Add(asm); }
            catch (Exception) { }
        }

        var perAsm = new List<MethodBase>[targets.Count];
        var perLogs = new List<string>?[targets.Count];

        Threads.For(targets.Count, i =>
        {
            var asm = targets[i];
            object? monoAsm = null;
            try { monoAsm = cecilReadAssembly.Invoke(null, [asm.Location]); }
            catch (Exception) { return; }
            if (monoAsm == null) return;

            var found = new List<MethodBase>();
            List<string>? logs = null;
            Dictionary<string, Type>? typesByName = null;
            try
            {
                var modules = (IEnumerable)monoAsm.GetType().GetProperty("Modules")!.GetValue(monoAsm)!;
                foreach (var mod in modules)
                {
                    var types = (IEnumerable)mod.GetType().GetProperty("Types")!.GetValue(mod)!;
                    foreach (var td in types)
                    {
                        var tdType = td.GetType();
                        var tdMethods = (IEnumerable)tdType.GetProperty("Methods")!.GetValue(td)!;
                        string? tdName = null;
                        foreach (var md in tdMethods)
                        {
                            var mdType = md.GetType();
                            if (!(bool)mdType.GetProperty("HasBody")!.GetValue(md)!) continue;
                            if ((bool)mdType.GetProperty("HasGenericParameters")!.GetValue(md)!) continue;
                            if (!(bool)arlUsesMethod.Invoke(null, [md, methods, fields])!) continue;

                            if (typesByName == null)
                            {
                                typesByName = new Dictionary<string, Type>(StringComparer.Ordinal);
                                foreach (var rt in AccessTools.GetTypesFromAssembly(asm))
                                    typesByName.TryAdd(rt.Name, rt);
                            }
                            tdName ??= (string)tdType.GetProperty("Name")!.GetValue(td)!;
                            string mdName = (string)mdType.GetProperty("Name")!.GetValue(md)!;
                            List<MethodInfo>? realMethods = null;
                            if (typesByName.TryGetValue(tdName, out var realType))
                                realMethods = realType.GetMethods(AccessTools.allDeclared).Where(rm => rm.Name == mdName).ToList();

                            if (realMethods == null || realMethods.Count != 1)
                            {
                                if (logger != null)
                                    (logs ??= []).Add($"failed to find real method of {asm.FullName}, {mdType.GetProperty("FullName")!.GetValue(md)}");
                                break;
                            }
                            found.Add(realMethods[0]);
                        }
                    }
                }
            }
            finally
            {
                (monoAsm as IDisposable)?.Dispose();
            }
            perAsm[i] = found;
            perLogs[i] = logs;
        });

        var all = new List<MethodBase>();
        for (int i = 0; i < targets.Count; i++)
        {
            if (perLogs[i] != null && logger != null)
                foreach (var msg in perLogs[i]!) logger.VerboseDebug("{0}", msg);
            if (perAsm[i] != null) all.AddRange(perAsm[i]);
        }
        __result = all;
        return false;
    }
}
