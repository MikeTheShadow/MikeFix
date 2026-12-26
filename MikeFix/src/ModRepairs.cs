using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;

namespace MikeFix;

/// <summary>
/// Runs the repairs after the game has applied the patches of mods (0.05) and before it reads recipes (1). So those patches get
/// the files as their authors wrote them, and nothing is repaired that one of them already fixes.
/// </summary>
public class ModRepairSystem : ModSystem
{
    public override double ExecuteOrder() => 0.5;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

    public override void AssetsLoaded(ICoreAPI api) => ModRepairs.Run(api.Assets, Mod.Logger);
}

/// <summary>
/// Stopgaps for mistakes in the files of single mods. They change what the server has in memory, never a mod's file. Each looks for the mistake itself, not for a version, so it does nothing once the mod is fixed.
/// </summary>
internal static class ModRepairs
{
    public static readonly AssetLocation BiodiversityTreesRecipes = new("bdtree", "recipes/grid/mechpowerblocks.json");

    public static readonly AssetLocation ExpandedMatterRecipes = new("em", "recipes/grid/blastingpowder.json");
    public static readonly AssetLocation PlantDebris = new("game", "itemtypes/resource/plantdebris.json");

    static readonly Regex placeholder = new(@"\{(\w+)\}");

    public static void Run(IAssetManager assets, ILogger log)
    {
        if (MF.Config.RepairBiodiversityTreesRecipes) Repair(assets, log, BiodiversityTreesRecipes, "Repaired {0} recipes of Biodiversity: Trees that could never be crafted", TakeAnyPlank);
        if (MF.Config.RepairExpandedMatterRecipes) Repair(assets, log, ExpandedMatterRecipes, "Left out {0} recipes of Expanded Matter that need plant debris, which another mod switches off", recipes => IsSwitchedOff(assets, PlantDebris) ? LeaveOut(recipes, "game:plantdebris-") : 0);
    }

    static void Repair(IAssetManager assets, ILogger log, AssetLocation file, string message, System.Func<JToken, int> repair)
    {
        try
        {
            if (assets.TryGet(file) is not { Data: not null } asset) return;
            var json = JToken.Parse(asset.ToText());
            int repaired = repair(json);
            if (repaired == 0) return;
            asset.Data = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
            asset.IsPatched = true;
            log.Notification(message + " ({1})", repaired, file);
        }
        catch (Exception e)
        {
            log.Warning("Could not repair {0}, it stays as it is: {1}", file, e.Message);
        }
    }

    /// <summary>Whether a mod's patch keeps the game from creating what is in this file. If the file isn't there, that isn't known.</summary>
    static bool IsSwitchedOff(IAssetManager assets, AssetLocation file) => assets.TryGet(file) is { Data: not null } asset
        && JToken.Parse(asset.ToText()) is JObject type && type.GetValue("enabled", StringComparison.OrdinalIgnoreCase) is JValue { Value: false };

    /// <summary>Switches off the recipes with an ingredient whose code starts like this.</summary>
    /// <returns>How many recipes were changed.</returns>
    static int LeaveOut(JToken file, string start)
    {
        int count = 0;
        foreach (var recipe in RecipesIn(file))
        {
            if (recipe["enabled"] is JValue { Value: false } || recipe["ingredients"] is not JObject all) continue;
            if (!all.PropertyValues().OfType<JObject>().Any(i => CodeOf(i)?.StartsWith(start) == true)) continue;
            recipe["enabled"] = false;
            count++;
        }
        return count;
    }

    static IEnumerable<JObject> RecipesIn(JToken file) => (file is JArray several ? several : new[] { file }.AsEnumerable()).OfType<JObject>();

    /// <summary>
    /// "*:plank-*" fits the planks of every mod, but only as it stands. If the game fills in the wood, for "{plank}" or because the ingredient
    /// has a name, "*:plank-aged" is left, and WildcardUtil.Match finds nothing for a path without a "*". So leave the wood open.
    /// </summary>
    /// <returns>How many recipes were changed.</returns>
    static int TakeAnyPlank(JToken file) => RecipesIn(file).Count(TakeAnyPlank);

    static bool TakeAnyPlank(JObject recipe)
    {
        if (recipe["ingredients"] is not JObject all) return false;
        var ingredients = all.PropertyValues().OfType<JObject>().ToList();
        var broken = ingredients.Where(IsBroken).ToList();
        if (broken.Count == 0) return false;

        // The wood that is left open must not be needed anywhere else in the recipe.
        var filledIn = new HashSet<string>();
        foreach (var i in broken)
        {
            if (NameOf(i) is { } name) filledIn.Add(name);
            foreach (Match m in placeholder.Matches(CodeOf(i)!)) filledIn.Add(m.Groups[1].Value);
        }
        if (ingredients.Except(broken).Any(i => NameOf(i) is { } name && filledIn.Contains(name))) return false;
        var rest = (JObject)recipe.DeepClone();
        foreach (var i in broken) ((JObject)rest["ingredients"]![((JProperty)i.Parent!).Name]!).Remove("code");
        if (placeholder.Matches(rest.ToString(Formatting.None)).Any(m => filledIn.Contains(m.Groups[1].Value))) return false;
        if (new[] { "allowedVariants", "skipVariants" }.Any(key => recipe[key] is JObject perName && filledIn.Any(perName.ContainsKey))) return false;

        foreach (var i in broken)
        {
            i["code"] = placeholder.Replace(CodeOf(i)!, "*");
            i.Remove("name");
        }
        return true;
    }

    /// <summary>Whether no "*" is left in the path once the game has filled in the wood.</summary>
    static bool IsBroken(JObject ingredient)
    {
        if (CodeOf(ingredient) is not { } code || !code.StartsWith("*:plank-")) return false;
        int open = code.Count(c => c == '*') - 1; // without the one before the colon
        return placeholder.IsMatch(code) ? open == 0 : open == 1 && NameOf(ingredient) != null;
    }

    static string? NameOf(JObject ingredient) => ingredient["name"] is JValue { Value: string { Length: > 0 } name } ? name : null;

    static string? CodeOf(JObject ingredient) => ingredient["code"] is JValue { Value: string code } ? code : null;
}
