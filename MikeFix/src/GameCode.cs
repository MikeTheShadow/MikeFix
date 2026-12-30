using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;

namespace MikeFix;

/// <summary>
/// Methods of the game that one of our features replaces or no longer calls. If any other mod has patched one of them, the
/// feature stays off in that world, so that the other mod's change takes effect. The same if the game's own code isn't what the
/// feature was written for (<see cref="KnownCode"/>). Asked when the methods are first needed,
/// because mods may patch until then.
/// </summary>
/// <param name="allow">Whether the feature knows what the mod with this id has made of the method, and does the same. Without it, no mod may have patched any.</param>
internal sealed class GameCode(string what, Func<MethodBase[]> methods, System.Func<MethodBase, string, bool>? allow = null)
{
    readonly ConditionalWeakTable<ICoreAPI, StrongBox<bool>> answers = new();

    internal MethodBase[] Methods => methods();

    public bool IsUnchanged(ICoreAPI world) => answers.GetValue(world, _ =>
    {
        var others = OtherOwners(methods(), allow);
        foreach (var owner in others) OtherMods.Keep(what, string.Join(", ", methods().Where(m => OtherOwners([m], allow).Contains(owner)).Select(KnownCode.Name).Distinct()), owner, null, OtherMods.Answer.InTheWay);
        if (others.Length > 0) world.Logger.Notification("[MikeFix] {0} by the game alone, because another mod changes that: {1}", what, string.Join(", ", others));
        var unknown = methods().Where(m => !KnownCode.Knows(m)).Select(KnownCode.Name).ToArray();
        if (unknown.Length > 0) world.Logger.Notification("[MikeFix] {0} by the game alone, because this version of it has other code in {1}", what, string.Join(", ", unknown));
        return new StrongBox<bool>(others.Length == 0 && unknown.Length == 0);
    }).Value;

    internal static string[] OtherOwners(MethodBase[] methods, System.Func<MethodBase, string, bool>? allow = null) =>
        [.. methods.SelectMany(m => (Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>()).Where(o => IsOther(o) && allow?.Invoke(m, o) != true)).Distinct()];

    internal static bool IsOther(string owner) => !owner.StartsWith("mikefix", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The same question for methods that are called without a world at hand. Asked again every second, as mods may patch at any time.</summary>
/// <param name="setting">The setting of the feature that asks, for the line in the log.</param>
internal sealed class GameMethod(string setting, params MethodBase[] methods)
{
    internal string Setting => setting;
    internal MethodBase[] Methods => methods;

    long askAgain = long.MinValue;
    bool unchanged;

    public bool IsUnchanged
    {
        get
        {
            long now = Environment.TickCount64;
            if (now >= Volatile.Read(ref askAgain))
            {
                bool all = true;
                foreach (var method in methods)
                {
                    if (OtherMods.InTheWay(setting, method) is { Length: > 0 } others) StepAside.Note(setting, method, others);
                    else if (!KnownCode.Knows(method)) StepAside.NoteUnknown(setting, method);
                    else continue;
                    all = false;
                }
                unchanged = all;
                Volatile.Write(ref askAgain, now + 1000);
            }
            return unchanged;
        }
    }
}

/// <summary>
/// Other mods that rewrite a method in which one of our features hands out less than the game does. What they added may need the rest. Mods that only go through
/// the method and leave it as it is don't count. Asked again every second, as mods may patch at any time.
/// </summary>
internal sealed class Rewriters(MethodBase method, System.Func<MethodInfo, bool>? harmless = null)
{
    static readonly ConcurrentDictionary<(MethodInfo Transpiler, MethodBase Method), bool> answers = new();
    long askAgain = long.MinValue;
    MethodInfo[] found = [];

    public MethodBase Method => method;

    public MethodInfo[] Now
    {
        get
        {
            long now = Environment.TickCount64;
            if (now >= Volatile.Read(ref askAgain))
            {
                found = [.. (Harmony.GetPatchInfo(method)?.Transpilers ?? Enumerable.Empty<Patch>()).Select(p => p.PatchMethod)
                    .Where(t => t.DeclaringType?.Assembly != typeof(Rewriters).Assembly && answers.GetOrAdd((t, method), a => Changes(a.Transpiler, a.Method)))];
                Volatile.Write(ref askAgain, now + 1000);
            }
            return found;
        }
    }

    /// <summary>Whether there are any. Then the feature with this setting steps aside, which the log says.</summary>
    public bool Any(string setting)
    {
        var now = Now;
        if (now.Length > 0) now = [.. now.Where(t => !IsHarmless(t) && !OtherMods.IsIgnored(setting, method, t))];
        if (now.Length > 0) StepAside.Note(setting, method, now);
        return now.Length > 0;
    }

    bool IsHarmless(MethodInfo transpiler)
    {
        try { return harmless?.Invoke(transpiler) == true; }
        catch (Exception) { return false; } // can't tell
    }

    static bool Changes(MethodInfo transpiler, MethodBase method)
    {
        try
        {
            var (before, after) = BeforeAndAfter(transpiler, method);
            return before.Count != after.Count || !before.Zip(after).All(pair => SafeToCreate.Same(pair.First, pair.Second));
        }
        catch (Exception) { return true; } // can't tell
    }

    /// <summary>The game's code of a method and what a mod makes of it, whatever the others do.</summary>
    internal static (List<CodeInstruction> Before, List<CodeInstruction> After) BeforeAndAfter(MethodInfo transpiler, MethodBase method)
    {
        var before = PatchProcessor.GetOriginalInstructions(method, out var generator);
        // The arguments as Harmony hands them over. A mod may change the instructions it is given, so it gets its own.
        var given = transpiler.GetParameters().Select(p => p.ParameterType == typeof(ILGenerator) ? generator : typeof(MethodBase).IsAssignableFrom(p.ParameterType) ? method
            : (object)before.Select(i => new CodeInstruction(i) { labels = [.. i.labels], blocks = [.. i.blocks.Select(b => new ExceptionBlock(b.blockType, b.catchType))] }).ToList()).ToArray();
        return (before, ((IEnumerable<CodeInstruction>)transpiler.Invoke(null, given)!).ToList());
    }
}
