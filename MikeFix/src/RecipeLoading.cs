using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.Client.NoObf;
using Vintagestory.ServerMods;

namespace MikeFix;

/// <summary>
/// The game notes for each ingredient which recipes use it, and to avoid noting one twice compares it with
/// every recipe already there. For a hammer or a stick that is thousands of comparisons per recipe, on the
/// server while loading and again on the client. A set answers the same question at once.
/// </summary>
internal static class RecipeIndexPatch
{
    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(CraftingRecipeIngredient), "AddToFastSearchRecipes"),
            transpiler: new HarmonyMethod(typeof(RecipeIndexPatch), nameof(Transpiler)));
    }

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (ins.operand is MethodInfo { Name: nameof(ListExtensions.AddIfNotPresent) } m && m.DeclaringType == typeof(ListExtensions))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RecipeIndexPatch), nameof(AddIfNotPresent))).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 AddIfNotPresent call, found {replaced}");
    }

    /// <summary>True while GridRecipeLoadingPatch is resolving fresh, unique recipes one by one in order.</summary>
    [ThreadStatic] internal static bool SequentialUniqueRecipes;

    public static void AddIfNotPresent(List<IRecipeBase> recipes, IRecipeBase recipe)
    {
        if (!MF.Config.SpeedUpRecipeLoading || recipe == null)
        {
            recipes.AddIfNotPresent(recipe!);
            return;
        }
        // Fast path: the same recipe asking again for its next slot (usually identical reference).
        if (recipes.Count > 0 && (ReferenceEquals(recipes[^1], recipe) || recipe.Equals(recipes[^1]))) return;
        if (SequentialUniqueRecipes)
        {
            recipes.Add(recipe);
            return;
        }
        KnownItems<IRecipeBase>.AddIfNotPresent(recipes, recipe);
    }
}

/// <summary>
/// Reads the grid recipes and works out their variants on all cores: "any wood, any metal" becomes one recipe
/// per combination, over a hundred thousand in all. Resolving and registering them, which writes to the
/// world, then happens on the game's own thread and in the game's order.
/// </summary>
internal static class GridRecipeLoadingPatch
{
    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(RecipeLoader), nameof(RecipeLoader.AssetsLoaded)),
            transpiler: new HarmonyMethod(typeof(GridRecipeLoadingPatch), nameof(Transpiler)));

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (ins.operand is MethodInfo { Name: nameof(RecipeLoader.LoadRecipes), IsGenericMethod: true } m && m.GetGenericArguments()[0] == typeof(GridRecipe))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(GridRecipeLoadingPatch), nameof(Load))).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced != 1) throw new InvalidOperationException($"expected 1 LoadRecipes<GridRecipe> call, found {replaced}");
    }

    sealed class Parsed
    {
        public required AssetLocation Location;
        public required JToken Json;
        public GridRecipe? Recipe;
        public List<IRecipeBase>? Variants;
        public Exception? Error;
    }

    static void Load(ICoreServerAPI api, string name, string path, bool classExclusiveRecipes, Action<IRecipeBase> register)
    {
        // Mods that change how a recipe is loaded expect to be asked for each one.
        var one = AccessTools.Method(typeof(RecipeLoader), nameof(RecipeLoader.LoadRecipe));
        bool untouched = Harmony.GetPatchInfo(one) == null;
        if (!MF.Config.SpeedUpRecipeLoading || !untouched)
        {
            if (MF.Config.SpeedUpRecipeLoading) StepAside.NotePatched(nameof(MikeFixConfig.SpeedUpRecipeLoading), one);
            RecipeLoader.LoadRecipes<GridRecipe>(api, name, path, classExclusiveRecipes, register);
            return;
        }

        var files = ParallelJson.GetMany<JToken>(api.Assets, api.Logger, path, null);
        var recipes = new List<Parsed>();
        foreach (var (location, json) in files)
        {
            if (json is JObject) recipes.Add(new() { Location = location, Json = json });
            else if (json is JArray several) foreach (var token in several) recipes.Add(new() { Location = location, Json = token });
        }

        Threads.For(recipes.Count, i =>
        {
            var parsed = recipes[i];
            try
            {
                var recipe = parsed.Recipe = parsed.Json.ToObject<GridRecipe>(parsed.Location.Domain);
                if (recipe == null || !recipe.Enabled) return;
                if (!classExclusiveRecipes) recipe.RequiresTrait = null;
                recipe.Name ??= parsed.Location;
                recipe.OnParsed(api.World);
                parsed.Variants = recipe.GenerateRecipesForAllIngredientCombinations(api.World).ToList();
            }
            catch (Exception e) { parsed.Error = e; }
        });

        int count = 0, failed = 0;
        RecipeIndexPatch.SequentialUniqueRecipes = true;
        try
        {
            foreach (var parsed in recipes)
            {
                // The game stops at a recipe that throws, too.
                if (parsed.Error != null) ExceptionDispatchInfo.Throw(parsed.Error);
                if (parsed.Recipe == null)
                {
                    api.Logger.Error($"Failed to parse {name} recipe: {parsed.Location}");
                    continue;
                }
                foreach (var variant in parsed.Variants ?? [])
                {
                    if (variant.Resolve(api.World, "RecipeLoader")) register(variant);
                    else failed++;
                }
                parsed.Variants = null;
                count++;
            }
        }
        finally { RecipeIndexPatch.SequentialUniqueRecipes = false; }
        string unresolved = failed > 0 ? $", failed to resolve {failed} recipes" : "";
        api.Logger.Event($"{count} {name} recipes loaded from {files.Count} files{unresolved}");
        RecipeBase.CollectiblePreSearchResultsCache.Clear();
    }
}

/// <summary>
/// The client reads the grid recipes on its main thread, after the textures are done. They only need the
/// blocks and items, so here that starts as soon as those are there, while shapes and textures are loaded.
/// </summary>
internal static class ClientRecipesPatch
{
    const string GridRecipes = "gridrecipes";

    static readonly AccessTools.FieldRef<ClientSystemStartup, ClientMain> gameOf = AccessTools.FieldRefAccess<ClientSystemStartup, ClientMain>("game");
    static readonly AccessTools.FieldRef<ClientSystemStartup, Packet_ServerAssets?> assetsOf = AccessTools.FieldRefAccess<ClientSystemStartup, Packet_ServerAssets?>("pkt_srvrassets");
    static readonly System.Func<ClientSystemStartup, bool> finish = AccessTools.MethodDelegate<System.Func<ClientSystemStartup, bool>>(AccessTools.Method(typeof(ClientSystemStartup), "FinishAssetLoadingIfUnfinished"));
    static readonly ConditionalWeakTable<ClientSystemStartup, Reading> reading = new();

    sealed class Reading
    {
        public required Thread Thread;
        public Exception? Error;
    }

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "ResolveBlockItemStacks"), postfix: new HarmonyMethod(typeof(ClientRecipesPatch), nameof(Start)));
        harmony.Patch(AccessTools.Method(typeof(ClientSystemStartup), "HandleServerAssets_Step11"), prefix: new HarmonyMethod(typeof(ClientRecipesPatch), nameof(Step11Prefix)));
    }

    static void Start(ClientSystemStartup __instance)
    {
        if (!MF.Config.SpeedUpRecipeLoading || assetsOf(__instance) is not { } assets || reading.TryGetValue(__instance, out _)) return;
        var game = gameOf(__instance);
        Reading state = null!;
        state = new Reading
        {
            Thread = new Thread(() =>
            {
                try { Read(game, assets, code => code == GridRecipes); }
                catch (Exception e) { state.Error = e; }
            }) { IsBackground = true, Name = "mikefix-recipes" }
        };
        reading.Add(__instance, state);
        state.Thread.Start();
    }

    static void Read(ClientMain game, Packet_ServerAssets assets, System.Func<string, bool> which)
    {
        for (int i = 0; i < assets.RecipesCount; i++)
        {
            var packet = assets.Recipes[i];
            if (!which(packet.Code)) continue;
            var registry = game.GetCustomRegistry(packet.Code);
            bool isGrid = registry is RecipeRegistryGeneric<GridRecipe>;
            if (registry is RecipeRegistryGeneric<GridRecipe> grid) grid.Recipes.EnsureCapacity(grid.Recipes.Count + packet.Quantity);
            bool prev = RecipeIndexPatch.SequentialUniqueRecipes;
            if (isGrid) RecipeIndexPatch.SequentialUniqueRecipes = true;
            try { registry.FromBytes(game, packet.Quantity, packet.Data); }
            finally { RecipeIndexPatch.SequentialUniqueRecipes = prev; }
        }
    }

    /// <summary>Does what the game's method does, but for the recipes that have already been read.</summary>
    static bool Step11Prefix(ClientSystemStartup __instance)
    {
        if (!reading.TryGetValue(__instance, out var state)) return true;
        reading.Remove(__instance);
        state.Thread.Join();
        if (state.Error != null) ExceptionDispatchInfo.Throw(state.Error);
        var game = gameOf(__instance);
        Read(game, assetsOf(__instance)!, code => code != GridRecipes);
        game.Logger.Notification("Server assets loaded");
        assetsOf(__instance) = null;
        finish(__instance);
        return false;
    }
}
