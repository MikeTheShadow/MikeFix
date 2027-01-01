using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.Common;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class ModRepairTests : IDisposable
{
    readonly MikeFixConfig before = MF.Config;

    public ModRepairTests() => MF.Config = new MikeFixConfig();

    public void Dispose() => MF.Config = before;

    sealed class Log : LoggerBase
    {
        public readonly List<string> Lines = [];
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) => Lines.Add(logType + " " + string.Format(format, args));
    }

    /// <summary>Mods patch the file as its author wrote it, and one that already fixes it leaves nothing to repair.</summary>
    [Fact]
    public void Repairs_come_after_the_patches_of_mods_and_before_the_recipes()
    {
        var repairs = new ModRepairSystem();
        Assert.InRange(repairs.ExecuteOrder(), new ModJsonPatchLoader().ExecuteOrder() + 0.001, new RecipeLoader().ExecuteOrder() - 0.001);
        Assert.True(repairs.ShouldLoad(EnumAppSide.Server));
        Assert.False(repairs.ShouldLoad(EnumAppSide.Client));
    }

    [Fact]
    public void Without_the_mod_nothing_happens()
    {
        var log = new Log();
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server, false) { Assets = [], allAssetsLoaded = true }, log);
        Assert.Empty(log.Lines);
    }

    /// <summary>The game itself reports a file it can't read, so loading must go on.</summary>
    [Fact]
    public void A_file_that_cannot_be_read_is_left_to_the_game()
    {
        var (text, log) = RunPowder("[ { ingredients: ", "{ code: 'plantdebris', enabled: false }");
        Assert.Equal("[ { ingredients: ", text);
        Assert.StartsWith("Warning", Assert.Single(log.Lines));
    }

    // Like Expanded Matter 3.8.3: the same recipe with plant debris and with rot, and one that needs neither.
    const string Powder = """
        [
          { "name": "blastingpowder2", "ingredientPattern": "PC", "enabled": true, "ingredients": {
              "P": { "type": "item", "code": "em:powdered-ore-picricacid", "quantity": 4 },
              "C": { "type": "item", "code": "game:powder-charcoal", "quantity": 2 } }, "output": { "type": "item", "code": "game:blastingpowder", "quantity": 6 } },
          { "name": "blastingpowder3", "ingredientPattern": "PR", "enabled": true, "ingredients": {
              "P": { "type": "item", "code": "em:powdered-ore-picricacid", "quantity": 4 },
              "R": { "type": "item", "code": "game:rot", "quantity": 1 } }, "output": { "type": "item", "code": "game:blastingpowder", "quantity": 6 } },
          { "name": "blastingpowder3", "ingredientPattern": "PR", "enabled": true, "ingredients": {
              "P": { "type": "item", "code": "em:powdered-ore-picricacid", "quantity": 4 },
              "R": { "type": "item", "code": "game:plantdebris-*", "quantity": 1 } }, "output": { "type": "item", "code": "game:blastingpowder", "quantity": 6 } },
        ]
        """;

    static (string text, Log log) RunPowder(string recipes, string? plantDebris)
    {
        var files = new Dictionary<AssetLocation, IAsset> { [ModRepairs.ExpandedMatterRecipes] = new Asset(Encoding.UTF8.GetBytes(recipes), ModRepairs.ExpandedMatterRecipes, null) };
        if (plantDebris != null) files[ModRepairs.PlantDebris] = new Asset(Encoding.UTF8.GetBytes(plantDebris), ModRepairs.PlantDebris, null);
        var log = new Log();
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server, false) { Assets = files, allAssetsLoaded = true }, log);
        return (Encoding.UTF8.GetString(files[ModRepairs.ExpandedMatterRecipes].Data), log);
    }

    [Fact]
    public void Only_the_recipes_with_plant_debris_are_left_out_when_a_mod_switches_it_off()
    {
        var (text, log) = RunPowder(Powder, "{ code: 'plantdebris', enabled: false }");
        var (now, expected) = (JArray.Parse(text), JArray.Parse(Powder));
        expected[2]["enabled"] = false;
        Assert.True(JToken.DeepEquals(expected, now), now.ToString());
        Assert.Equal([true, true, false], JToken.Parse(text).ToObject<GridRecipe[]>("em").Select(r => r.Enabled));
        var line = Assert.Single(log.Lines);
        foreach (var part in new[] { "Notification", "1 recipe", "Expanded Matter", "plant debris" }) Assert.Contains(part, line);
    }

    /// <summary>Without Wildcraft, or if it no longer switches plant debris off, these recipes work.</summary>
    [Theory]
    [InlineData("{ code: 'plantdebris' }")]
    [InlineData("{ code: 'plantdebris', enabled: true }")]
    [InlineData(null)]
    public void Recipes_with_plant_debris_stay_while_it_exists(string? plantDebris)
    {
        var (text, log) = RunPowder(Powder, plantDebris);
        Assert.Equal(Powder, text);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void Recipes_with_plant_debris_stay_with_the_setting_off()
    {
        MF.Config.RepairExpandedMatterRecipes = false;
        var (text, log) = RunPowder(Powder, "{ code: 'plantdebris', enabled: false }");
        Assert.Equal(Powder, text);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void Once_the_mod_leaves_them_out_itself_nothing_is_said()
    {
        var fixedByMod = JArray.Parse(Powder);
        fixedByMod[2]["enabled"] = false;
        var (text, log) = RunPowder(fixedByMod.ToString(), "{ code: 'plantdebris', enabled: false }");
        Assert.Equal(fixedByMod.ToString(), text);
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void Without_Expanded_Matter_nothing_happens()
    {
        var debris = new Asset(Encoding.UTF8.GetBytes("{ code: 'plantdebris', enabled: false }"), ModRepairs.PlantDebris, null);
        var log = new Log();
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server, false) { Assets = new() { [debris.Location] = debris }, allAssetsLoaded = true }, log);
        Assert.Empty(log.Lines);
    }
}
