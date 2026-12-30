using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;

namespace MikeFix;

/// <summary>
/// Says in the log where a feature leaves its part to the game because another mod changes the same code. Without that, all one sees is that
/// something is still slow. The checks run often and on any thread, so they only leave a note here, and a timer writes it. Every
/// reason is written once per start of the game, as the log is a new one then too.
/// </summary>
internal static class StepAside
{
    public const int EveryMs = 10_000;

    static readonly ConcurrentDictionary<string, bool> noted = new();
    static readonly ConcurrentQueue<string> waiting = new();
    static readonly ConcurrentDictionary<(string Setting, MethodBase Method), bool> patched = new();

    /// <summary>Not for a feature that the player has switched off.</summary>
    static bool Wanted(string setting) => MF.Config.LogWhenSteppingAside && AccessTools.Field(typeof(MikeFixConfig), setting)?.GetValue(MF.Config) is not false;

    /// <param name="setting">Which setting switches the feature on.</param>
    /// <param name="where">If only some cases are affected, which.</param>
    public static void Note(string setting, MethodBase method, IEnumerable<string> mods, string where = "")
    {
        if (!Wanted(setting)) return;
        string who = string.Join(", ", mods.Distinct().Order());
        if (who.Length > 0) Add($"{setting} steps aside{where}, because {KnownCode.Name(method)} is changed by: {who}. The game does that part alone, which can be slower");
    }

    /// <summary>For mods that rewrite the method, named by the file their code is in.</summary>
    public static void Note(string setting, MethodBase method, IEnumerable<MethodInfo> transpilers, string where = "")
    {
        var files = transpilers.Select(t => t.DeclaringType?.Assembly.GetName().Name ?? "unknown").ToArray();
        foreach (var file in files) OtherMods.Keep(setting, KnownCode.Name(method), file, file, OtherMods.Answer.InTheWay);
        Note(setting, method, files, where);
    }

    /// <summary>For a method that any mod has patched, looked at once, as some checks run for every block. A mod that only looks through the code and leaves it as it is, is left out if there are others.</summary>
    /// <param name="only">If not all that have patched it matter.</param>
    public static void NotePatched(string setting, MethodBase method, string where = "", string[]? only = null)
    {
        if (!MF.Config.CompatCommand && !Wanted(setting)) return; // nobody asks
        if (patched.ContainsKey((setting, method)) || Harmony.GetPatchInfo(method) is not { } info || !patched.TryAdd((setting, method), true)) return;
        var rewriting = new Rewriters(method).Now;
        var changing = info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Concat(info.Transpilers.Where(p => rewriting.Contains(p.PatchMethod)))
            .Select(p => p.owner).Where(o => GameCode.IsOther(o) && only?.Contains(o) != false).ToArray();
        if (changing.Length == 0) changing = only ?? GameCode.OtherOwners([method]);
        foreach (var owner in changing) OtherMods.Keep(setting, KnownCode.Name(method), owner, OtherMods.FileOf(info, owner), OtherMods.Answer.InTheWay);
        Note(setting, method, changing, where);
    }

    /// <summary>For code of the game that the feature wasn't written for.</summary>
    public static void NoteUnknown(string setting, MethodBase method)
    {
        if (Wanted(setting)) Add($"{setting} steps aside, because this version of the game has other code in {KnownCode.Name(method)}. The game does that part alone, which can be slower");
    }

    /// <summary>For the opposite: a feature that stays on although another mod is there.</summary>
    public static void Say(string setting, string line)
    {
        if (Wanted(setting)) Add(line);
    }

    /// <summary>What was found in the world before doesn't count in this one. Nothing is written twice.</summary>
    public static void WorldStarts() => patched.Clear();

    static void Add(string line)
    {
        if (noted.TryAdd(line, true)) waiting.Enqueue(line);
    }

    public static void Write(ILogger log)
    {
        while (waiting.TryDequeue(out var line)) log.Notification("{0}", line);
    }

    /// <summary>For tests.</summary>
    internal static void Forget()
    {
        noted.Clear();
        patched.Clear();
        waiting.Clear();
    }
}
