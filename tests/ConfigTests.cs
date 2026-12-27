using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace MikeFix.Tests;

public class ConfigTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("mikefix-config").FullName;
    string File_ => Path.Combine(folder, "mikefix.json");
    string Old => File_ + ".old";

    public void Dispose() => Directory.Delete(folder, true);

    static FieldInfo[] Settings => typeof(MikeFixConfig).GetFields(BindingFlags.Public | BindingFlags.Instance);

    /// <summary>A configuration in which every setting differs from its default.</summary>
    static MikeFixConfig AllChanged()
    {
        var config = new MikeFixConfig();
        foreach (var field in Settings)
        {
            field.SetValue(config, field.GetValue(config) switch
            {
                bool b => !b,
                int i => i + 1,
                string[] => new[] { "changed" },
                string s => s + "changed",
                var other => throw new NotSupportedException($"{field.Name}: {other}"),
            });
        }
        return config;
    }

    static void AssertSame(MikeFixConfig expected, MikeFixConfig actual) =>
        Assert.Equal(JsonConvert.SerializeObject(expected), JsonConvert.SerializeObject(actual));

    [Fact]
    public void EverySettingHasAGroup() =>
        Assert.Empty(Settings.Where(f => f.GetCustomAttribute<GroupAttribute>() == null).Select(f => f.Name));

    [Fact]
    public void TheFileListsEverySettingOnceUnderItsGroup()
    {
        ConfigStore.Load(File_);
        var file = JObject.Parse(File.ReadAllText(File_));
        Assert.Equal(Enum.GetNames<Group>(), file.Properties().Select(p => p.Name));
        foreach (var field in Settings)
        {
            var group = field.GetCustomAttribute<GroupAttribute>()!.Group.ToString();
            Assert.Equal([$"{group}.{field.Name}"], file.Properties().Where(g => ((JObject)g.Value).ContainsKey(field.Name)).Select(g => $"{g.Name}.{field.Name}"));
        }
        Assert.False(File.Exists(Old));
    }

    /// <summary>It changes data of other mods, so only someone who chooses to gets it.</summary>
    [Fact]
    public void Clearing_static_fields_of_mods_is_off_unless_chosen() => Assert.False(new MikeFixConfig().ClearStaleStaticReferences);

    [Fact]
    public void SettingsSurviveWritingAndReading()
    {
        var changed = AllChanged();
        File.WriteAllText(File_, ConfigStore.Format(changed));
        AssertSame(changed, ConfigStore.Load(File_));
        AssertSame(changed, ConfigStore.Load(File_));
        Assert.False(File.Exists(Old));
    }

    [Fact]
    public void AFileFromBeforeTheGroupsKeepsItsSettingsAndIsSaved()
    {
        var changed = AllChanged();
        var before = JsonConvert.SerializeObject(changed, Formatting.Indented);
        File.WriteAllText(File_, before);
        AssertSame(changed, ConfigStore.Load(File_));
        Assert.Equal(before, File.ReadAllText(Old));
        Assert.Equal(ConfigStore.Format(changed), File.ReadAllText(File_));
        AssertSame(changed, ConfigStore.Load(File_));
    }

    [Fact]
    public void TheFirstSavedFileIsNotReplaced()
    {
        File.WriteAllText(Old, "mine");
        File.WriteAllText(File_, """{ "ShrinkModIcons": false }""");
        Assert.False(ConfigStore.Load(File_).ShrinkModIcons);
        Assert.Equal("mine", File.ReadAllText(Old));
    }

    [Fact]
    public void ASettingCountsWhereverItStands()
    {
        // in another group, under a misspelled one, and without one, which wins: it was added by hand
        var config = ConfigStore.Parse("""
            { "Fixes": { "RememberCaves": false }, "LesWork": { "shrinkmodicons": false, "TrimStructureSchematics": false },
              "RedrawFarShadowsEvery": 1, "TrimStructureSchematics": true, "Graphics": { "RedrawFarShadowsEvery": 5 }, "Unknown": 3 }
            """, out bool withoutGroups);
        Assert.True(withoutGroups);
        Assert.False(config.RememberCaves);
        Assert.False(config.ShrinkModIcons);
        Assert.True(config.TrimStructureSchematics);
        Assert.Equal(1, config.RedrawFarShadowsEvery);
        Assert.True(config.PreventInvalidMotionCrash);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    public void AnEmptyFileMeansDefaults(string text)
    {
        File.WriteAllText(File_, text);
        AssertSame(new MikeFixConfig(), ConfigStore.Load(File_));
    }

    [Fact]
    public void ABrokenFileIsLeftAlone()
    {
        File.WriteAllText(File_, """{ "Fixes": { "ShrinkModIcons": fals """);
        Assert.ThrowsAny<Exception>(() => ConfigStore.Load(File_));
        Assert.Equal("""{ "Fixes": { "ShrinkModIcons": fals """, File.ReadAllText(File_));
    }
}
