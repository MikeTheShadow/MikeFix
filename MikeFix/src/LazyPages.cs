using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Cairo;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using BuildPage = System.Func<Vintagestory.GameContent.GuiHandbookItemStackPage, Vintagestory.API.Client.ICoreClientAPI,
    Vintagestory.API.Common.ItemStack[], Vintagestory.API.Common.ActionConsumable<string>, Vintagestory.API.Client.RichTextComponentBase[]>;
// The one for commands is made from the same class, but of other parts, and is left to the game.
using HandbookDialog = Vintagestory.GameContent.GuiDialogHandbook<Vintagestory.GameContent.LoadCraftableInfoWorkSpace>;

namespace MikeFix;

/// <summary>
/// Clicking an item in the handbook compares it with every stack and recipe in the game before anything is
/// drawn. This shows the item's own text first and builds the other sections a slice per frame. The game's
/// and other mods' code runs unchanged; it only gets interrupted between steps.
/// </summary>
internal static class LazyPages
{
    static readonly TimeSpan FirstSlice = TimeSpan.FromMilliseconds(40), Slice = TimeSpan.FromMilliseconds(20),
        RedrawEvery = TimeSpan.FromMilliseconds(250);

    sealed class Job
    {
        public required HandbookDialog Dialog;
        public required BrowseHistoryElement Entry;
        public required SlicedWork Work;
        public GuiComposer? Gui;
        public List<RichTextComponentBase>? Parts; // the list being filled; only touch it between steps
        public RichTextComponentBase[]? Result;
        public RichTextComponentBase[] Shown = [];
        public float WantedY, ShownY;
        public long Opened, LastDrawn;
    }

    static readonly AccessTools.FieldRef<HandbookDialog, Stack<BrowseHistoryElement>> history =
        AccessTools.FieldRefAccess<HandbookDialog, Stack<BrowseHistoryElement>>("browseHistory");
    static readonly AccessTools.FieldRef<HandbookDialog, GuiComposer?> detailGui =
        AccessTools.FieldRefAccess<HandbookDialog, GuiComposer?>("detailViewGui");
    static readonly AccessTools.FieldRef<HandbookDialog, double> listHeight =
        AccessTools.FieldRefAccess<HandbookDialog, double>("listHeight");
    static readonly AccessTools.FieldRef<HandbookDialog, string?> searchText =
        AccessTools.FieldRefAccess<HandbookDialog, string?>("currentSearchText");
    static readonly Action<HandbookDialog, float> scrollTo =
        AccessTools.MethodDelegate<Action<HandbookDialog, float>>(AccessTools.Method(typeof(HandbookDialog), "OnNewScrollbarvalueDetailPage"));
    static readonly MethodInfo getPageText = AccessTools.Method(typeof(GuiHandbookItemStackPage), "GetPageText",
        [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)]);
    static readonly BuildPage build =
        AccessTools.MethodDelegate<BuildPage>(getPageText);

    /// <summary>
    /// A page in pieces is built inside the prefix of GetPageText, so what other mods added to that method would run twice. What they added to the uploads would also
    /// run on the thread that builds the page, which has no graphics.
    /// </summary>
    static GameMethod code = Code();
    static GameMethod Code() => new(nameof(MikeFixConfig.LoadHandbookLazily),
    [
        getPageText,
        .. new[] { nameof(ClientPlatformWindows.LoadCairoTexture), nameof(ClientPlatformWindows.LoadOrUpdateCairoTexture), nameof(ClientPlatformWindows.UploadMesh),
            nameof(ClientPlatformWindows.DeleteMesh), nameof(ClientPlatformWindows.GLDeleteTexture) }.Select(name => AccessTools.Method(typeof(ClientPlatformWindows), name)),
    ]);

    /// <summary>For the tests: otherwise the answer is up to a second old.</summary>
    internal static void AskAgain() => code = Code();

    static HandbookDialog? opening;
    static Job? job;
    static readonly PagesInPieces pieces = new();

    /// <summary>True while a page is still being built.</summary>
    public static bool Busy => job != null;

    public static void Apply(Harmony harmony)
    {
        HarmonyMethod Own(string name, int priority = Priority.Normal) => new(typeof(LazyPages), name) { priority = priority };
        MethodBase Find(Type type, string name) => AccessTools.Method(type, name) ?? throw new MissingMethodException(type.Name + "." + name);
        var info = typeof(CollectibleBehaviorHandbookTextAndExtraInfo);

        // Where the work may stop. None of these run inside a lock: see SlicedWork.
        harmony.Patch(Find(info, "addGeneralInfo"), postfix: Own(nameof(HeaderPostfix)));
        harmony.Patch(Find(info, "addToListUniquely"), prefix: Own(nameof(PausePrefix)));
        harmony.Patch(Find(typeof(RecipeBase), "GenerateOutputStack"), prefix: Own(nameof(PausePrefix)));
        harmony.Patch(AccessTools.Constructor(typeof(ItemstackComponentBase), [typeof(ICoreClientAPI)])
            ?? throw new MissingMethodException("ItemstackComponentBase constructor"), prefix: Own(nameof(PausePrefix)));
        foreach (var section in new[] { "addDropsInfo", "addObtainedThroughInfo", "addFoundInInfo", "addAlloyForInfo", "addAlloyedFromInfo",
            "addProcessesIntoInfo", "addProcessorForInfo", "addIngredientForInfo", "addCreatedByInfo", "addEatenByInfo", "addStorableInfo", "addStoredInInfo" })
        {
            harmony.Patch(Find(info, section), prefix: Own(nameof(PausePrefix), Priority.First), postfix: Own(nameof(PausePrefix), Priority.First));
        }

        // Recipe sections upload a texture while they are built, and only the main thread may do that.
        var platform = typeof(ClientPlatformWindows);
        harmony.Patch(Find(platform, nameof(ClientPlatformWindows.LoadCairoTexture)), prefix: Own(nameof(UploadPrefix)));
        harmony.Patch(Find(platform, nameof(ClientPlatformWindows.LoadOrUpdateCairoTexture)), prefix: Own(nameof(UploadIntoPrefix)));
        ApplyUploads(harmony);

        var dialog = typeof(HandbookDialog);
        harmony.Patch(getPageText ?? throw new MissingMethodException("GuiHandbookItemStackPage.GetPageText"), prefix: Own(nameof(PageTextPrefix)));
        harmony.Patch(Find(dialog, nameof(HandbookDialog.OnRenderGUI)), prefix: Own(nameof(RenderPrefix)));
        harmony.Patch(Find(dialog, nameof(HandbookDialog.OnGuiClosed)), prefix: Own(nameof(StopPrefix)));
        harmony.Patch(Find(dialog, nameof(HandbookDialog.Dispose)), prefix: Own(nameof(StopPrefix)));
        // Last, so that everything it relies on is in place.
        harmony.Patch(Find(dialog, "initDetailGui"), prefix: Own(nameof(OpenPrefix)), finalizer: Own(nameof(OpenFinalizer)));
    }

    /// <summary>
    /// What a mod's part of a page may ask of the graphics card. Only the main thread can do that. The game itself refuses to make most
    /// textures on another thread, but not these. What is rare is refused as well, and the page is then built at once on the main thread.
    /// </summary>
    internal static void ApplyUploads(Harmony harmony)
    {
        var platform = typeof(ClientPlatformWindows);
        MethodBase Find(string name) => AccessTools.Method(platform, name) ?? throw new MissingMethodException(platform.Name, name);
        HarmonyMethod Own(string name) => new(typeof(LazyPages), name) { priority = Priority.First };
        harmony.Patch(Find(nameof(ClientPlatformWindows.UploadMesh)), prefix: Own(nameof(UploadMeshPrefix)));
        harmony.Patch(Find(nameof(ClientPlatformWindows.DeleteMesh)), prefix: Own(nameof(DeleteMeshPrefix)));
        harmony.Patch(Find(nameof(ClientPlatformWindows.GLDeleteTexture)), prefix: Own(nameof(DeleteTexturePrefix)));
        foreach (var name in new[] { nameof(ClientPlatformWindows.UpdateMesh), nameof(ClientPlatformWindows.UpdateSSBOMesh), nameof(ClientPlatformWindows.AllocateEmptyMesh),
            nameof(ClientPlatformWindows.AllocateEmptySSBOMesh), nameof(ClientPlatformWindows.LoadIntoTexture), nameof(ClientPlatformWindows.CreateFramebuffer) })
        {
            harmony.Patch(Find(name), prefix: Own(nameof(RefusePrefix)));
        }
    }

    static bool UploadMeshPrefix(ClientPlatformWindows __instance, MeshData data, ref MeshRef? __result)
    {
        if (!SlicedWork.Inside) return true;
        MeshRef? mesh = null;
        SlicedWork.OnMainThread(() => mesh = __instance.UploadMesh(data));
        __result = mesh;
        return false;
    }

    static bool DeleteMeshPrefix(ClientPlatformWindows __instance, MeshRef modelref)
    {
        if (!SlicedWork.Inside) return true;
        SlicedWork.OnMainThread(() => __instance.DeleteMesh(modelref));
        return false;
    }

    static bool DeleteTexturePrefix(ClientPlatformWindows __instance, int id)
    {
        if (!SlicedWork.Inside) return true;
        SlicedWork.OnMainThread(() => __instance.GLDeleteTexture(id));
        return false;
    }

    static void RefusePrefix(MethodBase __originalMethod)
    {
        if (SlicedWork.Inside) throw new InvalidOperationException($"{__originalMethod.Name} only works on the main thread");
    }

    static void PausePrefix() => SlicedWork.Pause();

    static void HeaderPostfix(List<RichTextComponentBase> components)
    {
        if (!SlicedWork.Inside || job == null) return;
        job.Parts = components;
        SlicedWork.Pause();
    }

    static bool UploadPrefix(ClientPlatformWindows __instance, ImageSurface surface, bool linearMag, ref int __result)
    {
        if (!SlicedWork.Inside) return true;
        int id = 0;
        SlicedWork.OnMainThread(() => id = __instance.LoadCairoTexture(surface, linearMag));
        __result = id;
        return false;
    }

    static bool UploadIntoPrefix(ClientPlatformWindows __instance, ImageSurface surface, bool linearMag, ref LoadedTexture intoTexture)
    {
        if (!SlicedWork.Inside) return true;
        var texture = intoTexture;
        SlicedWork.OnMainThread(() => __instance.LoadOrUpdateCairoTexture(surface, linearMag, ref texture));
        intoTexture = texture;
        return false;
    }

    static void OpenPrefix(HandbookDialog __instance)
    {
        Stop();
        if (MF.Config.LoadHandbookLazily) opening = __instance;
    }

    static void OpenFinalizer(HandbookDialog __instance, Exception? __exception)
    {
        opening = null;
        if (job == null) return;
        job.Gui = detailGui(__instance);
        if (__exception != null || job.Gui?.GetScrollbar("scrollbar") is not { } bar) Stop();
        else job.ShownY = bar.CurrentYPosition;
    }

    static bool PageTextPrefix(GuiHandbookItemStackPage __instance, ICoreClientAPI capi, ItemStack[] allStacks,
        ActionConsumable<string> openDetailPageFor, ref RichTextComponentBase[] __result)
    {
        if (opening is not { } dialog || SlicedWork.Inside || job != null) return true;
        var entries = history(dialog);
        if (entries.Count == 0 || entries.Peek().Page != __instance || !pieces.Allowed(__instance) || !code.IsUnchanged) return true;

        Job mine = null!;
        RichTextComponentBase[] Build() => build(__instance, capi, allStacks, openDetailPageFor);
        mine = job = new Job
        {
            Dialog = dialog,
            Entry = entries.Peek(),
            Work = new SlicedWork(() => mine.Result = Build()),
            Opened = Stopwatch.GetTimestamp(),
        };
        mine.Work.Step(FirstSlice);
        while (!mine.Work.Done && mine.Parts == null) mine.Work.Step(Slice);

        if (mine.Work.Done)
        {
            job = null;
            if (mine.Work.Error != null)
            {
                DisposeUnshown(mine);
                opening = null;
                __result = pieces.AtOnce(capi, __instance, mine.Work.Error, Build);
                return false;
            }
            pieces.Worked();
            __result = mine.Result!;
            return false;
        }

        mine.Shown = __result = mine.Parts!.ToArray();
        mine.LastDrawn = Stopwatch.GetTimestamp();
        // Going back to a page returns to where it was scrolled to, which is past the end for now.
        mine.WantedY = mine.Entry.PosY;
        mine.Entry.PosY = 0;
        return false;
    }

    static void RenderPrefix(HandbookDialog __instance, ICoreClientAPI ___capi)
    {
        if (job is not { } mine || mine.Dialog != __instance) return;
        var entries = history(__instance);
        if (entries.Count == 0 || entries.Peek() != mine.Entry || detailGui(__instance) != mine.Gui)
        {
            Stop();
            return;
        }
        Exception inPieces;
        try
        {
            mine.Work.Step(Slice);
            if (!mine.Work.Done)
            {
                if (Stopwatch.GetElapsedTime(mine.LastDrawn) >= RedrawEvery && mine.Parts!.Count > mine.Shown.Length) Show(mine, mine.Parts.ToArray(), false);
                return;
            }
            if (mine.Work.Error == null)
            {
                Show(mine, mine.Result!, true);
                job = null;
                pieces.Worked();
                ___capi.Logger.VerboseDebug("[mikefix] Handbook page {0}: {1} parts, complete after {2:0} ms", mine.Entry.Page.PageCode, mine.Shown.Length,
                    Stopwatch.GetElapsedTime(mine.Opened).TotalMilliseconds);
                return;
            }
            inPieces = mine.Work.Error;
        }
        catch (Exception e)
        {
            inPieces = e; // it couldn't be shown
        }
        Stop();
        // The game opens it again, now all at once. If that fails as well, the error is the game's.
        var parts = pieces.AtOnce(___capi, mine.Entry.Page, inPieces, () =>
        {
            __instance.ReloadPage();
            return detailGui(__instance)?.GetRichtext("richtext")?.Components ?? [];
        });
        if (!BrokenPagePatch.IsNotice(parts)) return;
        detailGui(__instance)!.GetScrollbar("scrollbar").CurrentYPosition = 0; // the page before it may have been scrolled down further than the message is long
        scrollTo(__instance, 0);
    }

    static void Show(Job mine, RichTextComponentBase[] parts, bool complete)
    {
        var text = mine.Gui!.GetRichtext("richtext");
        var bar = mine.Gui.GetScrollbar("scrollbar");
        double visible = listHeight(mine.Dialog);
        float y = bar.CurrentYPosition;
        bool scrolled = Math.Abs(y - mine.ShownY) > 0.5f;

        var kept = new HashSet<RichTextComponentBase>(parts, ReferenceEqualityComparer.Instance);
        var dropped = mine.Shown.Where(p => !kept.Contains(p)).ToArray();
        text.SetNewText(parts);
        mine.Shown = parts;
        foreach (var part in dropped) part.Dispose();

        float height = (float)text.Bounds.fixedHeight;
        bar.SetHeights((float)visible, height);
        if (complete && !scrolled)
        {
            y = mine.WantedY;
            if (y == 0 && height > visible) y = Math.Max(0, mine.Entry.Page.GetSearchTextPosRel(searchText(mine.Dialog)) * 0.98f * height);
        }
        bar.CurrentYPosition = y;
        scrollTo(mine.Dialog, y);
        mine.ShownY = bar.CurrentYPosition;
        mine.LastDrawn = Stopwatch.GetTimestamp();
    }

    static void StopPrefix(HandbookDialog __instance)
    {
        if (job?.Dialog == __instance) Stop();
    }

    /// <summary>Drops a page that is still being built, for example because another one was opened.</summary>
    public static void Stop()
    {
        if (job is not { } mine) return;
        mine.Work.Cancel();
        job = null;
        DisposeUnshown(mine);
        if (mine.Entry.PosY == 0) mine.Entry.PosY = mine.WantedY;
    }

    static void DisposeUnshown(Job mine)
    {
        foreach (var part in (mine.Parts ?? []).Concat(mine.Result ?? []).Except(mine.Shown, ReferenceEqualityComparer.Instance).Cast<RichTextComponentBase?>()) part?.Dispose();
    }
}
