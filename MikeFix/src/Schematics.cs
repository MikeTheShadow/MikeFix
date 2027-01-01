using HarmonyLib;
using Vintagestory.API.Common;

namespace MikeFix;

/// <summary>
/// The server keeps the structures it has considered building. Turning one fills several dictionaries and lists, and they
/// keep the room that took. It is given back right after the game's own Pack, by the thread that called it: any other
/// thread can't know whether someone is just filling them again, and a structure that loses blocks stays broken in the land.
/// </summary>
internal static class SchematicsPatch
{
    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(BlockSchematic), nameof(BlockSchematic.Pack)), postfix: new HarmonyMethod(typeof(SchematicsPatch), nameof(Packed)));

    static void Packed(BlockSchematic __instance)
    {
        if (!MF.Config.TrimStructureSchematics) return;
        __instance.BlocksUnpacked?.TrimExcess();
        __instance.FluidsLayerUnpacked?.TrimExcess();
        __instance.BlockEntitiesUnpacked?.TrimExcess();
        __instance.DecorsUnpacked?.TrimExcess();
        __instance.EntitiesUnpacked?.TrimExcess();
        __instance.ModDataUnpacked?.TrimExcess();
        __instance.Indices?.TrimExcess();
        __instance.BlockIds?.TrimExcess();
        __instance.DecorIndices?.TrimExcess();
        __instance.DecorIds?.TrimExcess();
        __instance.BlockEntities?.TrimExcess();
        __instance.Entities?.TrimExcess();
        __instance.ModData?.TrimExcess();
    }
}
