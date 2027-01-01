using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Alone, after all others: it applies every patch of the mod at once.</summary>
[CollectionDefinition("installed game", DisableParallelization = true)]
public class InstalledGame;

[Collection("installed game")]
public class InstalledGameTests
{
    static readonly BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

    static void RemoveOurs()
    {
        foreach (var owner in Harmony.GetAllPatchedMethods().ToList().SelectMany(m => Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>()).Where(o => o.StartsWith("mikefix")).Distinct().ToList())
            new Harmony(owner).UnpatchAll(owner);
    }

    static string List([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "../MikeFix/known-game-code.txt");

    /// <summary>
    /// Fields of the game are looked up when a class is used for the first time, which can be long after the start: with 1.23.0-rc.1, a list that holds something else than before
    /// stopped the server once land was asked for.
    /// </summary>
    [Fact]
    public void Every_class_finds_the_fields_it_uses()
    {
        var wrong = typeof(Patches).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters && t.TypeInitializer != null).Select(type =>
        {
            try { RuntimeHelpers.RunClassConstructor(type.TypeHandle); return null; }
            catch (TypeInitializationException e) { return $"{type}: {e.GetBaseException().Message} ({e.InnerException?.Message})"; }
        }).Where(e => e != null);
        Assert.Empty(wrong);
    }

    /// <summary>
    /// Harmony hands over a field of the game (<c>___name</c>) without looking at its type. In 1.23, <c>lastCompactionTime</c> became a long of milliseconds, and SkipCompactionOnEntry went on
    /// writing seconds into half of it, which did nothing.
    /// </summary>
    [Fact]
    public void Every_field_handed_to_a_patch_has_the_type_it_expects()
    {
        foreach (var type in new[] { typeof(Vintagestory.Server.ServerMain), typeof(Vintagestory.GameContent.BlockEntityMicroBlock), typeof(Vintagestory.ServerMods.GenDeposits) }) RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        RemoveOurs();
        try
        {
            var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
            foreach (var (name, apply) in ((string Name, Action<Harmony, ILogger> Apply)[])AccessTools.Field(typeof(Patches), "features").GetValue(null)!) apply(new Harmony("mikefix." + name.Replace(' ', '-')), log);
            int looked = 0;
            var wrong = new List<string>();
            foreach (var method in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(method)!;
                foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers).Where(p => p.owner.StartsWith("mikefix")))
                {
                    void Look(string what, Type? real, ParameterInfo p)
                    {
                        looked++;
                        var ours = p.ParameterType.IsByRef ? p.ParameterType.GetElementType()! : p.ParameterType;
                        // Another view of an object is fine as long as it is only read.
                        if (real == null || real != ours && (real.IsValueType || ours.IsValueType || p.ParameterType.IsByRef || !ours.IsAssignableFrom(real) && !real.IsAssignableFrom(ours)))
                            wrong.Add($"{patch.PatchMethod.DeclaringType!.Name}.{patch.PatchMethod.Name}: {what} is {real?.ToString() ?? "missing"}, not {ours}");
                    }
                    foreach (var p in patch.PatchMethod.GetParameters())
                    {
                        if (p.Name!.StartsWith("___")) Look(KnownCode.Name(method) + " " + p.Name, AccessTools.Field(method.DeclaringType, p.Name[3..])?.FieldType, p);
                        else if (method.GetParameters().FirstOrDefault(x => x.Name == p.Name) is { } its) Look(KnownCode.Name(method) + " " + p.Name, its.ParameterType.IsByRef ? its.ParameterType.GetElementType() : its.ParameterType, p);
                    }
                }
            }
            Assert.True(looked > 100, $"{looked}");
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally { RemoveOurs(); }
    }

    /// <summary>What .NET copies into what while it compiles, in its own words.</summary>
    sealed class Copies : EventListener
    {
        public readonly ConcurrentDictionary<(string Copied, string Into), bool> Seen = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1000);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName?.StartsWith("MethodJitInliningSucceeded") != true) return;
            string Get(string name) => e.Payload![e.PayloadNames!.IndexOf(name)]?.ToString() ?? "";
            Seen[($"{Get("InlineeNamespace")}::{Get("InlineeName")}/{Parameters(Get("InlineeNameSignature"))}", Get("InlinerName"))] = true;
        }

        /// <summary>How many a signature such as "instance void (class System.String,int32)" has.</summary>
        static int Parameters(string signature)
        {
            int start = signature.IndexOf('(') + 1, end = signature.LastIndexOf(')'), depth = 0, count = end > start ? 1 : 0;
            for (int i = start; i < end; i++)
            {
                if (signature[i] is '<' or '[' or '(') depth++;
                else if (signature[i] is '>' or ']' or ')') depth--;
                else if (signature[i] == ',' && depth == 0) count++;
            }
            return count;
        }
    }

    /// <summary>
    /// A method is compiled anew the moment it is patched. Small methods it calls may be copied into it then, and a patch that they get later is never run there: in the first version of
    /// PutAwayClutterMeshes, one of its patches did nothing in the game, and no test noticed. So patch what is called before its caller, or name it in Patches.CalledEarly.
    /// </summary>
    [Fact]
    public void No_patched_method_is_copied_into_one_that_was_patched_before()
    {
        foreach (var type in new[] { typeof(Vintagestory.Server.ServerMain), typeof(Vintagestory.GameContent.BlockEntityMicroBlock), typeof(Vintagestory.ServerMods.GenDeposits) }) RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        RemoveOurs();
        using var copies = new Copies();
        try
        {
            var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
            Assert.True(Patches.KeepCalledApart(), "MonoMod has changed");
            foreach (var (name, apply) in ((string Name, Action<Harmony, ILogger> Apply)[])AccessTools.Field(typeof(Patches), "features").GetValue(null)!) apply(new Harmony("mikefix." + name.Replace(' ', '-')), log);
            Assert.True(SpinWait.SpinUntil(() => copies.Seen.Count > 1000, 10_000), $"{copies.Seen.Count}"); // they come a little later
            Thread.Sleep(1000);
            var patched = Harmony.GetAllPatchedMethods().Select(m => $"{m.DeclaringType!.FullName}::{m.Name}/{m.GetParameters().Length}").ToHashSet();
            var late = copies.Seen.Keys.Where(c => patched.Contains(c.Copied) && c.Into.Contains("_Patch")).Select(c => $"{c.Copied} is part of {c.Into}").ToList();
            Assert.True(late.Count == 0, string.Join("\n", late));
        }
        finally { RemoveOurs(); }
    }

    /// <summary>
    /// With MIKEFIX_LEARN_GAME=1 this adds the code of the installed game to the list instead. Only do that after comparing each
    /// replacement with the new code: the list says that this has been done. MIKEFIX_LEARN_GAME=Class.Method,Class.Method adds only those, also while other features
    /// don't fit yet, and MIKEFIX_LEARN_GAME=? lists what is missing.
    /// </summary>
    [Fact]
    public void Every_feature_fits_the_installed_game()
    {
        // As in the game, where all of these are loaded before any mod.
        foreach (var type in new[] { typeof(Vintagestory.Server.ServerMain), typeof(Vintagestory.GameContent.BlockEntityMicroBlock), typeof(Vintagestory.ServerMods.GenDeposits) }) RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        RemoveOurs(); // what other tests have left
        string learn = Environment.GetEnvironmentVariable("MIKEFIX_LEARN_GAME") ?? "";
        string[]? only = learn is "" or "1" ? null : learn.Split(',');
        try
        {
            // Without the check, to find out what there is to know.
            var harmony = new Harmony("mikefix");
            var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
            var features = ((string Name, Action<Harmony, ILogger> Apply)[])AccessTools.Field(typeof(Patches), "features").GetValue(null)!;
            foreach (var (name, apply) in features)
            {
                try { apply(new Harmony("mikefix." + name.Replace(' ', '-')), log); }
                catch (Exception) when (only != null) { }
            }
            var replaced = features.SelectMany(f => Patches.ReplacedBy("mikefix." + f.Name.Replace(' ', '-')));
            var relied = typeof(Patches).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters).SelectMany(t => t.GetFields(statics)).SelectMany(f =>
            {
                if (f.FieldType != typeof(GameCode) && f.FieldType != typeof(GameMethod)) return [];
                try { return f.GetValue(null) is GameCode code ? code.Methods : ((GameMethod)f.GetValue(null)!).Methods; }
                catch (TypeInitializationException) when (only != null) { return []; }
            });
            var methods = replaced.Concat(relied).Distinct().Where(KnownCode.IsOfGame).ToList();
            Assert.True(methods.Count > 80, $"{methods.Count}");
            if (learn == "?") Assert.Fail(string.Join("\n", methods.Where(m => !KnownCode.Knows(m)).Select(m => "unknown " + KnownCode.Name(m))));
            if (only != null)
            {
                Assert.All(only, name => Assert.Contains(methods, m => KnownCode.Name(m) == name));
                methods = [.. methods.Where(m => only.Contains(KnownCode.Name(m)))];
            }
            if (learn != "")
                File.WriteAllLines(List(), File.ReadAllLines(List()).Concat(methods.Select(KnownCode.Line)).Distinct().Order(StringComparer.Ordinal).ToList()); // all of it first: if one can't be read, the list stays as it was
            else Assert.Empty(methods.Where(m => !KnownCode.Knows(m)).Select(KnownCode.Line));
            if (only != null) return;
            Assert.Contains(methods, m => m.DeclaringType?.DeclaringType?.Name == "BlockToolMold"); // the one game method among the fixes for mods, which are skipped without a word
            RemoveOurs();

            if (learn == "") Assert.Empty(Patches.ApplyAll(harmony, log));
            Assert.Equal(learn == "", Patches.AnyApplied(harmony));
        }
        finally { RemoveOurs(); }
    }
}
