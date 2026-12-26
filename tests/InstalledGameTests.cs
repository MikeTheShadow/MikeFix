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
    /// With MIKEFIX_LEARN_GAME=1 this adds the code of the installed game to the list instead. Only do that after comparing each
    /// replacement with the new code: the list says that this has been done.
    /// </summary>
    [Fact]
    public void Every_feature_fits_the_installed_game()
    {
        // As in the game, where all of these are loaded before any mod.
        foreach (var type in new[] { typeof(Vintagestory.Server.ServerMain), typeof(Vintagestory.GameContent.BlockEntityMicroBlock), typeof(Vintagestory.ServerMods.GenDeposits) }) RuntimeHelpers.RunModuleConstructor(type.Module.ModuleHandle);
        RemoveOurs(); // what other tests have left
        try
        {
            // Without the check, to find out what there is to know.
            var harmony = new Harmony("mikefix");
            var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
            var features = ((string Name, Action<Harmony, ILogger> Apply)[])AccessTools.Field(typeof(Patches), "features").GetValue(null)!;
            foreach (var (name, apply) in features) apply(new Harmony("mikefix." + name.Replace(' ', '-')), log);
            var replaced = features.SelectMany(f => Patches.ReplacedBy("mikefix." + f.Name.Replace(' ', '-')));
            var relied = typeof(Patches).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters).SelectMany(t => t.GetFields(statics)).SelectMany(f =>
                f.FieldType == typeof(GameCode) ? ((GameCode)f.GetValue(null)!).Methods : f.FieldType == typeof(GameMethod) ? ((GameMethod)f.GetValue(null)!).Methods : []);
            var methods = replaced.Concat(relied).Distinct().Where(KnownCode.IsOfGame).ToList();
            Assert.True(methods.Count > 80, $"{methods.Count}");
            if (Environment.GetEnvironmentVariable("MIKEFIX_LEARN_GAME") == "1")
                File.WriteAllLines(List(), File.ReadAllLines(List()).Concat(methods.Select(KnownCode.Line)).Distinct().Order(StringComparer.Ordinal).ToList()); // all of it first: if one can't be read, the list stays as it was
            else Assert.Empty(methods.Where(m => !KnownCode.Knows(m)).Select(KnownCode.Line));
            Assert.Contains(methods, m => m.DeclaringType?.DeclaringType?.Name == "BlockToolMold"); // the one game method among the fixes for mods, which are skipped without a word
            RemoveOurs();

            if (Environment.GetEnvironmentVariable("MIKEFIX_LEARN_GAME") != "1") Assert.Empty(Patches.ApplyAll(harmony, log));
            Assert.Equal(Environment.GetEnvironmentVariable("MIKEFIX_LEARN_GAME") != "1", Patches.AnyApplied(harmony));
        }
        finally { RemoveOurs(); }
    }
}
