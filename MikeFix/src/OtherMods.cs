using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace MikeFix;

/// <summary>
/// For a feature that a player may let ignore other mods. Without this, it always leaves its part to the game if another mod changes the same code. Not for
/// features that make, load or save the world: a mistake there would stay.
/// </summary>
/// <param name="risk">What can go wrong, for the player who is about to do it.</param>
[AttributeUsage(AttributeTargets.Field)]
public sealed class IgnorableAttribute(string risk) : Attribute
{
    public string Risk { get; } = risk;
    /// <summary>In multiplayer, client and server each do this, so each has to ignore the mod.</summary>
    public bool BothSides { get; init; }
}

/// <summary>
/// Which patches of other mods keep a feature from doing its part. Two kinds don't: those that have been compared with it (<see cref="CheckedMods"/>), and
/// those the player has chosen to ignore (<see cref="MikeFixConfig.IgnorePatchesFrom"/>). Everything found is kept for the command that lists it.
/// </summary>
internal static class OtherMods
{
    internal enum Answer { InTheWay, Checked, Ignored }

    /// <param name="Feature">The setting, or a few words for features that don't have the one name.</param>
    /// <param name="Owner">Who the patch belongs to: a name the mod has made up, or that of its file.</param>
    /// <param name="Assembly">The file its code is in, if it could be found.</param>
    internal sealed record Finding(string Feature, string Method, string Owner, string? Assembly, Answer Answer);

    /// <param name="Id">The mod's id, as in its modinfo.json.</param>
    internal sealed record Installed(string Id, string Name, string Version);

    static readonly ConcurrentDictionary<(string Feature, string Method, string Owner), Finding> findings = new();
    static readonly ConcurrentDictionary<(string Module, int Token), MethodInfo?> patchMethods = new();
    /// <summary>By the name of the file with their code. Only names, as mods belong to a world.</summary>
    static volatile Dictionary<string, Installed> installed = [];

    public static IReadOnlyList<Finding> Findings => [.. findings.Values];

    public static void WorldStarts(ICoreAPI api) => WorldStarts(ModsOf(api));

    /// <summary>In singleplayer the server comes first, and doesn't know the mods that only a client has.</summary>
    public static void ClientJoins(ICoreAPI api) => ClientJoins(ModsOf(api));

    internal static void ClientJoins(Dictionary<string, Installed> mods)
    {
        var all = new Dictionary<string, Installed>(installed);
        foreach (var (file, mod) in mods) all[file] = mod;
        installed = all;
    }

    static Dictionary<string, Installed> ModsOf(ICoreAPI api)
    {
        var now = new Dictionary<string, Installed>();
        foreach (var mod in api.ModLoader.Mods)
            foreach (var system in mod.Systems)
                if (system.GetType().Assembly.GetName().Name is { } file && mod.Info is { ModID: { } id } info) now[file] = new(id, info.Name ?? id, info.Version ?? "");
        return now;
    }

    internal static void WorldStarts(Dictionary<string, Installed> mods)
    {
        installed = mods;
        findings.Clear();
        StepAside.WorldStarts();
        CompatTalk.WorldStarts();
    }

    public static Installed? ModOf(string? assembly) => assembly != null && installed.TryGetValue(assembly, out var mod) ? mod : null;

    public static IgnorableAttribute? Ignorable(string feature) => typeof(MikeFixConfig).GetField(feature)?.GetCustomAttribute<IgnorableAttribute>();

    /// <summary>The owners of patches on a method that this feature has to make way for.</summary>
    /// <param name="harmless">Patches that this feature can deal with.</param>
    public static string[] InTheWay(string feature, MethodBase method, System.Func<MethodInfo, bool>? harmless = null)
    {
        if (Harmony.GetPatchInfo(method) is not { } info) return [];
        var others = All(info).Where(p => GameCode.IsOther(p.Patch.owner)).ToList();
        if (others.Count == 0) return [];
        var found = new List<string>();
        foreach (var theirs in others.GroupBy(p => p.Patch.owner))
        {
            var patches = theirs.Select(p => (p.Kind, Method: MethodOf(p.Patch))).ToList();
            if (harmless != null && patches.All(p => p.Method != null && harmless(p.Method))) continue;
            var file = patches.Select(p => p.Method?.DeclaringType?.Assembly.GetName().Name).FirstOrDefault(n => n != null);
            var answer = MF.Config.AcceptCheckedMods && (CheckedMods.Accepts(feature, method, theirs.Key, patches) 
                    // A turn that is taken as late as ours starts could come after it.
                    || theirs.All(p => p.Kind != HarmonyPatchType.Prefix || p.Patch.priority > Priority.Last) && CheckedMods.OnlyWaits(feature, theirs.Key, patches.Select(p => p.Method))) ? Answer.Checked
                : patches.All(p => p.Method != null) && IsIgnored(feature, theirs.Key, file) ? Answer.Ignored : Answer.InTheWay;
            Keep(feature, KnownCode.Name(method), theirs.Key, file, answer);
            if (answer == Answer.InTheWay) found.Add(theirs.Key);
        }
        return [.. found];
    }

    /// <summary>The same for a mod that rewrites a method, where only that is looked at.</summary>
    public static bool IsIgnored(string feature, MethodBase method, MethodInfo rewriter)
    {
        if (MF.Config.IgnorePatchesFrom is not { Length: > 0 }) return false;
        string? file = rewriter.DeclaringType?.Assembly.GetName().Name;
        var owner = Harmony.GetPatchInfo(method)?.Transpilers.FirstOrDefault(p => MethodOf(p) == rewriter)?.owner;
        if (!IsIgnored(feature, owner, file)) return false;
        Keep(feature, KnownCode.Name(method), file ?? owner!, file, Answer.Ignored);
        return true;
    }

    static bool IsIgnored(string feature, string? owner, string? file)
    {
        if (MF.Config.IgnorePatchesFrom is not { Length: > 0 } entries || Ignorable(feature) == null) return false;
        var id = ModOf(file)?.Id;
        return entries.Any(e => e != null && Split(e) is var (name, only) && (only == null || Same(only, feature)) && (Same(name, owner) || Same(name, id)));
    }

    static bool Same(string a, string? b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    /// <summary>"mod" or "mod:feature". The names some mods give their patches have a colon too, so only what is the name of a setting counts as a feature.</summary>
    internal static (string Name, string? Feature) Split(string entry)
    {
        entry = entry.Trim();
        int colon = entry.LastIndexOf(':');
        return colon > 0 && FeatureNamed(entry[(colon + 1)..].Trim()) is { } feature ? (entry[..colon].Trim(), feature) : (entry, null);
    }

    internal static string? FeatureNamed(string name) => typeof(MikeFixConfig).GetFields().FirstOrDefault(f => f.IsPublic && !f.IsStatic && Same(f.Name, name))?.Name;

    public static void Keep(string feature, string method, string owner, string? file, Answer answer)
    {
        var finding = new Finding(feature, method, owner, file, answer);
        if (findings.TryGetValue((feature, method, owner), out var before) && before == finding) return;
        findings[(feature, method, owner)] = finding;
        if (answer == Answer.Checked) StepAside.Say(feature, $"{feature} stays on although {method} is changed by: {owner}. That change has been checked, both work together");
        if (answer == Answer.Ignored) StepAside.Say(feature, $"{feature} stays on although {method} is changed by: {owner}. IgnorePatchesFrom says so. If something is wrong there, remove that entry first");
    }

    /// <summary>What is wrong with the entries of <see cref="MikeFixConfig.IgnorePatchesFrom"/>, if anything.</summary>
    public static IEnumerable<string> Mistakes(string[]? entries)
    {
        if (entries is not { Length: > 0 }) yield break;
        var owners = new Lazy<HashSet<string>>(() => new(Harmony.GetAllPatchedMethods().ToList().SelectMany(m => Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>()), StringComparer.OrdinalIgnoreCase));
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var (name, feature) = Split(entry);
            if (feature != null && Ignorable(feature) == null) yield return $"IgnorePatchesFrom has \"{entry}\", but {feature} always makes way for other mods";
            else if (!installed.Values.Any(m => Same(name, m.Id)) && !owners.Value.Contains(name)) yield return $"IgnorePatchesFrom has \"{entry}\", but no such mod changes anything here";
        }
    }

    /// <summary>The file with the code of what somebody has patched here.</summary>
    public static string? FileOf(HarmonyLib.Patches info, string owner) =>
        All(info).Where(p => p.Patch.owner == owner).Select(p => MethodOf(p.Patch)?.DeclaringType?.Assembly.GetName().Name).FirstOrDefault(n => n != null);

    static IEnumerable<(HarmonyPatchType Kind, Patch Patch)> All(HarmonyLib.Patches info) =>
        info.Prefixes.Select(p => (HarmonyPatchType.Prefix, p)).Concat(info.Postfixes.Select(p => (HarmonyPatchType.Postfix, p)))
            .Concat(info.Transpilers.Select(p => (HarmonyPatchType.Transpiler, p))).Concat(info.Finalizers.Select(p => (HarmonyPatchType.Finalizer, p)));

    static readonly AccessTools.FieldRef<Patch, string> moduleOf = AccessTools.FieldRefAccess<Patch, string>("moduleGUID");
    static readonly AccessTools.FieldRef<Patch, int> tokenOf = AccessTools.FieldRefAccess<Patch, int>("methodToken");

    /// <summary>Harmony goes through all loaded files for this each time, and some checks run every second.</summary>
    static MethodInfo? MethodOf(Patch patch) => patchMethods.GetOrAdd((moduleOf(patch), tokenOf(patch)), _ =>
    {
        try { return patch.PatchMethod; }
        catch (Exception) { return null; } // counts as one that nobody has checked
    });
}
