using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// A chiselled block is a list of boxes, each packed into one number: six edges of four bits and the material. To turn it by a
/// quarter, the game makes a matrix with three sines and cosines, two vectors and a new box for each of them. A quarter turn only
/// swaps edges and counts some from the other side, which can be done with the packed number.
/// </summary>
internal static class ChiselledTurningPatch
{
    static readonly MethodInfo method = AccessTools.Method(typeof(BlockEntityMicroBlock), nameof(BlockEntityMicroBlock.TransformList));
    static readonly GameMethod turning = new(nameof(MikeFixConfig.FasterChiselledTurning), 
    [
        method,
        .. AccessTools.GetDeclaredMethods(typeof(BlockEntityMicroBlock)).Where(m => m.Name is nameof(BlockEntityMicroBlock.FromUint) or nameof(BlockEntityMicroBlock.ToUint)),
        .. AccessTools.GetDeclaredMethods(typeof(Cuboidi)).Where(m => m.Name == nameof(Cuboidi.RotatedCopy)),
    ]);

    public static void Apply(Harmony harmony) =>
        harmony.Patch(method, prefix: new HarmonyMethod(typeof(ChiselledTurningPatch), nameof(Before)));

    static bool Before(int degrees, EnumAxis? flipAroundAxis, List<uint>? list)
    {
        if (list == null || !MF.Config.FasterChiselledTurning || flipAroundAxis.HasValue || degrees % 90 != 0 || !turning.IsUnchanged) return true;
        var boxes = CollectionsMarshal.AsSpan(list);
        foreach (uint box in boxes) if (!IsUpright(box)) return true;
        int turns = GameMath.Mod(degrees / 90, 4);
        foreach (ref uint box in boxes) box = Turn(box, turns);
        return false;
    }

    /// <summary>Whether each edge is on the side it should be. The game would swap them.</summary>
    internal static bool IsUpright(uint box) =>
        (box & 15) <= (box >> 12 & 15) + 1 && (box >> 4 & 15) <= (box >> 16 & 15) + 1 && (box >> 8 & 15) <= (box >> 20 & 15) + 1;

    /// <summary>From low to high: x1, y1, z1, then x2, y2 and z2 less one, then the material.</summary>
    internal static uint Turn(uint box, int turns)
    {
        uint x1 = box & 15, z1 = box >> 8 & 15, x2 = box >> 12 & 15, z2 = box >> 20 & 15;
        (x1, z1, x2, z2) = turns switch
        {
            1 => (15 - z2, x1, 15 - z1, x2),
            2 => (15 - x2, 15 - z2, 15 - x1, 15 - z1),
            3 => (z1, 15 - x2, z2, 15 - x1),
            _ => (x1, z1, x2, z2),
        };
        return box & 0xFF0F00F0 | x1 | z1 << 8 | x2 << 12 | z2 << 20;
    }
}
