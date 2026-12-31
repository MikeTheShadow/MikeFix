using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Vintagestory.ServerMods;
using Xunit;

namespace MikeFix.Tests;

/// <summary>GhostChunks puts a lock around some maps of new land. That is no reason to leave them to the game, as long as it's no more than a lock.</summary>
[Collection("config")]
public sealed class TurnTakingTests : IDisposable
{
    const string Owner = "ghostchunks.maplayerturns", Maps = nameof(MikeFixConfig.SpeedUpTerraPretyMaps);

    readonly Harmony theirs = new(Owner), ours = new("mikefix.turn-test"), others = new("someone.else");
    readonly MethodInfo target = AccessTools.Method(typeof(TurnTakingTests), nameof(Target));

    static readonly object turn = new();
    static bool oursHadTheTurn, afterwardsFree;

    public void Dispose()
    {
        foreach (var harmony in new[] { theirs, ours, others }) harmony.UnpatchAll(harmony.Id);
        MF.Config.AcceptCheckedMods = true;
    }

    static int Target(int x) => x + 1;

    static void Enter(object __instance, ref object[] __state) { Monitor.Enter(turn); __state = [turn]; }
    static void EnterStatic(ref object[] __state) { Monitor.Enter(turn); __state = [turn]; }
    static void Leave(object[] __state) { if (__state != null) Monitor.Exit(__state[0]); }
    static void Changes(ref int __result) => __result = 0;
    static void ReadsNumbers(int x) { }
    static bool MaySkip() => true;

    [HarmonyPriority(Priority.Last)]
    static bool Ours(ref int __result)
    {
        oursHadTheTurn = Monitor.IsEntered(turn);
        __result = 42;
        return false;
    }

    static HarmonyMethod Named(string name) => new(typeof(TurnTakingTests), name);

    [Fact]
    public void Ours_stays_on_and_works_within_their_turn_even_if_they_patch_later()
    {
        ours.Patch(target, Named(nameof(Ours)));
        theirs.Patch(target, Named(nameof(EnterStatic)), finalizer: Named(nameof(Leave)));
        Assert.True(new GameMethod(Maps, target).IsUnchanged);
        Assert.Equal(42, target.Invoke(null, [1]));
        Assert.True(oursHadTheTurn);
        afterwardsFree = !Monitor.IsEntered(turn);
        Assert.True(afterwardsFree);
        // Only the features whose maps were compared.
        Assert.False(new GameMethod(nameof(MikeFixConfig.SpeedUpCrafting), target).IsUnchanged);
        MF.Config.AcceptCheckedMods = false;
        Assert.False(new GameMethod(Maps, target).IsUnchanged);
    }

    [Theory]
    [InlineData(nameof(Changes)), InlineData(nameof(ReadsNumbers)), InlineData(nameof(MaySkip))]
    public void Anything_more_than_a_turn_is_in_the_way(string patch)
    {
        theirs.Patch(target, Named(nameof(EnterStatic)), finalizer: Named(nameof(Leave)));
        if (patch == nameof(Changes)) theirs.Patch(target, postfix: Named(patch));
        else theirs.Patch(target, Named(patch));
        Assert.False(new GameMethod(Maps, target).IsUnchanged);
    }

    /// <summary>Theirs could then come after ours, which would work outside of their turn.</summary>
    [Fact]
    public void A_turn_that_is_taken_as_late_as_ours_is_in_the_way()
    {
        theirs.Patch(target, new HarmonyMethod(typeof(TurnTakingTests), nameof(EnterStatic)) { priority = Priority.Last }, finalizer: Named(nameof(Leave)));
        Assert.False(new GameMethod(Maps, target).IsUnchanged);
    }

    /// <summary>All that belong to the features for which turns are accepted.</summary>
    [Fact]
    public void All_of_ours_run_last()
    {
        int seen = 0;
        foreach (var type in new[] { typeof(MapRegionNoisePatch), typeof(TerraPretyMapsPatch) })
        foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
        {
            if (!method.Name.StartsWith("Before") || method.ReturnType != typeof(bool)) continue;
            seen++;
            Assert.True(method.GetCustomAttribute<HarmonyPriority>()?.info.priority == Priority.Last, method.Name);
        }
        Assert.True(seen >= 7, $"only {seen}");
    }

    [Fact]
    public void Nobody_else_is_trusted_with_it()
    {
        others.Patch(target, Named(nameof(EnterStatic)), finalizer: Named(nameof(Leave)));
        Assert.False(new GameMethod(Maps, target).IsUnchanged);
    }

    [Fact]
    public void The_real_patches_run_last()
    {
        Assert.True(CheckedMods.OnlyWaits(Maps, Owner, [AccessTools.Method(typeof(TurnTakingTests), nameof(Enter)), AccessTools.Method(typeof(TurnTakingTests), nameof(Leave))]));
        foreach (var (type, name) in new[] { (typeof(TerraPretyMapsPatch), "BeforeUpheaval"), (typeof(TerraPretyMapsPatch), "BeforeOceans"), (typeof(TerraPretyMapsPatch), "BeforeLandforms"), (typeof(MapRegionNoisePatch), "BeforeWobble") })
            Assert.Equal(Priority.Last, new HarmonyMethod(AccessTools.Method(type, name)).priority);
    }
}
