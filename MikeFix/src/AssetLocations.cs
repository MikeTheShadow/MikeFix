using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.ServerMods.NoObf;

namespace MikeFix;

/// <summary>
/// Eliminates contention and overhead from <see cref="string.Intern"/> in <see cref="AssetLocation"/> and
/// other loading hot paths. Domains (~100 unique strings) are cached per thread and backed by a concurrent
/// table of interned strings (avoiding Substring allocations and global locks); paths use a thread-local
/// deduplication cache without touching CoreCLR's permanent intern pool; already-lowercase ASCII strings
/// skip <see cref="string.ToLowerInvariant"/>.
/// </summary>
internal static class AssetLocationPatch
{
    const int DomainSlots = 64;
    const int PathSlots = 4096;
    const int SmallSlots = 4096;

    static readonly ConcurrentDictionary<string, string> internedDomains = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> domainLookup =
        internedDomains.GetAlternateLookup<ReadOnlySpan<char>>();

    [ThreadStatic] static string?[]? localDomains;
    [ThreadStatic] static string?[]? localPaths;
    [ThreadStatic] static string?[]? localSmall;

    static readonly MethodInfo stringIntern = AccessTools.Method(typeof(string), nameof(string.Intern), [typeof(string)]);

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(AssetLocation), "ResolveToDomainAndPath"),
            prefix: new HarmonyMethod(typeof(AssetLocationPatch), nameof(ResolvePrefix)));
        harmony.Patch(AccessTools.Method(typeof(AssetLocation), nameof(AssetLocation.Create), [typeof(string), typeof(string)]),
            prefix: new HarmonyMethod(typeof(AssetLocationPatch), nameof(CreatePrefix)));
        harmony.Patch(AccessTools.Constructor(typeof(AssetLocation), [typeof(string), typeof(string)]),
            transpiler: new HarmonyMethod(typeof(AssetLocationPatch), nameof(DomainInternTranspiler)));
        harmony.Patch(AccessTools.PropertySetter(typeof(AssetLocation), nameof(AssetLocation.Domain)),
            prefix: new HarmonyMethod(typeof(AssetLocationPatch), nameof(SetDomainPrefix)));

        harmony.Patch(AccessTools.Method(typeof(BlockType), nameof(BlockType.GetCreativeTabs)),
            transpiler: new HarmonyMethod(typeof(AssetLocationPatch), nameof(SmallInternTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(ResolvedVariant), nameof(ResolvedVariant.AddCodePart)),
            transpiler: new HarmonyMethod(typeof(AssetLocationPatch), nameof(SmallInternTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(TreeAttribute), nameof(TreeAttribute.FromBytes), [typeof(BinarySpanReader).MakeByRefType()]),
            transpiler: new HarmonyMethod(typeof(AssetLocationPatch), nameof(SmallInternTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(TreeAttribute), nameof(TreeAttribute.GetString), [typeof(string), typeof(string)]),
            transpiler: new HarmonyMethod(typeof(AssetLocationPatch), nameof(PathDedupTranspiler)));
    }

    internal static bool IsLowerAscii(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c >= 128 || (uint)(c - 'A') <= ('Z' - 'A')) return false;
        }
        return true;
    }

    internal static string InternDomain(string domain)
    {
        if (!MF.Config.SpeedUpAssetLocations) return string.Intern(domain);
        var cache = localDomains ??= new string?[DomainSlots];
        ref var slot = ref cache[domain.GetHashCode() & (DomainSlots - 1)];
        if (string.Equals(slot, domain, StringComparison.Ordinal)) return slot!;
        return slot = internedDomains.GetOrAdd(domain, static d => string.Intern(d));
    }

    internal static string InternDomain(ReadOnlySpan<char> span)
    {
        var cache = localDomains ??= new string?[DomainSlots];
        ref var slot = ref cache[string.GetHashCode(span) & (DomainSlots - 1)];
        if (slot != null && slot.AsSpan().SequenceEqual(span)) return slot;
        if (domainLookup.TryGetValue(span, out var existing)) return slot = existing;
        string created = span.ToString();
        return slot = internedDomains.GetOrAdd(created, static d => string.Intern(d));
    }

    internal static string DedupPath(string path)
    {
        if (!MF.Config.SpeedUpAssetLocations) return string.Intern(path);
        var cache = localPaths ??= new string?[PathSlots];
        ref var slot = ref cache[path.GetHashCode() & (PathSlots - 1)];
        if (string.Equals(slot, path, StringComparison.Ordinal)) return slot!;
        return slot = path;
    }

    internal static string DedupPath(ReadOnlySpan<char> span)
    {
        var cache = localPaths ??= new string?[PathSlots];
        ref var slot = ref cache[string.GetHashCode(span) & (PathSlots - 1)];
        if (slot != null && slot.AsSpan().SequenceEqual(span)) return slot;
        return slot = span.ToString();
    }

    /// <summary>Still returns the true interned string, using a thread-local cache to skip the global lock on hits.</summary>
    internal static string InternSmall(string str)
    {
        if (!MF.Config.SpeedUpAssetLocations) return string.Intern(str);
        var cache = localSmall ??= new string?[SmallSlots];
        ref var slot = ref cache[str.GetHashCode() & (SmallSlots - 1)];
        if (string.Equals(slot, str, StringComparison.Ordinal)) return slot!;
        return slot = string.Intern(str);
    }

    internal static bool ResolvePrefix(string domainAndPath, out string? domain, out string path)
    {
        if (!MF.Config.SpeedUpAssetLocations || domainAndPath == null)
        {
            domain = null;
            path = null!;
            return true;
        }
        if (!IsLowerAscii(domainAndPath)) domainAndPath = domainAndPath.ToLowerInvariant();
        int colon = domainAndPath.IndexOf(':');
        if (colon < 0)
        {
            domain = null;
            path = DedupPath(domainAndPath);
        }
        else
        {
            domain = InternDomain(domainAndPath.AsSpan(0, colon));
            path = DedupPath(domainAndPath.AsSpan(colon + 1));
        }
        return false;
    }

    static bool CreatePrefix(string domainAndPath, string defaultDomain, ref AssetLocation __result)
    {
        if (!MF.Config.SpeedUpAssetLocations || domainAndPath == null) return true;
        if (domainAndPath.IndexOf(':') < 0)
        {
            string lower = IsLowerAscii(domainAndPath) ? domainAndPath : domainAndPath.ToLowerInvariant();
            __result = new AssetLocation(defaultDomain, DedupPath(lower));
            return false;
        }
        __result = new AssetLocation(domainAndPath);
        return false;
    }

    static bool SetDomainPrefix(string? value, ref string? ___domain)
    {
        if (!MF.Config.SpeedUpAssetLocations) return true;
        if (value == null) ___domain = null;
        else ___domain = InternDomain(IsLowerAscii(value) ? value : value.ToLowerInvariant());
        return false;
    }

    static IEnumerable<CodeInstruction> DomainInternTranspiler(IEnumerable<CodeInstruction> instructions) =>
        ReplaceIntern(instructions, AccessTools.Method(typeof(AssetLocationPatch), nameof(InternDomain), [typeof(string)]));

    static IEnumerable<CodeInstruction> SmallInternTranspiler(IEnumerable<CodeInstruction> instructions) =>
        ReplaceIntern(instructions, AccessTools.Method(typeof(AssetLocationPatch), nameof(InternSmall), [typeof(string)]));

    static IEnumerable<CodeInstruction> PathDedupTranspiler(IEnumerable<CodeInstruction> instructions) =>
        ReplaceIntern(instructions, AccessTools.Method(typeof(AssetLocationPatch), nameof(DedupPath), [typeof(string)]));

    static IEnumerable<CodeInstruction> ReplaceIntern(IEnumerable<CodeInstruction> instructions, MethodInfo replacement)
    {
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, stringIntern))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, replacement).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced == 0) throw new InvalidOperationException("expected at least 1 string.Intern call");
    }
}
