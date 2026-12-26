using System;
using System.Text.RegularExpressions;
using HarmonyLib;
using Vintagestory.API.Client;

namespace MikeFix;

/// <summary>
/// Opening the handbook or switching tabs searches for nothing. The game turns that into the pattern "()", which
/// matches before every character of every page and at its end: millions of matches, only to be counted. That
/// count is the length of the text plus one. Attribute Rendering Library's own search counts the same way.
/// </summary>
internal static class HandbookSearch
{
    const string Nothing = "()";

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GuiDialog), nameof(GuiDialog.CountMatches), [typeof(string), typeof(Regex)])
            ?? throw new MissingMethodException("GuiDialog.CountMatches"),
            prefix: new HarmonyMethod(typeof(HandbookSearch), nameof(Prefix)));

    static bool Prefix(string? text, Regex? regex, ref int __result)
    {
        if (text == null || regex?.ToString() != Nothing || !MF.Config.SpeedUpHandbookSearch) return true;
        __result = text.Length + 1;
        return false;
    }
}
