using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// The handbook draws a container in a recipe with the liquid it has to hold. If that liquid doesn't exist, because the recipe is meant for a mod that isn't there, the game
/// fails while drawing, which ends it. The container is drawn empty instead, from the next frame on.
/// </summary>
internal static class LiquidPicturePatch
{
    static readonly AccessTools.FieldRef<BlockLiquidContainerBase, Dictionary<string, ItemStack?[]>> contentsOf =
        AccessTools.FieldRefAccess<BlockLiquidContainerBase, Dictionary<string, ItemStack?[]>>("recipeLiquidContents");

    /// <summary>What the game finds for such a liquid from then on. It draws a container with that empty.</summary>
    static readonly ItemStack?[] nothing = [null];

    /// <summary>With this, the field above is looked up when the patch is applied. Were it gone after an update, the feature would be off instead of failing later.</summary>
    static LiquidPicturePatch() { }

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(BlockLiquidContainerBase), nameof(BlockLiquidContainerBase.OnHandbookRecipeRender)),
            finalizer: new HarmonyMethod(typeof(LiquidPicturePatch), nameof(Finalizer)));

    static Exception? Finalizer(Exception? __exception, BlockLiquidContainerBase __instance, ICoreClientAPI capi, IRecipeBase recipe, ItemSlot dummyslot)
    {
        if (__exception == null || !MF.Config.PreventMissingLiquidCrash) return __exception;
        string type, code;
        try
        {
            if (Needed(recipe, dummyslot) is not { } needed || !IsMissing(capi, __instance, needed.Type, needed.Code, __exception)) return __exception;
            (type, code) = needed;
        }
        catch
        {
            return __exception; // the recipe is broken in another way
        }
        var contents = contentsOf(__instance);
        string key = type + "-" + code; // the game's
        if (contents.TryGetValue(key, out var known) && ReferenceEquals(known, nothing)) return __exception; // drawn empty already, so this is something else
        contents[key] = nothing;
        capi.Logger.Warning("[mikefix] A recipe needs {0} in {1}, but there is no such {2}. The handbook shows it empty", code, __instance.Code, type);
        return null;
    }

    /// <summary>The liquid the game looks for, found the same way.</summary>
    static (string Type, string Code)? Needed(IRecipeBase recipe, ItemSlot slot)
    {
        if (recipe is not GridRecipe { ResolvedIngredients: { } ingredients } grid) return null;
        int index = slot.BackgroundIcon.ToInt();
        if (index < 0 || index >= ingredients.Length) return null;
        if (ingredients[index] is not { } ingredient) return null;
        var props = ingredient.RecipeAttributes;
        if (props?.Exists != true || !props["requiresContent"].Exists) props = grid.Attributes?["liquidContainerProps"];
        if (props?.Exists != true) return null;
        var content = props["requiresContent"];
        return content["type"].AsString() is { } type && content["code"].AsString() is { } code ? (type, code) : null;
    }

    /// <summary>Whether the liquid doesn't exist and the error is the one the game makes of that.</summary>
    static bool IsMissing(ICoreClientAPI capi, Block container, string type, string code, Exception e)
    {
        if (code.Contains('*'))
        {
            if (e is not DivideByZeroException) return false; // the game picks one of those it found, by the time
            var wanted = AssetLocation.Create(code, container.Code.Domain);
            var kind = type == "block" ? EnumItemClass.Block : EnumItemClass.Item;
            return !capi.World.Collectibles.Any(c => c.ItemClass == kind && WildcardUtil.Match(wanted, c.Code) && BlockLiquidContainerBase.GetContainableProps(new ItemStack(c)) != null);
        }
        if (e.GetType() != typeof(Exception) || e.InnerException != null) return false; // thrown by the stack's constructor; errors of the graphics have others inside
        var location = new AssetLocation(code);
        return type == "item" ? capi.World.GetItem(location) == null : capi.World.GetBlock(location) == null;
    }
}
