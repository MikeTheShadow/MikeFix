using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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
