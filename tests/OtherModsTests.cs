using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class OtherModsTests : IDisposable
{
    readonly MikeFixConfig before = MF.Config;
    readonly CheckedMods.Entry[] knownBefore = CheckedMods.Known;
    readonly Harmony theirs = new("recipepatches"), alsoTheirs = new("OtherLib:Transpilers");
    readonly string folder = Directory.CreateTempSubdirectory("mikefix-compat").FullName;
    string File_ => Path.Combine(folder, "mikefix.json");

    static readonly MethodInfo target = Named(nameof(Target)), second = Named(nameof(Second));
    static readonly string here = typeof(OtherModsTests).Assembly.GetName().Name!;
    const string Crafting = nameof(MikeFixConfig.SpeedUpCrafting), Pages = nameof(MikeFixConfig.NarrowHandbookPages), Patching = nameof(MikeFixConfig.SpeedUpJsonPatches);

    public OtherModsTests()
    {
        MF.Config = new MikeFixConfig();
        StepAside.Forget();
        World(new KeyValuePair<string, OtherMods.Installed>(here, new("recipemod", "Recipe Mod", "2.0")));
    }

    public void Dispose()
    {
        theirs.UnpatchAll(theirs.Id);
        alsoTheirs.UnpatchAll(alsoTheirs.Id);
        (MF.Config, CheckedMods.Known) = (before, knownBefore);
        World();
        StepAside.Forget();
        Directory.Delete(folder, true);
    }

    static MethodInfo Named(string name) => AccessTools.DeclaredMethod(typeof(OtherModsTests), name);
    static void World(params KeyValuePair<string, OtherMods.Installed>[] mods) => OtherMods.WorldStarts(new Dictionary<string, OtherMods.Installed>(mods));

    [MethodImpl(MethodImplOptions.NoInlining)] static void Target() { }
    [MethodImpl(MethodImplOptions.NoInlining)] static void Second() { }
    static void Before() => Helper();
    static void After() { }
    static int helped;
    static void Helper() => helped++;
    static IEnumerable<CodeInstruction> Rewrites(IEnumerable<CodeInstruction> code) => code.Prepend(new CodeInstruction(System.Reflection.Emit.OpCodes.Nop));

    void Check(string? fingerprint = null, params string[] features) => CheckedMods.Known =
        [new("recipepatches", "OtherModsTests.Target", HarmonyPatchType.Prefix, "MikeFix.Tests.OtherModsTests.Before", fingerprint ?? KnownCode.FingerprintWithCalled(Named(nameof(Before))), "Void ()", features.Length > 0 ? features : [Crafting])];

    static List<string> Written()
    {
        var log = new Lines();
        StepAside.Write(log);
        return log.All;
    }

    sealed class Lines : LoggerBase
    {
        public readonly List<string> All = [];
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) => All.Add(string.Format(format, args));
    }

    // The checked list

    [Fact]
    public void A_checked_patch_is_not_in_the_way()
    {
        Check();
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.True(new GameMethod(Crafting, target).IsUnchanged);
        Assert.Contains("has been checked", Assert.Single(Written()));
        Assert.Equal(OtherMods.Answer.Checked, Assert.Single(OtherMods.Findings).Answer);
    }

    [Fact]
    public void Only_for_the_feature_it_was_checked_for()
    {
        Check();
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Equal(["recipepatches"], OtherMods.InTheWay(Pages, target));
    }

    [Fact]
    public void After_an_update_of_the_mod_it_is_in_the_way_again()
    {
        Check(fingerprint: "0123456789ABCDEF");
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.False(new GameMethod(Crafting, target).IsUnchanged);
        Assert.Contains("steps aside", Assert.Single(Written()));
    }

    /// <summary>The patch itself may stay the same while something that it calls does something else.</summary>
    [Fact]
    public void What_a_patch_calls_in_its_mod_counts_too() =>
        Assert.Contains(Named(nameof(Helper)), KnownCode.CalledBy(Named(nameof(Before))));

    [Fact]
    public void One_more_patch_by_the_same_mod_is_in_the_way()
    {
        Check();
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))), new HarmonyMethod(Named(nameof(After))));
        Assert.Equal(["recipepatches"], OtherMods.InTheWay(Crafting, target));
    }

    [Fact]
    public void Another_mod_on_the_same_method_is_still_in_the_way()
    {
        Check();
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        alsoTheirs.Patch(target, new HarmonyMethod(Named(nameof(After))));
        Assert.Equal(["OtherLib:Transpilers"], OtherMods.InTheWay(Crafting, target));
    }

    [Fact]
    public void With_the_setting_off_checked_mods_are_in_the_way_as_before()
    {
        Check();
        MF.Config.AcceptCheckedMods = false;
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Equal(["recipepatches"], OtherMods.InTheWay(Crafting, target));
    }

    [Fact]
    public void A_patch_that_can_not_be_read_is_in_the_way()
    {
        Check();
        Assert.False(CheckedMods.Accepts(Crafting, target, "recipepatches", [(HarmonyPatchType.Prefix, null)]));
        Assert.False(CheckedMods.Accepts(Crafting, target, "recipepatches", []));
    }

    /// <summary>Whatever is in the lists only counts for features where a mistake does no lasting harm.</summary>
    [Fact]
    public void Every_checked_feature_is_one_that_could_be_ignored() =>
        Assert.All(CheckedMods.Known.SelectMany(e => e.Features), f => Assert.NotNull(OtherMods.Ignorable(f)));

    /// <summary>One may put back what the other changes.</summary>
    [Fact]
    public void If_one_of_the_checked_patches_is_missing_the_rest_is_in_the_way()
    {
        Check();
        CheckedMods.Known = [.. CheckedMods.Known, new("recipepatches", "OtherModsTests.Target", HarmonyPatchType.Finalizer, "MikeFix.Tests.OtherModsTests.After", KnownCode.FingerprintWithCalled(Named(nameof(After))), "Void ()", Crafting)];
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Equal(["recipepatches"], OtherMods.InTheWay(Crafting, target));
        theirs.Patch(target, finalizer: new HarmonyMethod(Named(nameof(After))));
        Assert.Empty(OtherMods.InTheWay(Crafting, target));
    }

    /// <summary>Harmony goes by the names of the parameters, which are not in the code.</summary>
    [Fact]
    public void Other_parameters_make_it_another_patch()
    {
        Check();
        CheckedMods.Known = [CheckedMods.Known[0] with { Takes = "Void (Int32 a)" }];
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Equal(["recipepatches"], OtherMods.InTheWay(Crafting, target));
    }

    // IgnorePatchesFrom

    /// <summary>In singleplayer the server has a list without the mods that only the client uses.</summary>
    [Fact]
    public void Mods_that_only_the_client_has_are_known_by_their_id_too()
    {
        World();
        OtherMods.ClientJoins(new Dictionary<string, OtherMods.Installed> { [here] = new("clientmod", "Client Mod", "1") });
        MF.Config.IgnorePatchesFrom = ["clientmod"];
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Empty(OtherMods.InTheWay(Crafting, target));
        Assert.Empty(OtherMods.Mistakes(["clientmod"]));
    }

    [Theory]
    [InlineData("recipepatches", true)]
    [InlineData("RecipeMod", true)] // the id of the mod
    [InlineData(" recipemod : speedupcrafting ", true)]
    [InlineData("recipemod:NarrowHandbookPages", false)]
    [InlineData("recipe", false)]
    [InlineData("", false)]
    public void A_mod_is_ignored_by_its_id_or_the_name_in_the_log(string entry, bool ignored)
    {
        MF.Config.IgnorePatchesFrom = [entry];
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Equal(ignored, new GameMethod(Crafting, target).IsUnchanged);
        Assert.Contains(ignored ? "IgnorePatchesFrom says so" : "steps aside", Assert.Single(Written()));
    }

    [Fact]
    public void Names_with_a_colon_are_not_cut()
    {
        Assert.Equal(("OtherLib:Transpilers", null), OtherMods.Split("OtherLib:Transpilers"));
        Assert.Equal(("OtherLib:Transpilers", Crafting), OtherMods.Split("OtherLib:Transpilers:SpeedUpCrafting"));
    }

    [Fact]
    public void Features_that_could_do_lasting_harm_never_ignore_a_mod()
    {
        MF.Config.IgnorePatchesFrom = ["recipepatches", "recipepatches:" + Patching];
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))), transpiler: new HarmonyMethod(Named(nameof(Rewrites))));
        Assert.False(new GameMethod(Patching, target).IsUnchanged);
        Assert.True(new Rewriters(target).Any(Patching));
    }

    [Fact]
    public void A_mod_that_rewrites_a_method_can_be_ignored_too()
    {
        theirs.Patch(target, transpiler: new HarmonyMethod(Named(nameof(Rewrites))));
        Assert.True(new Rewriters(target).Any(Pages));
        MF.Config.IgnorePatchesFrom = ["recipemod"];
        Assert.False(new Rewriters(target).Any(Pages));
    }

    [Fact]
    public void Entries_that_do_nothing_are_named()
    {
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.Empty(OtherMods.Mistakes(["recipepatches", "recipemod", "recipemod:SpeedUpCrafting", ""]));
        Assert.Contains("no such mod", Assert.Single(OtherMods.Mistakes(["recipmod"])));
        Assert.Contains("always makes way", Assert.Single(OtherMods.Mistakes(["recipemod:SpeedUpJsonPatches"])));
        Assert.Empty(OtherMods.Mistakes(null));
    }

    [Fact]
    public void The_handbook_names_the_feature_that_asks()
    {
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        Assert.True(HandbookPatch.IsPatched(Pages, target));
        Assert.True(HandbookPatch.IsPatched(nameof(MikeFixConfig.SpeedUpHandbookRecipes), target));
        Assert.Equal([Pages, nameof(MikeFixConfig.SpeedUpHandbookRecipes)], OtherMods.Findings.Select(f => f.Feature).Order());
        Assert.Equal(2, Written().Count);
        Assert.False(HandbookPatch.IsPatched(Pages, second));
    }

    [Fact]
    public void A_new_world_starts_with_an_empty_list()
    {
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        StepAside.NotePatched(Crafting, target);
        Assert.Single(OtherMods.Findings);
        World();
        Assert.Empty(OtherMods.Findings);
        StepAside.NotePatched(Crafting, target);
        Assert.Single(OtherMods.Findings);
        Assert.Single(Written()); // but the log has it once
    }

    // The commands

    CompatTalk Talk(bool server = false) => new(File_, server ? "/mikefix compat" : ".mikefix compat", server, true);

    void Found()
    {
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        OtherMods.InTheWay(Crafting, target);
    }

    static string NumberIn(string list, string mod) => list.Split('\n').Single(l => l.Contains(". " + mod)).Trim().Split('.')[0];

    [Fact]
    public void The_list_names_the_mod_the_feature_and_the_method()
    {
        Found();
        OtherMods.InTheWay(Patching, target);
        var list = Talk().Show();
        foreach (var part in new[] { "Recipe Mod 2.0", "recipemod", "SpeedUpCrafting: can be ignored", "OtherModsTests.Target", "SpeedUpJsonPatches: can't be ignored" }) Assert.Contains(part, list);
    }

    [Fact]
    public void Without_other_mods_it_says_so() => Assert.Contains("no other mod", Talk().Show());

    [Fact]
    public void Ignoring_asks_first_and_counts_from_the_next_world()
    {
        Found();
        string number = NumberIn(Talk().Show(), "Recipe Mod");
        Assert.Contains("wrong recipe", Talk().Ignore(number));
        Assert.False(File.Exists(File_));

        var answer = Talk().Ignore(number + " confirm");
        Assert.Contains("Saved", answer);
        Assert.Contains("/mikefix compat", answer); // the server does it too
        Assert.Equal(["recipemod"], ConfigStore.Load(File_).IgnorePatchesFrom);
        Assert.Empty(MF.Config.IgnorePatchesFrom);
        Assert.Contains("ignored are recipemod", Talk().Show());

        Talk().Ignore(number + " confirm");
        Assert.Equal(["recipemod"], ConfigStore.Load(File_).IgnorePatchesFrom);

        MF.Config = ConfigStore.Load(File_);
        Assert.Empty(OtherMods.InTheWay(Crafting, target));
        Assert.Contains("Ignored, as you chose", Talk().Show());
        Assert.Contains("again from the next", Talk().Restore(number));
        Assert.Empty(ConfigStore.Load(File_).IgnorePatchesFrom);
    }

    [Fact]
    public void A_single_feature_can_ignore_a_mod()
    {
        Found();
        Assert.Contains("SpeedUpCrafting confirm", Talk().Ignore("recipepatches speedupcrafting"));
        Talk().Ignore("RECIPEMOD speedupcrafting confirm");
        Assert.Equal(["recipemod:SpeedUpCrafting"], ConfigStore.Load(File_).IgnorePatchesFrom);
        Assert.Contains("nothing has changed", Talk().Restore("recipemod NarrowHandbookPages"));
        Talk().Ignore("recipemod confirm"); // all of it, so the single one goes
        Assert.Equal(["recipemod"], ConfigStore.Load(File_).IgnorePatchesFrom);
    }

    [Fact]
    public void The_window_only_speaks_of_switches_if_there_are_any()
    {
        Assert.Contains("no mod here", Talk().Hint);
        theirs.Patch(target, new HarmonyMethod(Named(nameof(Before))));
        OtherMods.InTheWay(Patching, target);
        Assert.DoesNotContain("Switch one on", Talk().Hint);
        OtherMods.InTheWay(Crafting, target);
        Assert.Contains("Switch one on", Talk().Hint);
    }

    [Fact]
    public void A_switch_in_the_window_ignores_a_mod_for_one_feature()
    {
        Assert.Null(Talk().Notice);
        Found();
        OtherMods.InTheWay(Patching, target);
        Assert.StartsWith("The below mods are untested.", Talk().Notice);
        var said = new List<string>();
        var rows = Talk().Rows(said.Add);
        Assert.Equal("Recipe Mod 2.0", rows[0].Text);
        Assert.Null(Assert.Single(rows, r => r.Text.Contains(Patching)).Set); // this one can't be ignored
        var row = rows.Single(r => r.Set != null);
        Assert.Equal((Crafting, false), (row.Text, row.On));

        Assert.True(row.Set!(true));
        Assert.Contains("Saved", said[^1]);
        Assert.Equal(["recipemod:SpeedUpCrafting"], ConfigStore.Load(File_).IgnorePatchesFrom);
        Assert.True(Talk().Rows(said.Add).Single(r => r.Set != null).On);

        Assert.False(row.Set!(false));
        Assert.Empty(ConfigStore.Load(File_).IgnorePatchesFrom);
        File.WriteAllText(File_, "{ broken");
        Assert.False(row.Set!(true));
        Assert.Contains("Nothing has changed", said[^1]);
    }

    [Fact]
    public void Switching_off_one_feature_leaves_the_others_and_other_mods_alone()
    {
        Found();
        ConfigStore.Change(File_, c => c.IgnorePatchesFrom = ["other", "recipepatches", "recipemod:NarrowHandbookPages"]);
        var row = Talk().Rows(_ => { }).Single(r => r.Set != null);
        Assert.True(row.On); // all of the mod is ignored
        Assert.False(row.Set!(false));
        Assert.Equal(["other", "recipemod:NarrowHandbookPages"], ConfigStore.Load(File_).IgnorePatchesFrom);
    }

    /// <summary>The game puts values into {these}, and crashes on {p0:a}.</summary>
    [Theory]
    [InlineData("{p0:a}")]
    [InlineData("{0} <hk>")]
    public void Brackets_never_reach_the_chat(string words)
    {
        Found();
        File.WriteAllText(File_, "{ broken");
        foreach (var answer in new[] { Talk().Ignore(words), Talk().Restore(words), Talk().Show(), Talk().Ignore("recipemod confirm") })
            Assert.DoesNotContain(answer, c => c is '{' or '}' or '<' or '>');
    }

    [Fact]
    public void Restoring_one_feature_of_an_ignored_mod_says_why_not()
    {
        Found();
        Talk().Ignore("recipemod confirm");
        Assert.Contains("All of Recipe Mod 2.0 is ignored", Talk().Restore("recipemod SpeedUpCrafting"));
        Assert.Equal(["recipemod"], ConfigStore.Load(File_).IgnorePatchesFrom);
    }

    [Fact]
    public void A_mod_ignored_under_its_other_name_is_not_added_again()
    {
        Found();
        ConfigStore.Change(File_, c => c.IgnorePatchesFrom = ["recipepatches"]);
        Talk().Ignore("recipemod SpeedUpCrafting confirm");
        Assert.Equal(["recipepatches"], ConfigStore.Load(File_).IgnorePatchesFrom);
    }

    [Theory]
    [InlineData("")]
    [InlineData("99 confirm")]
    [InlineData("nosuchmod confirm")]
    [InlineData("recipemod SpeedUpJsonPatches confirm")]
    [InlineData("recipemod RememberBuildingHelp confirm")]
    public void What_can_not_be_ignored_changes_nothing(string words)
    {
        Found();
        Talk().Ignore(words);
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void Numbers_stay_when_the_list_grows()
    {
        Found();
        string number = NumberIn(Talk().Show(), "Recipe Mod");
        OtherMods.Keep(Crafting, "A.B", "AAA first by name", null, OtherMods.Answer.InTheWay);
        var list = Talk().Show();
        Assert.Equal(number, NumberIn(list, "Recipe Mod"));
        Assert.NotEqual(number, NumberIn(list, "AAA first by name"));
    }

    [Fact]
    public void Edits_made_meanwhile_stay()
    {
        Found();
        File.WriteAllText(File_, """{ "LessWork": { "SpeedUpCrafting": true, "SmallerAnimators": false }, "Fixes": { "IgnorePatchesFrom": ["another"] } }""");
        Talk().Ignore("recipemod confirm");
        var now = ConfigStore.Load(File_);
        Assert.False(now.SmallerAnimators);
        Assert.Equal(["another", "recipemod"], now.IgnorePatchesFrom);
    }

    [Fact]
    public void A_broken_file_is_left_alone()
    {
        Found();
        File.WriteAllText(File_, """{ "Fixes": { """);
        Assert.Contains("Nothing has changed", Talk().Ignore("recipemod confirm"));
        Assert.Contains("can't be read", Talk().Show());
        Assert.Equal("""{ "Fixes": { """, File.ReadAllText(File_));
    }

    [Fact]
    public void Names_can_not_format_the_chat()
    {
        World(new KeyValuePair<string, OtherMods.Installed>(here, new("recipemod", "<b>Mod</b>", "2.0")));
        Found();
        Assert.DoesNotContain("<", Talk(server: true).Show());
    }
}
