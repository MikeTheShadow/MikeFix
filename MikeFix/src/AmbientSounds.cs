using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace MikeFix;

/// <summary>
/// The client looks for blocks with a sound of their own around the player (creeks, waterfalls, beehives) on another thread, and the main thread then starts those sounds. With "Optimize RAM" on
/// its strongest level they aren't decoded before that, so the game stands still while it decodes one, 10 to 50 ms each. Here, the thread that found them decodes them before it hands over its result.
/// </summary>
internal static class AmbientSoundsPatch
{
    static readonly AccessTools.FieldRef<SystemClientTickingBlocks, Dictionary<FastVec3i, Dictionary<AssetLocation, AmbientSound>>> foundBy =
        AccessTools.FieldRefAccess<SystemClientTickingBlocks, Dictionary<FastVec3i, Dictionary<AssetLocation, AmbientSound>>>("currentAmbientSoundsBySection");

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(SystemClientTickingBlocks), nameof(SystemClientTickingBlocks.OnSeperateThreadGameTick)),
            transpiler: new HarmonyMethod(typeof(AmbientSoundsPatch), nameof(Transpiler)));

    static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var handOver = AccessTools.Method(typeof(ClientMain), nameof(ClientMain.EnqueueMainThreadTask), [typeof(Action), typeof(string)]);
        int found = 0;
        foreach (var ins in instructions)
        {
            if (handOver != null && ins.Calls(handOver))
            {
                found++;
                // The scan is over here, and nothing changes its result until the main thread has taken it.
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(ins.ExtractLabels());
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(AmbientSoundsPatch), nameof(DecodeFound)));
            }
            yield return ins;
        }
        if (found != 1) throw new InvalidOperationException($"expected the scan to hand over its result once, found {found}");
    }

    static void DecodeFound(SystemClientTickingBlocks scan)
    {
        // Without a volume, the game doesn't start them.
        if (ClientSettings.AmbientSoundLevel > 0) Decode(foundBy(scan), ScreenManager.soundAudioData);
    }

    internal static void Decode(Dictionary<FastVec3i, Dictionary<AssetLocation, AmbientSound>> found, IDictionary<AssetLocation, AudioData> sounds)
    {
        if (!MF.Config.DecodeAmbientSoundsEarly) return;
        foreach (var section in found.Values)
        {
            foreach (var location in section.Keys)
            {
                AudioData? sound = null;
                try
                {
                    // One of several sounds is picked at random by the game, when it starts it. The main thread may be adding a sound to this list, then this try is simply lost.
                    if (!location.EndsWithWildCard && sounds.TryGetValue(location.Clone().WithPathAppendixOnce(".ogg"), out sound) && Volatile.Read(ref sound.Loaded) == 0) sound.Load();
                }
                catch (Exception)
                {
                    if (sound != null) Interlocked.CompareExchange(ref sound.Loaded, 0, 1); // the game tries again, and says what is wrong
                }
            }
        }
    }
}
