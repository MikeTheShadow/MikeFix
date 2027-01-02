using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class ConfigCommandTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("mikefix-command").FullName;
    readonly MikeFixConfig before = MF.Config;
    string File_ => Path.Combine(folder, "mikefix.json");

    public ConfigCommandTests() => MF.Config = new MikeFixConfig();

    public void Dispose()
    {
        MF.Config = before;
        Directory.Delete(folder, true);
    }

    ConfigTalk Talk(bool server = false, bool multiplayer = false) => new(File_, server ? "/mikefix config" : ".mikefix config", server, multiplayer);

    [Fact]
    public void Switching_off_counts_from_the_next_world()
    {
        var answer = Talk().Answer("CompactHeapAfterLoad off");
        Assert.Contains("Saved. CompactHeapAfterLoad is off from the next time you join", answer);
        Assert.False(ConfigStore.Load(File_).CompactHeapAfterLoad);
        Assert.True(MF.Config.CompactHeapAfterLoad);
        Assert.Contains("CompactHeapAfterLoad: on, off from the next time you join a world (default: on)", Talk().Answer(null));

        MF.Config = ConfigStore.Load(File_);
        Assert.Contains("CompactHeapAfterLoad: off (default: on)", Talk().Answer(""));
        Assert.Contains("already off", Talk().Answer("CompactHeapAfterLoad off"));
        Talk().Answer("compactheapafterload DEFAULT");
        Assert.True(ConfigStore.Load(File_).CompactHeapAfterLoad);
    }

    [Fact]
    public void The_window_has_a_switch_for_every_setting_under_headings()
    {
        var rows = Talk().Rows("", _ => { });
        Assert.Equal(typeof(MikeFixConfig).GetFields().Count(f => f.FieldType == typeof(bool)), rows.Count(r => r.Set != null));
        Assert.Equal(typeof(MikeFixConfig).GetFields().Where(f => f.FieldType == typeof(int)).Select(f => f.Name).Order(), rows.Where(r => r.Choices != null).Select(r => r.Text).Order());
        Assert.All(rows.Where(r => r.Choices != null), r => Assert.Equal(typeof(MikeFixConfig).GetField(r.Text)!.GetValue(new MikeFixConfig())!.ToString(), r.Choice));
        Assert.All(rows.Where(r => r.Choices != null), r => Assert.Equal(r.Choices!.Order(Comparer<string>.Create((a, b) => int.Parse(a) - int.Parse(b))), r.Choices!)); // the default is one of them, not put in front
        Assert.Equal(["Saves memory", "Saves CPU", "Uses more cores", "Less work", "Fixes", "Mod fixes", "Graphics"], rows.Where(r => r.Set == null && r.Choices == null).Select(r => r.Text));
        Assert.Equal("Saves memory", rows[0].Text);
        Assert.All(Talk().Rows("handbook", _ => { }).Where(r => r.Set != null), r => Assert.Contains("handbook", r.Text, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(Talk().Rows("nosuchthing", _ => { }));
    }

    [Fact]
    public void A_switch_changes_the_file_and_shows_what_it_says()
    {
        var said = new List<string>();
        SwitchWindow.Row Row(string name) => Talk().Rows("", said.Add).Single(r => r.Text == name);
        Assert.True(Row("CompactHeapAfterLoad").On);
        Assert.False(Row("CompactHeapAfterLoad").Set!(false));
        Assert.Contains("Saved. CompactHeapAfterLoad is off from the next time you join", said[^1]);
        Assert.False(ConfigStore.Load(File_).CompactHeapAfterLoad);
        Assert.False(Row("CompactHeapAfterLoad").On); // what was saved, not what is in use
        Assert.True(MF.Config.CompactHeapAfterLoad);
        Assert.Equal("3", Row("RedrawFarShadowsEvery").Choose!("3"));
        Assert.Equal("3", Row("RedrawFarShadowsEvery").Choice);

        var row = Row("CompactHeapAfterLoad");
        var far = Row("RedrawFarShadowsEvery");
        Assert.Equal("2", far.Choose!("2"));
        File.WriteAllText(File_, "{ broken");
        Assert.Equal("2", far.Choose!("4")); // what was saved last, not what it was when the window opened
        Assert.False(row.Set!(true)); // stays as it was
        Assert.Contains("Nothing has changed", said[^1]);
    }

    [Fact]
    public void Every_setting_has_a_text_and_every_text_a_setting()
    {
        string[] all = [.. typeof(MikeFixConfig).GetFields().Where(f => !f.IsStatic).Select(f => f.Name)];
        Assert.All(all, name => Assert.False(string.IsNullOrWhiteSpace(SettingTexts.For(name)), name));
        using var file = new StreamReader(typeof(SettingTexts).Assembly.GetManifestResourceStream("setting-texts.md")!);
        Assert.Equal(all.Order(), SettingTexts.Read(file.ReadToEnd()).Keys.Order());
        Assert.All(Talk().Rows("", _ => { }).Where(r => r.Set != null || r.Choices != null), r => Assert.NotNull(r.About));
    }

    [Fact]
    public void A_text_is_made_fit_for_a_window()
    {
        var texts = SettingTexts.Read("# Title\n\nIntro\n\n## One, Two\n\nWent from 5s -> `2s`.\n\n- **Good** {0} <b>\n\n## Three\n\nLast");
        Assert.Equal(["One", "Three", "Two"], texts.Keys.Order());
        Assert.Equal("Went from 5s to 2s.<br>\u2022 <strong>Good</strong> (0) (b)", texts["Two"]);
    }

    [Fact]
    public void Everything_else_in_the_file_stays()
    {
        File.WriteAllText(File_, """{ "Fixes": { "LeaveAloneModIds": ["mine"], "PreventBrokenPageCrash": false } }""");
        Talk().Answer("CompactHeapAfterLoad off");
        var saved = ConfigStore.Load(File_);
        Assert.Equal(["mine"], saved.LeaveAloneModIds);
        Assert.False(saved.PreventBrokenPageCrash);
        Assert.False(saved.CompactHeapAfterLoad);
    }

    [Fact]
    public void Part_of_a_name_is_enough_if_it_fits_only_one()
    {
        var both = Talk().Answer("compactheap");
        Assert.Contains("CompactHeapAfterLoad: on", both);
        Assert.Contains("CompactHeapAfterLeavingWorld: on", both);
        Assert.Contains("several settings", Talk().Answer("compactheap off"));
        Assert.False(File.Exists(File_));
        Assert.Contains("Saved. CompactHeapAfterLeavingWorld is off", Talk().Answer("heapafterleaving off"));
    }

    [Theory]
    [InlineData("CompactHeapAfterLoad maybe", "on, off or default")]
    [InlineData("RedrawFarShadowsEvery off", "whole number")]
    [InlineData("RedrawFarShadowsEvery -1", "whole number")]
    [InlineData("LeaveAloneModIds komet", "only be changed in mikefix.json")]
    [InlineData("IgnorePatchesFrom toolsmith", ".mikefix compat")]
    [InlineData("nosuchthing off", "No setting")]
    [InlineData("nosuchthing", "No setting")]
    [InlineData("CompactHeapAfterLoad off now", "too much")]
    public void What_can_not_be_done_changes_nothing(string words, string answer)
    {
        Assert.Contains(answer, Talk().Answer(words));
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void What_is_set_already_is_not_written_again()
    {
        Assert.Contains("already on", Talk().Answer("CompactHeapAfterLoad on"));
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void A_list_can_be_set_to_its_default()
    {
        File.WriteAllText(File_, """{ "Fixes": { "LeaveAloneModIds": ["mine"] } }""");
        Assert.Contains("is empty from the next", Talk().Answer("LeaveAloneModIds default"));
        Assert.Empty(ConfigStore.Load(File_).LeaveAloneModIds);
    }

    [Fact]
    public void A_number_is_saved()
    {
        Assert.Contains("RedrawFarShadowsEvery is 3", Talk().Answer("RedrawFarShadowsEvery 3"));
        Assert.Equal(3, ConfigStore.Load(File_).RedrawFarShadowsEvery);
    }

    [Fact]
    public void In_multiplayer_it_says_whose_settings_these_are()
    {
        Assert.Contains("your game only", Talk(multiplayer: true).Answer("CompactHeapAfterLoad off"));
        Assert.Contains("next start of the server", Talk(server: true, multiplayer: true).Answer("CompactHeapAfterLoad on"));
        Assert.DoesNotContain("your game only", Talk().Answer("CompactHeapAfterLoad off"));
    }

    [Fact]
    public void Switching_the_command_itself_off_says_how_to_get_it_back() => Assert.Contains("change that in mikefix.json", Talk().Answer("ConfigCommand off"));

    /// <summary>The game puts values into {these}, and crashes on {p0:a}.</summary>
    [Theory]
    [InlineData("{p0:a}")]
    [InlineData("{p0:a} off")]
    [InlineData("<hk> {0} 1")]
    [InlineData("")]
    public void Brackets_never_reach_the_chat(string words)
    {
        Assert.DoesNotContain(Talk().Answer(words), c => c is '{' or '}' or '<' or '>');
        File.WriteAllText(File_, "{ broken");
        foreach (var answer in new[] { Talk().Answer(words), Talk().Answer("CompactHeapAfterLoad off") }) Assert.DoesNotContain(answer, c => c is '{' or '}' or '<' or '>');
        Assert.Equal("{ broken", File.ReadAllText(File_));
    }
}
