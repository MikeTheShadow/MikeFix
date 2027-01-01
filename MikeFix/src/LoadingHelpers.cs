using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>Small things the game does tens of thousands of times while loading.</summary>
internal static class LoadingHelpersPatch
{
    const int Remembered = 4096;
    [ThreadStatic] static string?[]? recent;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(BlockList), nameof(BlockList.PreAlloc)), prefix: Mine(nameof(PreAllocPrefix)));
        harmony.Patch(AccessTools.Method(typeof(StringExtensions), nameof(StringExtensions.DeDuplicate)), prefix: Mine(nameof(DeDuplicatePrefix)));
        harmony.Patch(AccessTools.Method(typeof(RegistryObject), nameof(RegistryObject.FillPlaceHolder), [typeof(string), typeof(string), typeof(string)]),
            prefix: Mine(nameof(FillPrefix)));
    }

    static HarmonyMethod Mine(string name) => new(typeof(LoadingHelpersPatch), name);

    /// <summary>The game makes room for ten more blocks at a time, copying the whole list each time.</summary>
    static void PreAllocPrefix(ref int atLeastSize, Block[] ___blocks)
    {
        if (MF.Config.SpeedUpTypeLoading && atLeastSize > ___blocks.Length) atLeastSize = Math.Max(atLeastSize, ___blocks.Length + ___blocks.Length / 2);
    }

    /// <summary>
    /// string.Intern is slow, and mostly asked for the same few strings. The answer is still the interned string.
    /// </summary>
    internal static bool DeDuplicatePrefix(string? str, ref string? __result)
    {
        if (str == null || !MF.Config.SpeedUpTypeLoading) return true;
        ref var slot = ref (recent ??= new string?[Remembered])[str.GetHashCode() & (Remembered - 1)];
        if (!string.Equals(slot, str)) slot = string.Intern(str);
        __result = slot;
        return false;
    }

    static GameMethod fill = Fill();
    static GameMethod Fill() => new(nameof(MikeFixConfig.SpeedUpTypeLoading),
        AccessTools.Method(typeof(RegistryObject), nameof(RegistryObject.FillPlaceHolder), [typeof(string), typeof(string), typeof(string)]));

    /// <summary>For the tests: otherwise the answer is up to a second old.</summary>
    internal static void AskAgain() => fill = Fill();

    static bool FillPrefix(string input, string search, string replace, ref string __result) =>
        !MF.Config.SpeedUpTypeLoading || !fill.IsUnchanged || !Placeholders.TryFill(input, search, replace, out __result);
}

/// <summary>
/// For each new wildcard in a recipe the game goes through all blocks or items to find those whose code
/// contains its beginning. Here all codes are in one long text, which is searched in one go.
/// </summary>
internal sealed class CodeSearch
{
    readonly CollectibleObject[] collectibles;
    readonly int[] starts;
    readonly string text;

    public CodeSearch(IEnumerable<CollectibleObject?> all)
    {
        collectibles = all.Where(c => c != null && !c.IsMissing && c.Code?.Path != null).ToArray()!;
        starts = new int[collectibles.Length];
        var sb = new StringBuilder(collectibles.Length * 32);
        for (int i = 0; i < collectibles.Length; i++)
        {
            starts[i] = sb.Length;
            sb.Append(collectibles[i].Code.Path).Append('\n');
        }
        text = sb.ToString();
    }

    public List<CollectibleObject> Containing(string part)
    {
        if (part.Length == 0) return [.. collectibles];
        if (part.Contains('\n')) return [];
        var found = new List<CollectibleObject>();
        int at = 0;
        while (at < text.Length)
        {
            int next = text.AsSpan(at).IndexOf(part);
            if (next < 0) break;
            int i = Array.BinarySearch(starts, at + next);
            if (i < 0) i = ~i - 1;
            found.Add(collectibles[i]);
            at = i + 1 < starts.Length ? starts[i + 1] : text.Length;
        }
        return found;
    }
}

internal static class CodeSearchPatch
{
    /// <summary>Only kept until the game empties its own cache, which it does after each kind of recipe.</summary>
    static readonly Dictionary<EnumItemClass, (IWorldAccessor World, int Count, CodeSearch Search)> known = [];

    public static void Apply(Harmony harmony)
    {
        var cache = typeof(CollectiblePreSearchResultsCache);
        harmony.Patch(AccessTools.Method(cache, "search"), prefix: new HarmonyMethod(typeof(CodeSearchPatch), nameof(SearchPrefix)));
        harmony.Patch(AccessTools.Method(cache, nameof(CollectiblePreSearchResultsCache.Clear)), postfix: new HarmonyMethod(typeof(CodeSearchPatch), nameof(ClearPostfix)));
    }

    static bool SearchPrefix(IWorldAccessor world, EnumItemClass collectibleType, string codeStartsWith, ref List<CollectibleObject> __result)
    {
        if (!MF.Config.SpeedUpRecipeLoading || codeStartsWith == null || collectibleType is not (EnumItemClass.Block or EnumItemClass.Item)) return true;
        int count = collectibleType == EnumItemClass.Block ? world.Blocks.Count : world.Items.Count;
        CodeSearch search;
        lock (known)
        {
            if (known.TryGetValue(collectibleType, out var entry) && entry.World == world && entry.Count == count) search = entry.Search;
            else
            {
                search = new CodeSearch(collectibleType == EnumItemClass.Block ? world.Blocks : world.Items);
                known[collectibleType] = (world, count, search);
            }
        }
        __result = search.Containing(codeStartsWith);
        return false;
    }

    static void ClearPostfix()
    {
        lock (known) known.Clear();
    }
}

/// <summary>
/// Parses the mods' patch files, and the files they change, on all cores before the game applies the patches
/// one after the other in its usual order.
/// </summary>
internal static class JsonPatchPatch
{
    [ThreadStatic] static Dictionary<IAsset, JsonPatch[]>? patches;
    [ThreadStatic] static Dictionary<AssetLocation, (JToken, IAsset)>? targets;

    public static void Apply(Harmony harmony)
    {
        var type = typeof(ModJsonPatchLoader);
        harmony.Patch(AccessTools.Method(type, nameof(ModJsonPatchLoader.ApplyPatches)),
            prefix: new HarmonyMethod(typeof(JsonPatchPatch), nameof(Prefix)),
            transpiler: new HarmonyMethod(typeof(JsonPatchPatch), nameof(Transpiler)),
            finalizer: new HarmonyMethod(typeof(JsonPatchPatch), nameof(Finalizer)));
        harmony.Patch(AccessTools.Method(type, "ProcessSinglePatch"), prefix: new HarmonyMethod(typeof(JsonPatchPatch), nameof(ProcessPrefix)));
    }

    static void Prefix(ICoreAPI ___api)
    {
        patches = null;
        targets = null;
        if (!MF.Config.SpeedUpJsonPatches) return;

        var files = ___api.Assets.GetMany("patches/");
        var parsed = new JsonPatch[]?[files.Count];
        // A file or target that can't be read is left to the game, which then reports it.
        Threads.For(files.Count, i =>
        {
            try { parsed[i] = files[i].ToObject<JsonPatch[]>(); }
            catch (Exception) { }
        });

        var mods = ___api.ModLoader.Mods.Where(m => m.Info != null).Select(m => m.Info.ModID).ToHashSet();
        var wanted = new HashSet<AssetLocation>();
        foreach (var patch in parsed.Where(p => p != null).SelectMany(p => p!))
        {
            if (patch?.File?.Path == null || !patch.Enabled || (patch.Side is { } side && side != EnumAppSide.Universal && side != ___api.Side)) continue;
            if (patch.DependsOn?.Any(d => mods.Contains(d.modid) == d.invert) == true) continue;
            if (!patch.File.Path.EndsWith('*')) wanted.Add(patch.File.Clone().WithPathAppendixOnce(".json"));
        }
        var read = new ConcurrentDictionary<AssetLocation, (JToken, IAsset)>();
        var locations = wanted.ToArray();
        Threads.For(locations.Length, i =>
        {
            var location = locations[i];
            try
            {
                if (___api.Assets.TryGet(location) is { } asset) read[location] = (JToken.Parse(asset.ToText(), JsonUtil.DefaultLoadSettings), asset);
            }
            catch (Exception) { }
        });

        patches = new(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < files.Count; i++) if (parsed[i] != null) patches[files[i]] = parsed[i]!;
        targets = new(read);
    }

    static void Finalizer()
    {
        patches = null;
        targets = null;
    }

    static JsonPatch[] Read(IAsset asset, Newtonsoft.Json.JsonSerializerSettings settings) =>
        settings == null && patches != null && patches.Remove(asset, out var ready) ? ready : asset.ToObject<JsonPatch[]>(settings);

    static void ProcessPrefix(AssetLocation fileLoc, Dictionary<AssetLocation, (JToken token, IAsset asset)> ___jsonCache)
    {
        if (targets == null) return;
        fileLoc.WithPathAppendixOnce(".json");
        if (targets.Remove(fileLoc, out var ready)) ___jsonCache.TryAdd(fileLoc, ready);
    }

    static readonly AccessTools.FieldRef<ModJsonPatchLoader, Dictionary<AssetLocation, (JToken token, IAsset asset)>> jsonCacheOf =
        AccessTools.FieldRefAccess<ModJsonPatchLoader, Dictionary<AssetLocation, (JToken token, IAsset asset)>>("jsonCache");
    static readonly AccessTools.FieldRef<ModJsonPatchLoader, ICoreAPI> apiOf =
        AccessTools.FieldRefAccess<ModJsonPatchLoader, ICoreAPI>("api");
    static readonly MethodInfo listAssetLocGetEnumerator =
        AccessTools.Method(typeof(List<AssetLocation>), nameof(List<AssetLocation>.GetEnumerator));

    static readonly MethodInfo applyPatches = AccessTools.Method(typeof(ModJsonPatchLoader), nameof(ModJsonPatchLoader.ApplyPatches));

    /// <summary>A mod that does more with each file in the last loop has to get them all. What it changes before that has already happened when the loop begins.</summary>
    static bool IsRewritten => new Rewriters(applyPatches, LeavesLastLoop).Any(nameof(MikeFixConfig.SpeedUpJsonPatches)); // anew for server and client

    /// <summary>Whether a mod's version of the method is the game's from the last loop to the end. OverhaulLib, for example, only looks for patches in more places.</summary>
    internal static bool LeavesLastLoop(MethodInfo transpiler)
    {
        var (before, after) = Rewriters.BeforeAndAfter(transpiler, applyPatches);
        int from = before.FindIndex(IsLoop), theirs = after.FindIndex(IsLoop);
        return from >= 0 && theirs >= 0 && before.FindLastIndex(IsLoop) == from && after.FindLastIndex(IsLoop) == theirs
            && before.Count - from == after.Count - theirs && before.Skip(from).Zip(after.Skip(theirs)).All(pair => SafeToCreate.Same(pair.First, pair.Second));

        static bool IsLoop(CodeInstruction i) => Equals(i.operand, listAssetLocGetEnumerator);
    }

    static List<AssetLocation>.Enumerator SerializeInParallelAndSkip(List<AssetLocation> filesToSave, ModJsonPatchLoader loader)
    {
        if (!MF.Config.SpeedUpJsonPatches || filesToSave.Count <= 1 || IsRewritten) return filesToSave.GetEnumerator();
        var cache = jsonCacheOf(loader);
        var items = new List<(AssetLocation Loc, JToken Token, IAsset Asset)>(filesToSave.Count);
        foreach (var loc in filesToSave)
        {
            if (cache.TryGetValue(loc, out var entry)) items.Add((loc, entry.token, entry.asset));
        }
        var failed = new List<AssetLocation>();
        var errors = new Exception?[items.Count];
        Threads.For(items.Count, i =>
        {
            var (_, token, asset) = items[i];
            try
            {
                var sb = new StringBuilder(1024);
                using (var sw = new System.IO.StringWriter(sb))
                using (var jw = new Newtonsoft.Json.JsonTextWriter(sw))
                {
                    token.WriteTo(jw);
                }
                asset.Data = Encoding.UTF8.GetBytes(sb.ToString());
                asset.IsPatched = true;
            }
            catch (Exception e) { errors[i] = e; }
        });
        for (int i = 0; i < items.Count; i++)
        {
            if (errors[i] != null) failed.Add(items[i].Loc); // let vanilla re-run and log/increment errorCount
        }
        return failed.GetEnumerator();
    }

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var serialize = AccessTools.Method(typeof(JsonPatchPatch), nameof(SerializeInParallelAndSkip));
        int replaced = 0, serialized = 0;
        foreach (var ins in instructions)
        {
            if (ins.operand is MethodInfo { Name: nameof(IAsset.ToObject), IsGenericMethod: true } m && m.GetGenericArguments()[0] == typeof(JsonPatch[]))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(JsonPatchPatch), nameof(Read))).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else if (Equals(ins.operand, listAssetLocGetEnumerator))
            {
                serialized++;
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(ins.labels).WithBlocks(ins.blocks);
                yield return new CodeInstruction(OpCodes.Call, serialize);
            }
            else yield return ins;
        }
        if (replaced != 1 || serialized != 1) throw new InvalidOperationException($"unexpected ApplyPatches: toObject={replaced}, saveLoop={serialized}");
    }
}

/// <summary>
/// The client does one loading step per drawn frame, however short, and then waits for the screen. Other threads add steps to the same list, which isn't
/// made for that: taking many at a time without a lock lost steps or crashed the client. So both sides take turns here.
/// </summary>
internal static class LaunchTasksPatch
{
    const int BudgetMs = 40;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ClientMain), nameof(ClientMain.EnqueueGameLaunchTask)),
            prefix: new HarmonyMethod(typeof(LaunchTasksPatch), nameof(Adding)), finalizer: new HarmonyMethod(typeof(LaunchTasksPatch), nameof(Added)));
        harmony.Patch(AccessTools.Method(typeof(ClientMain), nameof(ClientMain.ExecuteMainThreadTasks)),
            prefix: new HarmonyMethod(typeof(LaunchTasksPatch), nameof(Prefix)), transpiler: new HarmonyMethod(typeof(LaunchTasksPatch), nameof(TakeWithLock)));
    }

    static void Adding(ClientMain __instance, out object? __state)
    {
        __state = null;
        if (!MF.Config.SpeedUpLaunchTasks || __instance.GameLaunchTasks is not { } tasks) return;
        Monitor.Enter(tasks);
        __state = tasks;
    }

    static void Added(object? __state)
    {
        if (__state != null) Monitor.Exit(__state);
    }

    /// <returns>False if one of our steps has closed the world, for example because a mod is missing. The game leaves it before the next frame, so nothing more may run.</returns>
    static bool Prefix(ClientMain __instance)
    {
        if (!MF.Config.SpeedUpLaunchTasks || __instance.disposed) return true;
        var tasks = __instance.GameLaunchTasks;
        long started = Stopwatch.GetTimestamp();
        Action? last = null;
        while (!__instance.disposed && Stopwatch.GetElapsedTime(started).TotalMilliseconds < BudgetMs)
        {
            lock (tasks)
            {
                // A step that has put itself back waits for another thread: once per frame is enough.
                if (!tasks.TryPeek(out var next) || next.Action.Equals(last)) break;
                last = tasks.Dequeue().Action;
            }
            last(); // without the lock: a step may wait for a thread that wants to add one
        }
        return !__instance.disposed;
    }

    /// <summary>The game's own step, after ours.</summary>
    static ClientTask Take(Queue<ClientTask> tasks)
    {
        if (!MF.Config.SpeedUpLaunchTasks) return tasks.Dequeue();
        lock (tasks) return tasks.Dequeue();
    }

    static IEnumerable<CodeInstruction> TakeWithLock(IEnumerable<CodeInstruction> instructions)
    {
        var list = AccessTools.Field(typeof(ClientMain), nameof(ClientMain.GameLaunchTasks));
        var dequeue = AccessTools.Method(typeof(Queue<ClientTask>), nameof(Queue<ClientTask>.Dequeue));
        var code = instructions.ToList();
        int replaced = 0;
        for (int i = 1; i < code.Count; i++)
        {
            if (!code[i].Calls(dequeue) || !code[i - 1].LoadsField(list)) continue;
            (code[i].opcode, code[i].operand) = (OpCodes.Call, AccessTools.Method(typeof(LaunchTasksPatch), nameof(Take)));
            replaced++;
        }
        if (replaced != 1) throw new InvalidOperationException($"unexpected ExecuteMainThreadTasks: {replaced} places take a loading step");
        return code;
    }
}

/// <summary>
/// With optimizeRamMode 2 the client compacts its memory when ten minutes have passed since the last time.
/// "Never" counts as when the computer was started, so it also does so, for seconds, on entering the world.
/// </summary>
internal static class EntryCompactionPatch
{
    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Constructor(AccessTools.TypeByName("Vintagestory.Client.NoObf.SystemCompressChunks"), [typeof(ClientMain)]),
            postfix: new HarmonyMethod(typeof(EntryCompactionPatch), nameof(Postfix)));

    static void Postfix(ref int ___lastCompactionTime)
    {
        if (MF.Config.SkipCompactionOnEntry) ___lastCompactionTime = Environment.TickCount / 1000;
    }
}
