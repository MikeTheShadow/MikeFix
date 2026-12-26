using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;

namespace MikeFix;

/// <summary>
/// Hands out one JsonObject per distinct content. Only whole trees are shared: a JToken knows its parent,
/// so a subtree used in two places would break anything that walks the tree (JsonObject.AsObject does).
/// </summary>
internal sealed class JsonPool
{
    readonly Dictionary<string, JsonObject> byHash = [];
    /// <summary>What each object seen so far was replaced with, so one that is used often is only read once.</summary>
    readonly Dictionary<JsonObject, JsonObject> known = new(ReferenceEqualityComparer.Instance);

    public int Replaced;
    public long CharsShared;
    public int Distinct => byHash.Count;

    /// <summary>Unless a mod has put another in its place meanwhile: this runs while the game does.</summary>
    public void ShareIn(ref JsonObject field)
    {
        var json = Volatile.Read(ref field);
        if (Share(json) is { } shared) Interlocked.CompareExchange(ref field, shared, json);
    }

    public JsonObject? Share(JsonObject? json)
    {
        var token = json?.Token;
        if (json == null || token == null) return json;
        // A mod's own kind may carry fields that its JSON doesn't show.
        if (json.GetType().Assembly != typeof(JsonObject).Assembly) return json;
        if (known.TryGetValue(json, out var seen))
        {
            if (!ReferenceEquals(seen, json)) Replaced++;
            return seen;
        }
        string text = token.ToString(Formatting.None);
        // The game also uses a read-only kind of JsonObject, which must not end up where it writes.
        string hash = json.GetType().Name + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (byHash.TryGetValue(hash, out var first))
        {
            Replaced++;
            CharsShared += text.Length;
            return known[json] = first;
        }
        return byHash[hash] = known[json] = json;
    }

    public void Report(ILogger log, EnumAppSide side, string what, Stopwatch sw) =>
        log.Notification("[{0}] Shared {1}: {2:N0} JSON trees now reuse one of {3:N0} distinct ones (~{4:N0} chars no longer duplicated) in {5} ms",
            side, what, Replaced, Distinct, CharsShared, sw.ElapsedMilliseconds);
}

/// <summary>
/// Attribute JSON on grid recipes (above all their outputs, one per recipe) and on creative inventory stacks.
/// The recipes, outputs and stacks themselves stay separate. Pools are not shared with block/item attributes,
/// so a mod that edits a block's attributes at runtime can't reach a recipe.
/// </summary>
internal static class StackAttributeSharing
{
    public static void Run(ICoreAPI api, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var recipes = new JsonPool();
        ShareRecipes(api.World.GridRecipes ?? [], recipes);
        recipes.Report(log, api.Side, "grid recipe attributes", sw);

        sw.Restart();
        var stacks = new JsonPool();
        ShareCreativeStacks(api.World.Collectibles, stacks);
        stacks.Report(log, api.Side, "creative inventory stack attributes", sw);
    }

    public static void ShareRecipes(IEnumerable<GridRecipe?> recipes, JsonPool pool)
    {
        foreach (var recipe in recipes)
        {
            if (recipe == null) continue;
            recipe.Attributes = pool.Share(recipe.Attributes);
            Share(recipe.Output, pool);
            foreach (var ingredient in recipe.ResolvedIngredients ?? []) Share(ingredient, pool);
        }
    }

    static void Share(CraftingRecipeIngredient? ingredient, JsonPool pool)
    {
        if (ingredient == null) return;
        ingredient.Attributes = pool.Share(ingredient.Attributes);
        ingredient.RecipeAttributes = pool.Share(ingredient.RecipeAttributes);
    }

    public static void ShareCreativeStacks(IEnumerable<CollectibleObject?> collectibles, JsonPool pool)
    {
        foreach (var collectible in collectibles)
        {
            foreach (var tab in collectible?.CreativeInventoryStacks ?? [])
            {
                foreach (var stack in tab?.Stacks ?? [])
                {
                    if (stack != null) stack.Attributes = pool.Share(stack.Attributes);
                }
            }
        }
    }
}

/// <summary>
/// Entity types made from variants repeat the same behavior configs (AI tasks, health, drops...). The game
/// wraps each one in a read-only JsonObject, so types can point at the same one. EntityProperties.Attributes
/// is left alone: the game writes into it.
/// </summary>
internal static class EntityBehaviorSharing
{
    public static void Run(ICoreAPI api, ILogger log)
    {
        var sw = Stopwatch.StartNew();
        var pool = new JsonPool();
        Share(api.World.EntityTypes, pool);
        pool.Report(log, api.Side, "entity behavior configs", sw);
    }

    public static void Share(IEnumerable<EntityProperties?> types, JsonPool pool)
    {
        foreach (var type in types)
        {
            Share(type?.Server?.BehaviorsAsJsonObj, pool);
            Share(type?.Client?.BehaviorsAsJsonObj, pool);
        }
    }

    static void Share(JsonObject?[]? configs, JsonPool pool)
    {
        for (int i = 0; i < configs?.Length; i++) configs[i] = pool.Share(configs[i]);
    }
}
