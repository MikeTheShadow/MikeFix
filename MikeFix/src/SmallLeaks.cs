using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.Client;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>The game stops the menu's music when a world is entered, but keeps it decoded, and its copy for the sound card.</summary>
internal static class MenuMusic
{
    static readonly FieldInfo? introMusic = AccessTools.Field(typeof(ScreenManager), "IntroMusic"), shouldStop = AccessTools.Field(typeof(ScreenManager), "introMusicShouldStop");

    /// <summary>On the main thread. True once there is nothing left to do.</summary>
    public static bool Free()
    {
        if (!MF.Config.FreeMenuMusic || introMusic?.GetValue(null) is not LoadedSoundNative music) return true;
        // It fades out first, and until it is told to stop it may be played again.
        if (shouldStop?.GetValue(null) is not true || !music.HasStopped) return false;
        // The sound itself stays: the game still asks it whether it has stopped.
        music.Dispose();
        SoundMemoryPatch.Drop(music);
        return true;
    }
}

/// <summary>The list of chunks the server has just sent keeps them until others take their place, also those it has unloaded since.</summary>
internal static class SentChunksPatch
{
    static FieldInfo? list, elements;
    static MethodInfo? clear;

    public static void Apply(Harmony harmony)
    {
        var system = typeof(Vintagestory.Server.ServerMain).Assembly.GetType("Vintagestory.Server.ServerSystemSendChunks") ?? throw new TypeLoadException("ServerSystemSendChunks");
        list = AccessTools.Field(system, "chunksToSend") ?? throw new MissingFieldException("ServerSystemSendChunks.chunksToSend");
        elements = AccessTools.Field(list.FieldType, "elements") ?? throw new MissingFieldException("FastList.elements");
        clear = AccessTools.Method(list.FieldType, "Clear") ?? throw new MissingMethodException("FastList.Clear");
        var send = AccessTools.Method(system, "sendAndEnqueueChunks") ?? throw new MissingMethodException("ServerSystemSendChunks.sendAndEnqueueChunks");
        harmony.Patch(send, postfix: new HarmonyMethod(typeof(SentChunksPatch), nameof(Sent)) { priority = Priority.Last });
    }

    static void Sent(object __instance)
    {
        if (MF.Config.FreeSentChunks && list!.GetValue(__instance) is { } sent) Forget(sent, elements!, clear!);
    }

    internal static void Forget(object sent, FieldInfo elements, MethodInfo clear)
    {
        clear.Invoke(sent, null);
        if (elements.GetValue(sent) is Array { Length: > 0 } array) Array.Clear(array);
    }
}

/// <summary>Every page of the handbook has an inventory of its own, only so that nothing in it spoils. One is enough for all.</summary>
internal static class HandbookPageInventoryPatch
{
    static readonly CreativeInventoryTab shared = new(1, "not-used", null);

    public static void Apply(Harmony harmony)
    {
        foreach (var page in new[] { typeof(GuiHandbookItemStackPage), typeof(GuiHandbookMealRecipePage) })
        {
            foreach (var constructor in AccessTools.GetDeclaredConstructors(page, searchForStatic: false).Where(MakesOne))
            {
                harmony.Patch(constructor, transpiler: new HarmonyMethod(typeof(HandbookPageInventoryPatch), nameof(Change)));
            }
        }
    }

    static readonly ConstructorInfo made = AccessTools.Constructor(typeof(CreativeInventoryTab), [typeof(int), typeof(string), typeof(ICoreAPI)]);

    static bool MakesOne(ConstructorInfo constructor) => PatchProcessor.GetOriginalInstructions(constructor).Any(i => i.opcode == OpCodes.Newobj && Equals(i.operand, made));

    static IEnumerable<CodeInstruction> Change(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            if (instruction.opcode == OpCodes.Newobj && Equals(instruction.operand, made))
            {
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(HandbookPageInventoryPatch), nameof(OneForAll))).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
            }
            else yield return instruction;
        }
    }

    internal static CreativeInventoryTab OneForAll(int slots, string id, ICoreAPI? api) =>
        MF.Config.ShareHandbookPageInventory && slots == 1 && api == null ? shared : new CreativeInventoryTab(slots, id, api);
}

/// <summary>JsonObject.ToString() keeps every text it ever made, often whole documents, for as long as the game runs.</summary>
internal static class JsonTextPatch
{
    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.DeclaredMethod(typeof(JsonObject), nameof(ToString)) ?? throw new MissingMethodException("JsonObject.ToString"),
            prefix: new HarmonyMethod(typeof(JsonTextPatch), nameof(Prefix)));

    /// <summary>Short texts are names more often than not, and worth sharing.</summary>
    const int Short = 40;

    static bool Prefix(JToken? ___token, ref string? __result)
    {
        if (!MF.Config.ForgetJsonTexts) return true;
        __result = ___token?.ToString();
        if (__result is { Length: <= Short }) __result = string.Intern(__result);
        return false;
    }
}
