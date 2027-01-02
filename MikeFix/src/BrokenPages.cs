using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// A recipe or an item with a mistake in its data makes the game fail while it builds the handbook page of an item. Nothing catches that when the page is opened with a
/// click, so the game ends. Such a page gives its name and asks for the log instead, which has the whole error.
/// </summary>
internal static class BrokenPagePatch
{
    sealed class Notice(ICoreClientAPI capi, string page) : RichTextComponent(capi,
        $"MikeFix prevented a crash when trying to load this page.\n\nPage: {page}\n\nTo report it, please send the log file client-main.log. It says what went wrong.\n", CairoFont.WhiteSmallText());

    /// <summary>How the game opens a folder. Replaced in tests.</summary>
    internal static System.Action<ICoreClientAPI, string> OpenFolder = (capi, folder) => capi.PlatformUtils.OpenWithDefaultSchemaHandler(folder);

    static void OpenLogs(ICoreClientAPI capi)
    {
        try { OpenFolder(capi, GamePaths.Logs); }
        catch (Exception e)
        {
            capi.Logger.Warning("[mikefix] Could not open the logs folder: {0}", e.Message);
            capi.ShowChatMessage("The logs folder could not be opened. It is here: " + GamePaths.Logs);
        }
    }

    /// <summary>The version stays the same for many builds, so the log says which one it is.</summary>
    internal static readonly string Build = Stamp(typeof(BrokenPagePatch).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string Stamp(string? version) => version?.Split('+') is [_, var stamp, ..] && !string.IsNullOrWhiteSpace(stamp) ? stamp[..Math.Min(7, stamp.Length)] : "unknown";

    static readonly ConditionalWeakTable<GuiHandbookItemStackPage, object> logged = new();

    public static void Apply(Harmony harmony) =>
        harmony.Patch(AccessTools.Method(typeof(GuiHandbookItemStackPage), "GetPageText", [typeof(ICoreClientAPI), typeof(Vintagestory.API.Common.ItemStack[]),
            typeof(Vintagestory.API.Common.ActionConsumable<string>)]), finalizer: new HarmonyMethod(typeof(BrokenPagePatch), nameof(Finalizer)));

    /// <summary>Whether these are the parts of a page that can't be built.</summary>
    public static bool IsNotice(RichTextComponentBase[] parts) => parts.Any(p => p is Notice);

    static Exception? Finalizer(Exception? __exception, GuiHandbookItemStackPage __instance, ICoreClientAPI capi, ref RichTextComponentBase[] __result)
    {
        // In pieces, the page gets a second try the game's way first.
        if (__exception is null or OutOfMemoryException || SlicedWork.Inside || !MF.Config.PreventBrokenPageCrash) return __exception;
        if (logged.TryAdd(__instance, logged))
        {
            try
            {
                string whole;
                try { whole = __exception.ToString(); }
                catch (Exception) { whole = __exception.GetType().ToString(); } // a mod's own kind of error can fail when it's asked for its text
                capi.Logger.Warning("[mikefix] The handbook page {0} can't be built and would have crashed the game. It shows a message instead (MikeFix build {1}): {2}", __instance.PageCode, Build, whole);
            }
            catch (Exception) { } // for example a full disk
        }
        try { __result = [new Notice(capi, __instance.PageCode), new LinkTextComponent(capi, "Open the logs folder", CairoFont.WhiteSmallText(), _ => OpenLogs(capi))]; }
        catch (Exception) { return __exception; }
        return null;
    }
}

/// <summary>Which handbook pages may be built in pieces (<see cref="LazyPages"/>). One that failed that way is built at once from then on, the others aren't affected.</summary>
internal sealed class PagesInPieces
{
    /// <summary>If this many pages in a row only work at once, building in pieces is of no use: each page would be built twice.</summary>
    public const int Enough = 10;

    readonly ConditionalWeakTable<GuiHandbookPage, object> atOnce = new();
    int inARow;

    public bool Allowed(GuiHandbookPage page) => inARow < Enough && !atOnce.TryGetValue(page, out _);

    /// <summary>A page was built in pieces without an error.</summary>
    public void Worked() => inARow = 0;

    /// <summary>The second try, after a page failed in pieces. If this fails as well, building in pieces isn't the reason.</summary>
    public RichTextComponentBase[] AtOnce(ICoreClientAPI capi, GuiHandbookPage page, Exception inPieces, System.Func<RichTextComponentBase[]> build)
    {
        atOnce.TryAdd(page, atOnce);
        var parts = build();
        if (!BrokenPagePatch.IsNotice(parts)) Count(capi, page, inPieces);
        return parts;
    }

    void Count(ICoreClientAPI capi, GuiHandbookPage page, Exception e)
    {
        capi.Logger.Warning("[mikefix] Building the handbook page {0} in pieces failed, although the page itself is fine. It opens all at once from now on: {1}", page.PageCode, e);
        if (++inARow == Enough) capi.Logger.Warning("[mikefix] This happened to {0} pages in a row, so all pages open at once until the game restarts", Enough);
    }
}
