using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class BuildingHelpTests
{
    static T Make<T>(System.Func<string, object?[]?, object?> answer) where T : class
    {
        var made = DispatchProxy.Create<T, CraftingSearchTests.Fake>();
        ((CraftingSearchTests.Fake)(object)made).Answer = answer;
        return made;
    }

    /// <summary>A boat of its own in a small world that counts how often everything in it is gone through.</summary>
    sealed class Boat
    {
        public int Searches;
        public readonly RightClickConstruction Building = new();
        public Boat()
        {
            var items = new[] { "plank-oak", "plank-birch", "log-oak", "log-birch", "rope", "resin" }.Select((code, i) => new Item(i + 1) { Code = new AssetLocation("game", code) }).ToList();
            var log = Make<ILogger>((_, _) => null);
            var world = Make<IWorldAccessor>((name, args) =>
            {
                if (name == "get_Collectibles") { Searches++; return items.Cast<CollectibleObject>().ToList(); }
                return name switch { "get_Logger" => log, "GetItem" when args![0] is AssetLocation code => items.FirstOrDefault(i => i.Code.Equals(code)), _ => null };
            });
            var api = Make<ICoreAPI>((name, _) => name == "get_World" ? world : null);
            foreach (var item in items) AccessTools.Field(typeof(CollectibleObject), "api").SetValue(item, api);
            static ConstructionIngredient Wants(string code, int quantity, string? store = null) => new() { Type = EnumItemClass.Item, Code = new AssetLocation("game", code), Quantity = quantity, StoreWildCard = store };
            Building.LateInit(
            [
                new(),
                new() { RequireStacks = [Wants("log-*", 9, "wood"), Wants("rope", 2)] },
                new() { RequireStacks = [Wants("plank-{wood}", 16)] },
                new() { RequireStacks = [Wants("rope", 1), Wants("not-in-this-pack", 1)] },
                new() { RequireStacks = [Wants("plank-*", 20), Wants("resin", 4)] },
                new() { RequireStacks = [] },
                new(),
            ], api, () => new Vec3d(), "a test");
        }
        public WorldInteraction[]? Ask() => Building.GetInteractionHelp(null!, null!);
    }

    static string Text(WorldInteraction[]? help) => help == null ? "none" : string.Join("; ", help.Select(w =>
        $"{w.ActionLangCode} {w.MouseButton} {Stacks(w.Itemstacks)} / {(w.GetMatchingStacks == null ? "-" : Stacks(w.GetMatchingStacks(w, null!, null!)))}"));
    static string Stacks(ItemStack[]? stacks) => stacks == null ? "none" : string.Join(",", stacks.Select(s => $"{s.StackSize}x{s.Collectible.Code}"));

    static void With(Action<Harmony> test)
    {
        var before = MF.Config; var harmony = new Harmony("mikefix-tests-building-help");
        try { MF.Config = new MikeFixConfig(); test(harmony); }
        finally { MF.Config = before; harmony.UnpatchAll(harmony.Id); }
    }

    /// <summary>What a player and the server may do to a boat, in any order. The same is done without MikeFix.</summary>
    static List<string> Play(int seed, out int searches)
    {
        var random = new Random(seed); var boat = new Boat(); var shown = new List<string>();
        for (int i = 0; i < 200; i++)
        {
            switch (random.Next(12))
            {
                case 0: boat.Building.CurrentCompletedStage = random.Next(7); break;
                case 1: boat.Building.StoredWildCards["wood"] = random.Next(2) == 0 ? "oak" : "birch"; break;
                case 2: boat.Building.StoredWildCards.Remove("wood"); break;
                case 3: boat.Building.StoredWildCards["metal"] = "iron"; break;
            }
            shown.Add(Text(boat.Ask()));
        }
        searches = boat.Searches;
        return shown;
    }

    [Fact]
    public void The_same_help_is_shown_whatever_happens_to_the_boat() => With(harmony =>
    {
        int less = 0;
        var game = Enumerable.Range(0, 50).Select(seed => (Shown: Play(seed, out int n), n)).ToList();
        BuildingHelpPatch.Apply(harmony);
        for (int seed = 0; seed < game.Count; seed++)
        {
            Assert.Equal(game[seed].Shown, Play(seed, out int n));
            if (n < game[seed].n) less++;
        }
        Assert.Equal(game.Count, less);
        Assert.Contains(game, g => g.Shown.Any(s => s.Contains("9xgame:log-oak,9xgame:log-birch")));
        Assert.Contains(game, g => g.Shown.Any(s => s.Contains("16xgame:plank-birch")));

        MF.Config = new MikeFixConfig { RememberBuildingHelp = false };
        Assert.Equal(game[0].Shown, Play(0, out int off));
        Assert.Equal(game[0].n, off);
    });

    [Fact]
    public void Everything_is_gone_through_once_per_stage() => With(harmony =>
    {
        BuildingHelpPatch.Apply(harmony);
        var boat = new Boat();
        for (int i = 0; i < 50; i++) boat.Ask();
        Assert.Equal(2, boat.Searches); // two materials
        boat.Building.CurrentCompletedStage = 1;
        for (int i = 0; i < 50; i++) boat.Ask();
        Assert.Equal(3, boat.Searches); // which wood isn't known yet, so nothing is found, once
        boat.Building.StoredWildCards["wood"] = "oak";
        for (int i = 0; i < 50; i++) Assert.Contains("16xgame:plank-oak", Text(boat.Ask()));
        Assert.Equal(4, boat.Searches);
        var other = new Boat();
        other.Ask();
        Assert.Equal(2, other.Searches); // each boat has its own
    });
}
