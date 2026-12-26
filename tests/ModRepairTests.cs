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

    // Written like the file of Biodiversity: Trees 1.0.5, with the same mistakes: keys without quotes, a filled in name after "*:".
    const string Broken = """
        [
          { ingredientPattern: "BSL", ingredients: {
              "B": { "type": "block", "code": "supportbeam-{wood}", "allowedVariants": ["ash", "yew"] },
              "S": { type: "item", code: "*:plank-{plank}", quantity: 4 },
              "L": { type: "block", code: "game:linen-*" } },
            output: { type: "item", code: "game:sail-large-oak", quantity: 4 } },
          { ingredientPattern: "PA", ingredients: {
              "P": { type: "item", code: "*:plank-*", name: "wood", quantity: 2 },
              "A": { type: "item", code: "*:plank-*", name: "wood", quantity: 1 } },
            output: { type: "item", code: "game:largegearsection-wood" } },
          { ingredientPattern: "PL", ingredients: {
              "P": { type: "item", code: "*:plank-*", quantity: 8 },
              "L": { type: "block", code: "log-placed-*-ud", name: "wood" } },
            output: { type: "block", code: "game:woodentoggle-ns" } },
        ]
        """;

    sealed class Log : LoggerBase
    {
        public readonly List<string> Lines = [];
        protected override void LogImpl(EnumLogType logType, string format, params object[] args) => Lines.Add(logType + " " + string.Format(format, args));
    }

    static (Asset asset, Log log) Run(string text)
    {
        var asset = new Asset(Encoding.UTF8.GetBytes(text), ModRepairs.BiodiversityTreesRecipes, null);
        var log = new Log();
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server) { Assets = new() { [asset.Location] = asset }, allAssetsLoaded = true }, log);
        return (asset, log);
    }

    static JToken Read(Asset asset) => JToken.Parse(Encoding.UTF8.GetString(asset.Data));

    /// <summary>Why the recipes are broken. If this fails, the game matches such names itself and the repair can go.</summary>
    [Fact]
    public void The_game_finds_nothing_once_the_wood_is_filled_in()
    {
        var plank = new AssetLocation("game:plank-aged");
        Assert.False(WildcardUtil.Match(new AssetLocation("*:plank-aged"), plank, null));
        Assert.True(WildcardUtil.Match(new AssetLocation("*:plank-*"), plank, null));
    }

    [Fact]
    public void Broken_planks_take_any_plank_and_nothing_else_changes()
    {
        var expected = JToken.Parse(Broken);
        expected[0]!["ingredients"]!["S"]!["code"] = "*:plank-*";
        foreach (var key in new[] { "P", "A" }) ((JObject)expected[1]!["ingredients"]![key]!).Remove("name");

        var (asset, log) = Run(Broken);

        Assert.True(JToken.DeepEquals(expected, Read(asset)), Read(asset).ToString());
        Assert.True(asset.IsPatched);
        Assert.Contains("Biodiversity: Trees", Assert.Single(log.Lines));
        Assert.Contains("2 recipes", log.Lines[0]);
    }

    [Fact]
    public void Running_twice_changes_nothing_more()
    {
        var repaired = Encoding.UTF8.GetString(Run(Broken).asset.Data);
        var (asset, log) = Run(repaired);
        Assert.Equal(repaired, Encoding.UTF8.GetString(asset.Data));
        Assert.Empty(log.Lines);
    }

    /// <summary>What the mod's next version looks like, and codes of one mod, which the game fills in correctly.</summary>
    [Theory]
    [InlineData("""{ ingredients: { "S": { type: "item", tags: ["resource-plank"], name: "wood" } }, output: { code: "game:sail-large-oak" } }""")]
    [InlineData("""{ ingredients: { "S": { type: "item", code: "bdtree:plank-{plank}" } }, output: { code: "game:sail-large-oak" } }""")]
    [InlineData("""{ ingredients: { "S": { type: "item", code: "bdtree:plank-*", name: "wood" } }, output: { code: "game:sail-large-oak" } }""")]
    public void A_file_without_the_mistake_is_not_touched(string text)
    {
        var (asset, log) = Run(text);
        Assert.Equal(text, Encoding.UTF8.GetString(asset.Data));
        Assert.False(asset.IsPatched);
        Assert.Empty(log.Lines);
    }

    /// <summary>With the name gone, "{wood}" in the output would never be filled in.</summary>
    [Theory]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-*", name: "wood" } }, output: { code: "game:fence-{wood}" } }""")]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-{wood}" }, "B": { code: "game:beam-{wood}" } }, output: { code: "game:sail-large-oak" } }""")]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-{wood}" }, "B": { code: "game:beam-*", name: "wood" } }, output: { code: "game:sail-large-oak" } }""")]
    public void A_name_that_is_used_elsewhere_is_left_alone(string text)
    {
        var (asset, log) = Run(text);
        Assert.Equal(text, Encoding.UTF8.GetString(asset.Data));
        Assert.Empty(log.Lines);
    }

    /// <summary>An empty name is none, and with a "*" left after filling in the wood, the game does find planks.</summary>
    [Theory]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-*", name: null } }, output: { code: "game:sail-large-oak" } }""")]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-*", name: "" } }, output: { code: "game:sail-large-oak" } }""")]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-{wood}-*" } }, output: { code: "game:sail-large-oak" } }""")]
    [InlineData("""{ ingredients: { "S": { code: "*:plank-*-*", name: "wood" } }, output: { code: "game:sail-large-oak" } }""")]
    public void Planks_that_the_game_finds_are_left_alone(string text)
    {
        var (asset, log) = Run(text);
        Assert.Equal(text, Encoding.UTF8.GetString(asset.Data));
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void A_name_that_the_broken_ingredient_itself_uses_is_left_alone()
    {
        const string text = """{ ingredients: { "S": { code: "*:plank-*", name: "wood", returnedStack: { code: "game:stick-{wood}" } } }, output: { code: "game:sail-large-oak" } }""";
        var (asset, log) = Run(text);
        Assert.Equal(text, Encoding.UTF8.GetString(asset.Data));
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void One_odd_recipe_does_not_stop_the_others()
    {
        var (asset, log) = Run("""
            [ { ingredients: { "S": { code: "game:stick", name: { odd: 1 } }, "P": { code: "*:plank-{plank}" } }, output: { code: "game:sail" } },
              { output: { code: "game:sail" } },
              { ingredients: { "S": { code: "*:plank-{plank}", allowedVariants: ["oak"] } }, output: { code: "game:sail-large-oak" } } ]
            """);
        Assert.Equal("*:plank-*", (string?)Read(asset)[2]!["ingredients"]!["S"]!["code"]);
        Assert.Equal("oak", (string?)Read(asset)[2]!["ingredients"]!["S"]!["allowedVariants"]![0]);
        Assert.StartsWith("Notification", Assert.Single(log.Lines));
    }

    /// <summary>The game has to read the repaired recipe as one that takes planks of the game and of the mod.</summary>
    [Fact]
    public void The_game_reads_the_repaired_recipes()
    {
        var recipes = Read(Run(Broken).asset).ToObject<GridRecipe[]>("bdtree");
        foreach (var plank in new[] { recipes[0].Ingredients!["S"], recipes[1].Ingredients!["P"], recipes[1].Ingredients!["A"] })
        {
            Assert.True(string.IsNullOrEmpty(plank.Name));
            foreach (var code in new[] { "game:plank-aged", "bdtree:plank-yew" }) Assert.True(WildcardUtil.Match(plank.Code, new AssetLocation(code), plank.AllowedVariants));
        }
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
    public void Nothing_happens_with_the_setting_off()
    {
        MF.Config.RepairBiodiversityTreesRecipes = false;
        var (asset, log) = Run(Broken);
        Assert.Equal(Broken, Encoding.UTF8.GetString(asset.Data));
        Assert.Empty(log.Lines);
    }

    [Fact]
    public void Without_the_mod_nothing_happens()
    {
        var log = new Log();
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server) { Assets = [], allAssetsLoaded = true }, log);
        Assert.Empty(log.Lines);
    }

    /// <summary>The game itself reports a file it can't read, so loading must go on.</summary>
    [Fact]
    public void A_file_that_cannot_be_read_is_left_to_the_game()
    {
        var (asset, log) = Run("[ { ingredients: ");
        Assert.Equal("[ { ingredients: ", Encoding.UTF8.GetString(asset.Data));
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
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server) { Assets = files, allAssetsLoaded = true }, log);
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
        ModRepairs.Run(new AssetManager("", EnumAppSide.Server) { Assets = new() { [debris.Location] = debris }, allAssetsLoaded = true }, log);
        Assert.Empty(log.Lines);
    }
}
