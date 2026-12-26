using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class StepAsideTests : IDisposable
{
    readonly MikeFixConfig before = MF.Config;
    readonly Harmony ours = new("mikefix-tests-stepaside"), theirs = new("someothermod"), alsoTheirs = new("anothermod");
    static readonly MethodInfo target = AccessTools.Method(typeof(StepAsideTests), nameof(Target)), second = AccessTools.Method(typeof(StepAsideTests), nameof(Second));

    public StepAsideTests()
    {
        MF.Config = new MikeFixConfig();
        StepAside.Forget();
    }

    public void Dispose()
    {
        foreach (var harmony in new[] { ours, theirs, alsoTheirs }) harmony.UnpatchAll(harmony.Id);
        MF.Config = before;
        StepAside.Forget();
    }

    [MethodImpl(MethodImplOptions.NoInlining)] static void Target() { }
    [MethodImpl(MethodImplOptions.NoInlining)] static int Second() => 1;
    static void Nothing() { }
    static IEnumerable<CodeInstruction> LooksOnly(IEnumerable<CodeInstruction> code) => code;
    static IEnumerable<CodeInstruction> Rewrites(IEnumerable<CodeInstruction> code) => code.Prepend(new CodeInstruction(System.Reflection.Emit.OpCodes.Nop));
    static HarmonyMethod Mine(string name) => new(typeof(StepAsideTests), name);

    sealed class Log : LoggerBase
    {
        public readonly List<string> Lines = [];
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) => Lines.Add(logType + " " + string.Format(format, args));
    }

    static List<string> Written()
    {
        var log = new Log();
        StepAside.Write(log);
        return log.Lines;
    }

    [Fact]
    public void A_mod_that_changes_a_method_we_replace_is_named_with_the_setting_and_the_method()
    {
        theirs.Patch(target, Mine(nameof(Nothing)));
        Assert.False(new GameMethod("SpeedUpCrafting", target).IsUnchanged);
        var line = Assert.Single(Written());
        Assert.StartsWith("Notification", line);
        foreach (var part in new[] { "SpeedUpCrafting", "someothermod", "StepAsideTests.Target" }) Assert.Contains(part, line);
    }

    [Fact]
    public void Nothing_is_said_without_another_mod()
    {
        ours.Patch(target, Mine(nameof(Nothing)));
        Assert.True(new GameMethod("SpeedUpCrafting", target).IsUnchanged);
        Assert.Empty(Written());
    }

    /// <summary>The checks run again every second, on several threads.</summary>
    [Fact]
    public void The_same_reason_is_written_once()
    {
        theirs.Patch(target, Mine(nameof(Nothing)));
        Parallel.For(0, 200, _ => Assert.False(new GameMethod("SpeedUpCrafting", target).IsUnchanged));
        Assert.Single(Written());
        Assert.False(new GameMethod("SpeedUpCrafting", target).IsUnchanged);
        Assert.Empty(Written());
    }

    [Fact]
    public void Another_setting_or_another_mod_gets_a_line_of_its_own()
    {
        theirs.Patch(target, Mine(nameof(Nothing)));
        _ = new GameMethod("SpeedUpCrafting", target).IsUnchanged;
        _ = new GameMethod("SmallerAnimators", target).IsUnchanged;
        Assert.Equal(2, Written().Count);
        alsoTheirs.Patch(target, Mine(nameof(Nothing)));
        _ = new GameMethod("SpeedUpCrafting", target).IsUnchanged;
        Assert.Contains("anothermod", Assert.Single(Written()));
    }

    [Fact]
    public void Of_several_methods_only_the_changed_one_is_named()
    {
        theirs.Patch(second, Mine(nameof(Nothing)));
        _ = new GameMethod("SpeedUpCrafting", target, second).IsUnchanged;
        var line = Assert.Single(Written());
        Assert.Contains("StepAsideTests.Second", line);
        Assert.DoesNotContain("StepAsideTests.Target", line);
    }

    [Fact]
    public void Code_of_the_game_that_we_do_not_know_is_named_too()
    {
        var unknown = AccessTools.Method(typeof(AssetLocation), nameof(AssetLocation.ToShortString)); // never replaced by MikeFix, so not in its list
        Assert.False(new GameMethod("SpeedUpCrafting", unknown).IsUnchanged);
        var line = Assert.Single(Written());
        Assert.Contains("AssetLocation.ToShortString", line);
        Assert.Contains("version of the game", line);
    }

    [Fact]
    public void A_mod_that_only_looks_through_a_method_is_not_blamed()
    {
        theirs.Patch(target, transpiler: Mine(nameof(LooksOnly)));
        alsoTheirs.Patch(target, transpiler: Mine(nameof(Rewrites)));
        StepAside.NotePatched("CreateInParallel", target);
        var line = Assert.Single(Written());
        Assert.Contains("anothermod", line);
        Assert.DoesNotContain("someothermod", line);
    }

    [Fact]
    public void Nothing_is_written_or_kept_with_the_setting_off()
    {
        MF.Config.LogWhenSteppingAside = false;
        theirs.Patch(target, Mine(nameof(Nothing)));
        Assert.False(new GameMethod("SpeedUpCrafting", target).IsUnchanged);
        Assert.Empty(Written());
        MF.Config.LogWhenSteppingAside = true;
        Assert.Empty(Written());
    }

    [Fact]
    public void A_feature_that_is_switched_off_does_not_step_aside()
    {
        MF.Config.SpeedUpCrafting = false;
        theirs.Patch(target, Mine(nameof(Nothing)));
        _ = new GameMethod("SpeedUpCrafting", target).IsUnchanged;
        StepAside.NotePatched("SpeedUpCrafting", target);
        Assert.Empty(Written());
    }

    /// <summary>Some checks run for each of tens of thousands of blocks.</summary>
    [Fact]
    public void Asking_again_about_the_same_method_costs_next_to_nothing()
    {
        theirs.Patch(target, transpiler: Mine(nameof(LooksOnly)));
        alsoTheirs.Patch(target, Mine(nameof(Nothing)));
        StepAside.NotePatched("PrepareChunkMeshesInParallel", target);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) StepAside.NotePatched("PrepareChunkMeshesInParallel", target);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200_000);
        Assert.Single(Written());
    }

    /// <summary>Many mods patch windows and block entities, which this feature never creates.</summary>
    [Fact]
    public void Only_changes_of_blocks_items_and_their_behaviors_keep_them_from_being_created_in_parallel()
    {
        theirs.Patch(AccessTools.Method(typeof(Vintagestory.GameContent.BlockEntityGenericContainer), "Initialize"), Mine(nameof(Nothing)));
        _ = new SafeToCreate(new Vintagestory.Common.ClassRegistry(), target);
        Assert.Empty(Written());
        theirs.Patch(AccessTools.Method(typeof(Vintagestory.GameContent.BlockBehaviorHorizontalAttachable), "Initialize"), Mine(nameof(Nothing)));
        _ = new SafeToCreate(new Vintagestory.Common.ClassRegistry(), target);
        var line = Assert.Single(Written());
        foreach (var part in new[] { "CreateInParallel", "some blocks and items", "BlockBehaviorHorizontalAttachable.Initialize", "someothermod" }) Assert.Contains(part, line);
    }

    [Fact]
    public void A_rewritten_section_of_the_handbook_is_named()
    {
        var section = AccessTools.Method(typeof(Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo), "addCreatedByInfo");
        void AskAgain() => AccessTools.Field(typeof(Rewriters), "askAgain").SetValue(PageScans.rewriters["addCreatedByInfo"], long.MinValue);
        try
        {
            theirs.Patch(section, transpiler: Mine(nameof(LooksOnly)));
            AskAgain();
            Assert.True(PageScans.MayNarrow("addCreatedByInfo", null));
            Assert.Empty(Written());

            alsoTheirs.Patch(section, transpiler: Mine(nameof(Rewrites)));
            AskAgain();
            Assert.False(PageScans.MayNarrow("addCreatedByInfo", null));
            var line = Assert.Single(Written());
            foreach (var part in new[] { "NarrowHandbookPages", "addCreatedByInfo", "MikeFix.Tests" }) Assert.Contains(part, line);
        }
        finally
        {
            theirs.UnpatchAll(theirs.Id);
            alsoTheirs.UnpatchAll(alsoTheirs.Id);
            AskAgain();
        }
    }

    /// <summary>The line is only of use if the setting it names can be found in the file.</summary>
    [Fact]
    public void Every_check_names_a_setting_that_exists()
    {
        var checks = typeof(MikeFixSystem).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters).SelectMany(t => t.GetFields(AccessTools.all).Where(f => f.IsStatic && f.FieldType == typeof(GameMethod))).ToList();
        Assert.True(checks.Count >= 10, checks.Count.ToString());
        foreach (var check in checks)
        {
            string setting = ((GameMethod)check.GetValue(null)!).Setting;
            Assert.True(typeof(MikeFixConfig).GetField(setting) != null, $"{check.DeclaringType}.{check.Name}: {setting}");
        }
    }
}
