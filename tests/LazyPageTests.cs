using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using Xunit;
using static MikeFix.Tests.BrokenPageTests;
using HandbookDialog = Vintagestory.GameContent.GuiDialogHandbook<Vintagestory.GameContent.LoadCraftableInfoWorkSpace>;

namespace MikeFix.Tests;

/// <summary>What happens in the handbook's window when a page fails. The window is a stand-in without graphics, the switching between the two ways of building is the real one.</summary>
[Collection("config")]
public class LazyPageTests
{
    sealed class Window(ICoreClientAPI capi) : HandbookDialog(capi, null!, null!, null!)
    {
        public override string ToggleKeyCombinationCode => "";
        protected override GuiTab[] genTabs(out int curTab) { curTab = 0; return []; }
    }

    sealed class Part() : RichTextComponentBase(null!)
    {
        public int Disposed;
        public override void Dispose() => Disposed++;
    }

    sealed class Shown { public GuiElementRichtext Text = null!; public GuiElementScrollbar Bar = null!; public float Y, ScrolledTo; }

    static readonly ConditionalWeakTable<GuiComposer, Shown> guis = new();
    static readonly ConditionalWeakTable<GuiElementScrollbar, Shown> bars = new();
    static readonly AccessTools.FieldRef<HandbookDialog, GuiComposer> gui = AccessTools.FieldRefAccess<HandbookDialog, GuiComposer>("detailViewGui");
    static readonly AccessTools.FieldRef<HandbookDialog, Stack<BrowseHistoryElement>> history = AccessTools.FieldRefAccess<HandbookDialog, Stack<BrowseHistoryElement>>("browseHistory");
    static bool showingFails;

    static T Blank<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    // --- The game's window, without graphics

    static bool OpenInstead(Window __instance, ICoreClientAPI ___capi)
    {
        var entry = history(__instance).Peek();
        var shown = new Shown { Text = Blank<GuiElementRichtext>(), Bar = Blank<GuiElementScrollbar>() };
        shown.Text.Bounds = new ElementBounds();
        shown.Text.Components = GetPageText((GuiHandbookItemStackPage)entry.Page, ___capi, [], _ => true);
        var composer = Blank<GuiComposer>();
        guis.Add(composer, shown);
        bars.Add(shown.Bar, shown);
        gui(__instance) = composer;
        shown.Y = entry.PosY; // as in the game: read after the text is built, and scrolled to
        ScrollInstead(__instance, shown.Y);
        return false;
    }

    static bool RenderInstead() => false;
    static bool ElementInstead(GuiComposer __instance, string key, ref GuiElement __result)
    {
        if (!guis.TryGetValue(__instance, out var shown)) return true;
        __result = key == "richtext" ? shown.Text : shown.Bar;
        return false;
    }
    static bool TextInstead(GuiElementRichtext __instance, RichTextComponentBase[] __0)
    {
        if (showingFails) throw new InvalidOperationException("can't be shown bit by bit");
        __instance.Components = __0;
        return false;
    }
    static bool HeightsInstead() => false;
    static bool GetY(GuiElementScrollbar __instance, ref float __result) { __result = bars.GetOrCreateValue(__instance).Y; return false; }
    static bool SetY(GuiElementScrollbar __instance, float __0) { bars.GetOrCreateValue(__instance).Y = __0; return false; }
    static bool ScrollInstead(HandbookDialog __instance, float __0)
    {
        guis.GetOrCreateValue(gui(__instance)).ScrolledTo = __0;
        history(__instance).Peek().PosY = __0;
        return false;
    }

    readonly BrokenPageTests game = new();
    static readonly Action<List<RichTextComponentBase>> headerDone = AccessTools.MethodDelegate<Action<List<RichTextComponentBase>>>(AccessTools.Method(typeof(LazyPages), "HeaderPostfix"));

    Window Handbook(GuiHandbookItemStackPage page, float scrolledTo = 0)
    {
        var window = Blank<Window>();
        AccessTools.Field(typeof(GuiDialog), "capi").SetValue(window, game.Capi);
        history(window) = new Stack<BrowseHistoryElement>([new BrowseHistoryElement { SearchText = "" }, new BrowseHistoryElement { Page = page, PosY = scrolledTo }]); // the overview is always at the bottom
        return window;
    }

    static void Open(HandbookDialog window) => window.ReloadPage();
    static RichTextComponentBase[] OnScreen(HandbookDialog window) => guis.TryGetValue(gui(window), out var shown) ? shown.Text.Components : [];
    static string Message(HandbookDialog window) => BrokenPageTests.TextOf([.. OnScreen(window)]);

    /// <summary>A page whose first part takes longer than the first slice, so that it's on the screen before the rest is built.</summary>
    sealed class Book
    {
        public readonly List<Part> Parts = [];
        public readonly List<bool> Inside = []; // of each time it was built: in pieces or at once
        public bool FailsInPieces, FailsAtOnce, FailsEarly, Slow = true;
        public readonly GuiHandbookItemStackPage Page;

        public Book() => Page = BrokenPageTests.Page("game:book", () =>
        {
            Inside.Add(SlicedWork.Inside);
            bool fails = SlicedWork.Inside ? FailsInPieces : FailsAtOnce;
            var parts = new List<RichTextComponentBase>();
            void Add() { var part = new Part(); Parts.Add(part); parts.Add(part); }
            Add();
            if (fails && FailsEarly) throw new InvalidOperationException("broken recipe");
            if (Slow && SlicedWork.Inside) Thread.Sleep(50);
            headerDone(parts);
            Add();
            if (fails) throw new InvalidOperationException("broken recipe");
            return [.. parts];
        });
    }

    static void InTheGame(bool lazy, bool prevent, System.Action test) => WithFix(prevent, () =>
    {
        var harmony = new Harmony("mikefix-tests-lazy-pages");
        bool before = MF.Config.LoadHandbookLazily;
        void Replace(Type type, string name, string with, Type[]? arguments = null) =>
            harmony.Patch(AccessTools.Method(type, name, arguments) ?? throw new MissingMethodException(name), prefix: new HarmonyMethod(typeof(LazyPageTests), with) { priority = Priority.Last });
        try
        {
            LazyPages.Apply(harmony);
            ((PagesInPieces)AccessTools.Field(typeof(LazyPages), "pieces").GetValue(null)!).Worked(); // no count left from another test
            Replace(typeof(HandbookDialog), "initDetailGui", nameof(OpenInstead));
            Replace(typeof(HandbookDialog), "OnRenderGUI", nameof(RenderInstead));
            Replace(typeof(HandbookDialog), "OnNewScrollbarvalueDetailPage", nameof(ScrollInstead));
            Replace(typeof(GuiComposer), "GetElement", nameof(ElementInstead));
            Replace(typeof(GuiElementRichtext), "SetNewText", nameof(TextInstead), [typeof(RichTextComponentBase[])]);
            Replace(typeof(GuiElementScrollbar), "SetHeights", nameof(HeightsInstead));
            Replace(typeof(GuiElementScrollbar), "get_CurrentYPosition", nameof(GetY));
            Replace(typeof(GuiElementScrollbar), "set_CurrentYPosition", nameof(SetY));
            MF.Config.LoadHandbookLazily = lazy;
            test();
        }
        finally
        {
            showingFails = false;
            LazyPages.Stop();
            MF.Config.LoadHandbookLazily = before;
            harmony.UnpatchAll(harmony.Id);
        }
    });

    static void Finish(HandbookDialog window)
    {
        for (int frame = 0; frame < 100 && LazyPages.Busy; frame++) window.OnRenderGUI(0);
        Assert.False(LazyPages.Busy);
    }

    [Fact]
    public void A_fine_page_starts_with_its_first_part_and_fills_in_every_time() => InTheGame(true, true, () =>
    {
        var book = new Book();
        var window = Handbook(book.Page);
        for (int i = 0; i < 2; i++)
        {
            Open(window);
            Assert.Single(OnScreen(window));
            Finish(window);
            Assert.Equal(2, OnScreen(window).Length);
        }
        Assert.Equal([true, true], book.Inside);
        Assert.Empty(game.Logged);
        Assert.All(book.Parts, part => Assert.Equal(0, part.Disposed));
    });

    static readonly List<Part> added = [];
    static void AddPart(ref RichTextComponentBase[] __result) { var part = new Part(); added.Add(part); __result = [.. __result, part]; }

    static void WithOtherMod(MethodBase method, System.Action test) => InTheGame(true, true, () =>
    {
        var theirs = new Harmony("someothermod.pages");
        added.Clear();
        theirs.Patch(method, postfix: new HarmonyMethod(typeof(LazyPageTests), method.Name == "GetPageText" ? nameof(AddPart) : nameof(Look)));
        try
        {
            LazyPages.AskAgain();
            test();
        }
        finally
        {
            theirs.UnpatchAll(theirs.Id);
            LazyPages.AskAgain();
            StepAside.Forget();
        }
    });
    static void Look() { }

    /// <summary>In pieces, its postfix would run for the first parts, and again for the whole page.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void What_another_mod_adds_to_a_page_is_there_once(bool slow) => WithOtherMod(
        AccessTools.Method(typeof(GuiHandbookItemStackPage), "GetPageText", [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)]), () =>
    {
        var book = new Book { Slow = slow };
        var window = Handbook(book.Page);
        Open(window);
        Finish(window);
        Assert.Equal([.. book.Parts, Assert.Single(added)], OnScreen(window));
    });

    /// <summary>In pieces, its patch would run on a thread that has no graphics.</summary>
    [Theory]
    [InlineData("LoadCairoTexture")]
    [InlineData("LoadOrUpdateCairoTexture")]
    [InlineData("UploadMesh")]
    [InlineData("DeleteMesh")]
    [InlineData("GLDeleteTexture")]
    public void With_another_mod_in_the_uploads_a_page_is_built_at_once(string upload) => WithOtherMod(AccessTools.Method(typeof(Vintagestory.Client.NoObf.ClientPlatformWindows), upload), () =>
    {
        var book = new Book();
        var window = Handbook(book.Page);
        Open(window);
        Assert.Equal([false], book.Inside);
        Assert.Equal(book.Parts, OnScreen(window));
    });

    [Fact]
    public void Switched_off_a_page_is_built_at_once() => InTheGame(false, true, () =>
    {
        var book = new Book();
        var window = Handbook(book.Page);
        Open(window);
        Assert.Equal(2, OnScreen(window).Length);
        Assert.Equal([false], book.Inside);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_broken_page_shows_the_message_and_is_not_built_in_pieces_again(bool early) => InTheGame(true, true, () =>
    {
        var book = new Book { FailsInPieces = true, FailsAtOnce = true, FailsEarly = early };
        var window = Handbook(book.Page);
        Open(window);
        Finish(window);
        Assert.Contains("MikeFix prevented a crash", Message(window));
        Assert.Equal([true, false], book.Inside);
        Assert.Contains("broken recipe", Assert.Single(game.Logged));

        Open(window);
        Assert.False(LazyPages.Busy);
        Assert.Contains("MikeFix prevented a crash", Message(window));
        Assert.Equal([true, false, false], book.Inside);
        Assert.Single(game.Logged);
    });

    /// <summary>As in the game, but after the second try, not a third.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Without_the_message_a_broken_page_fails_after_the_second_try(bool early) => InTheGame(true, false, () =>
    {
        var book = new Book { FailsInPieces = true, FailsAtOnce = true, FailsEarly = early };
        var window = Handbook(book.Page);
        Assert.Equal("broken recipe", Assert.Throws<InvalidOperationException>((System.Action)(() => { Open(window); Finish(window); })).Message);
        Assert.Equal([true, false], book.Inside);
        Assert.Empty(game.Logged);
        Assert.False(LazyPages.Busy);
    });

    [Fact]
    public void A_page_that_only_fails_in_pieces_opens_where_it_was_scrolled_to() => InTheGame(true, true, () =>
    {
        var book = new Book { FailsInPieces = true };
        var window = Handbook(book.Page, 300);
        Open(window);
        Finish(window);
        Assert.Equal([true, false], book.Inside);
        Assert.Equal(book.Parts.TakeLast(2), OnScreen(window));
        Assert.Equal(300, history(window).Peek().PosY);
        Assert.Contains("in pieces", Assert.Single(game.Logged));
        Assert.Equal(1, book.Parts[1].Disposed); // was never on the screen
        Assert.All(book.Parts.TakeLast(2), part => Assert.Equal(0, part.Disposed));
    });

    [Fact]
    public void A_page_that_can_only_not_be_shown_in_pieces_opens_at_once() => InTheGame(true, true, () =>
    {
        var book = new Book();
        var window = Handbook(book.Page, 300);
        Open(window);
        showingFails = true;
        Finish(window);
        Assert.Equal([true, false], book.Inside);
        Assert.Equal(book.Parts.TakeLast(2), OnScreen(window));
        Assert.Equal(300, history(window).Peek().PosY);
        Assert.Contains("can't be shown bit by bit", Assert.Single(game.Logged));
        Assert.Equal(1, book.Parts[1].Disposed);
    });

    /// <summary>The message is one line. Scrolled down as far as the page before it, it would be out of sight.</summary>
    [Fact]
    public void The_message_is_in_sight_after_scrolling_down_a_page_that_then_fails() => InTheGame(true, true, () =>
    {
        var window = Handbook(new Book { FailsInPieces = true, FailsAtOnce = true }.Page);
        Open(window);
        Assert.True(LazyPages.Busy);
        history(window).Peek().PosY = 200;
        Finish(window);
        Assert.Contains("MikeFix prevented a crash", Message(window));
        Assert.True(guis.TryGetValue(gui(window), out var shown));
        Assert.Equal((0f, 0f, 0f), (shown.Y, shown.ScrolledTo, history(window).Peek().PosY));
    });

    [Fact]
    public void Leaving_a_page_that_is_still_being_built_is_not_an_error() => InTheGame(true, true, () =>
    {
        var book = new Book();
        var window = Handbook(book.Page, 300);
        Open(window);
        Assert.True(LazyPages.Busy);
        LazyPages.Stop();
        Assert.False(LazyPages.Busy);
        Assert.Empty(game.Logged);
        Assert.Equal(300, history(window).Peek().PosY);
    });
}
