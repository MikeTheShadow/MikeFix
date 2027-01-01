using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class BrokenPageTests
{
    /// <summary>What the game and the mods do to build the text of each item. The game only looks for exactly this behavior, so its method is replaced.</summary>
    static readonly ConditionalWeakTable<CollectibleBehaviorHandbookTextAndExtraInfo, System.Func<RichTextComponentBase[]>> builds = new();

    static bool BuildInstead(CollectibleBehaviorHandbookTextAndExtraInfo __instance, ref RichTextComponentBase[] __result)
    {
        if (!builds.TryGetValue(__instance, out var build)) return true;
        __result = build();
        return false;
    }

    sealed class Named : Item
    {
        public override string GetHeldItemName(ItemStack stack) => "Something";
        public override void GetHeldItemInfo(ItemSlot slot, System.Text.StringBuilder text, IWorldAccessor world, bool debug) { }
    }

    readonly List<string> logged = [];
    readonly ICoreClientAPI capi;
    internal List<string> Logged => logged;
    internal ICoreClientAPI Capi => capi;

    static T Make<T>(System.Func<string, object?[]?, object?> answer) where T : class
    {
        var made = DispatchProxy.Create<T, CraftingSearchTests.Fake>();
        ((CraftingSearchTests.Fake)(object)made).Answer = answer;
        return made;
    }

    public BrokenPageTests()
    {
        var log = Make<ILogger>((name, args) => { if (name != "VerboseDebug") logged.Add(name + " " + string.Format((string)args![0]!, args.Length > 1 ? (object[])args[1]! : [])); return null; });
        capi = Make<ICoreClientAPI>((name, _) => name == "get_Logger" ? log : null);
    }

    internal static GuiHandbookItemStackPage Page(string code, System.Func<RichTextComponentBase[]> build)
    {
        var item = new Named { Code = code };
        var text = new CollectibleBehaviorHandbookTextAndExtraInfo(item);
        builds.Add(text, build);
        item.CollectibleBehaviors = [text];
        return new(DispatchProxy.Create<ICoreClientAPI, HandbookMatchingTests.FakeApi>(), new ItemStack(item));
    }

    /// <summary>The game brings its own Cairo, which fonts need. Here it's that of the system.</summary>
    static BrokenPageTests()
    {
        try { NativeLibrary.SetDllImportResolver(typeof(Cairo.Context).Assembly, (name, _, _) => NativeLibrary.TryLoad("libcairo.so.2", out var library) ? library : 0); }
        catch (InvalidOperationException) { } // set already
    }

    static readonly RichTextComponentBase[] fine = [null!];
    static RichTextComponentBase[] Fail() => throw new InvalidOperationException("no such recipe");

    internal static void WithFix(bool on, System.Action test)
    {
        var harmony = new Harmony("mikefix-tests-broken-pages");
        bool before = MF.Config.PreventBrokenPageCrash;
        // Any line of text asks the language where it may be broken.
        var locale = AccessTools.Property(typeof(Lang), nameof(Lang.CurrentLocale));
        var localeBefore = locale.GetValue(null);
        const string testing = "mikefix-tests";
        try
        {
            Lang.AvailableLanguages[testing] = Make<ITranslationService>((name, _) => name == "get_LineBreakBehavior" ? EnumLinebreakBehavior.AfterWord : null);
            locale.SetValue(null, testing);
            harmony.Patch(AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "GetHandbookInfo"), prefix: new HarmonyMethod(typeof(BrokenPageTests), nameof(BuildInstead)));
            BrokenPagePatch.Apply(harmony);
            MF.Config.PreventBrokenPageCrash = on;
            test();
        }
        finally
        {
            MF.Config.PreventBrokenPageCrash = before;
            locale.SetValue(null, localeBefore);
            Lang.AvailableLanguages.Remove(testing);
            harmony.UnpatchAll(harmony.Id);
        }
    }

    internal static readonly System.Func<GuiHandbookItemStackPage, ICoreClientAPI, ItemStack[], ActionConsumable<string>, RichTextComponentBase[]> GetPageText =
        AccessTools.MethodDelegate<System.Func<GuiHandbookItemStackPage, ICoreClientAPI, ItemStack[], ActionConsumable<string>, RichTextComponentBase[]>>(
            AccessTools.Method(typeof(GuiHandbookItemStackPage), "GetPageText", [typeof(ICoreClientAPI), typeof(ItemStack[]), typeof(ActionConsumable<string>)]));

    RichTextComponentBase[] Open(GuiHandbookItemStackPage page) => GetPageText(page, capi, [], _ => true);

    [Fact]
    public void A_page_that_cannot_be_built_says_so_and_is_logged_once() => WithFix(true, () =>
    {
        var page = Page("game:blastingpowder", Fail);
        for (int i = 0; i < 3; i++) Assert.Contains("MikeFix prevented a crash", TextOf(Open(page)));
        string line = Assert.Single(logged);
        Assert.StartsWith("Warning", line);
        Assert.Contains(page.PageCode, line);
        Assert.Contains("no such recipe", line);
    });

    string Shown(string code, System.Func<RichTextComponentBase[]> build) => TextOf(Open(Page(code, build)));

    /// <summary>The message comes first, then the link to the logs.</summary>
    internal static string TextOf(RichTextComponentBase[] parts)
    {
        Assert.True(BrokenPagePatch.IsNotice(parts));
        return ((RichTextComponent)parts[0]).DisplayText;
    }

    [Fact]
    public void The_page_has_a_link_that_opens_the_logs_folder() => WithFix(true, () =>
    {
        var before = BrokenPagePatch.OpenFolder;
        var opened = new List<string>();
        try
        {
            BrokenPagePatch.OpenFolder = (_, folder) => opened.Add(folder);
            var link = Assert.Single(Open(Page("game:blastingpowder", Fail)).OfType<LinkTextComponent>());
            Assert.Contains("logs folder", link.DisplayText);
            Assert.Empty(opened);
            link.Trigger();
            Assert.Equal([GamePaths.Logs], opened);
        }
        finally { BrokenPagePatch.OpenFolder = before; }
    });

    /// <summary>For example on a Linux without xdg-open. A click must not crash the game either.</summary>
    [Fact]
    public void If_the_folder_cannot_be_opened_the_player_is_told_where_it_is() => WithFix(true, () =>
    {
        var before = BrokenPagePatch.OpenFolder;
        var told = new List<string>();
        var api = Make<ICoreClientAPI>((name, args) => { if (name == "ShowChatMessage") told.Add((string)args![0]!); return name == "get_Logger" ? capi.Logger : null; });
        try
        {
            BrokenPagePatch.OpenFolder = (_, _) => throw new System.ComponentModel.Win32Exception("no xdg-open");
            GetPageText(Page("game:blastingpowder", Fail), api, [], _ => true).OfType<LinkTextComponent>().Single().Trigger();
            Assert.Contains(GamePaths.Logs, Assert.Single(told));
            Assert.Contains("no xdg-open", logged.Last());
        }
        finally { BrokenPagePatch.OpenFolder = before; }
    });

    /// <summary>Everything else is in the log, which the players are asked for.</summary>
    [Fact]
    public void The_page_gives_its_name_and_asks_for_the_log() => WithFix(true, () =>
    {
        string text = Shown("game:blastingpowder", Fail);
        foreach (var part in new[] { "MikeFix prevented a crash", "item-blastingpowder", "send the log file", "client-main.log" }) Assert.Contains(part, text);
        foreach (var part in new[] { "no such recipe", "InvalidOperationException", "screenshot" }) Assert.DoesNotContain(part, text);
        string line = Assert.Single(logged);
        foreach (var part in new[] { "item-blastingpowder", "no such recipe", nameof(Fail) }) Assert.Contains(part, line);
        Assert.Matches("MikeFix build ([0-9a-f]{7}|unknown)", line);
    });

    sealed class OddError(System.Func<string> message) : Exception { public override string Message => message(); }

    /// <summary>An error here would crash the game after all.</summary>
    [Fact]
    public void Errors_that_cannot_be_read_still_do_not_crash() => WithFix(true, () =>
    {
        foreach (var message in new System.Func<string>[] { () => null!, () => throw new InvalidOperationException("no message") })
        {
            string text = Shown("game:blastingpowder", () => throw new OddError(message));
            Assert.Contains("item-blastingpowder", text);
        }
        Assert.Equal(2, logged.Count);
    });

    /// <summary>For example because the disk is full.</summary>
    [Fact]
    public void A_log_that_cannot_be_written_does_not_crash() => WithFix(true, () =>
    {
        var log = Make<ILogger>((_, _) => throw new System.IO.IOException("disk full"));
        var api = Make<ICoreClientAPI>((name, _) => name == "get_Logger" ? log : null);
        var shown = GetPageText(Page("game:blastingpowder", Fail), api, [], _ => true);
        Assert.Contains("item-blastingpowder", TextOf(shown));
    });

    /// <summary>Then the game gets the error it would have had without us, not another one.</summary>
    [Fact]
    public void If_the_message_cannot_be_made_the_first_error_is_kept() => WithFix(true, () =>
    {
        var locale = AccessTools.Property(typeof(Lang), nameof(Lang.CurrentLocale));
        var before = locale.GetValue(null);
        try
        {
            locale.SetValue(null, "mikefix-no-such-language");
            Assert.Equal("no such recipe", Assert.Throws<InvalidOperationException>((System.Action)(() => Open(Page("game:blastingpowder", Fail)))).Message);
        }
        finally { locale.SetValue(null, before); }
    });

    [Theory]
    [InlineData("0.1.0+0123456789abcdef", "0123456")]
    [InlineData("0.1.0+0123456+dirty", "0123456")]
    [InlineData("0.1.0+", "unknown")]
    [InlineData("0.1.0+  ", "unknown")]
    [InlineData("0.1.0", "unknown")]
    [InlineData(null, "unknown")]
    public void The_build_is_named_if_it_is_known(string? version, string stamp) => Assert.Equal(stamp, BrokenPagePatch.Stamp(version));

    [Fact]
    public void Each_broken_page_is_logged_and_the_others_stay_as_they_are() => WithFix(true, () =>
    {
        Open(Page("game:first", Fail));
        Open(Page("game:second", Fail));
        Assert.Same(fine, Open(Page("game:third", () => fine)));
        Assert.Equal(2, logged.Count);
    });

    [Fact]
    public void A_page_that_works_later_is_shown() => WithFix(true, () =>
    {
        bool broken = true;
        var page = Page("game:sometimes", () => broken ? Fail() : fine);
        Open(page);
        broken = false;
        Assert.Same(fine, Open(page));
    });

    [Fact]
    public void Switched_off_the_error_reaches_the_game() => WithFix(false, () =>
    {
        Assert.Throws<InvalidOperationException>((System.Action)(() => Open(Page("game:blastingpowder", Fail))));
        Assert.Empty(logged);
    });

    /// <summary>Building in pieces has to see the error, to try it the game's way.</summary>
    [Fact]
    public void An_error_while_building_in_pieces_is_not_hidden() => WithFix(true, () =>
    {
        var work = new SlicedWork(() => Open(Page("game:blastingpowder", Fail)));
        work.Step(TimeSpan.FromSeconds(30));
        Assert.IsType<InvalidOperationException>(work.Error);
        Assert.Empty(logged);
    });

    // --- After building in pieces failed

    static readonly Exception inPieces = new InvalidOperationException("only works on the main thread");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_page_that_only_fails_in_pieces_is_built_at_once_from_then_on(bool on) => WithFix(on, () =>
    {
        var pieces = new PagesInPieces();
        GuiHandbookItemStackPage page = Page("game:odd", () => fine), other = Page("game:other", () => fine);
        Assert.True(pieces.Allowed(page));

        Assert.Same(fine, pieces.AtOnce(capi, page, inPieces, () => Open(page)));

        Assert.False(pieces.Allowed(page));
        Assert.True(pieces.Allowed(other));
        string line = Assert.Single(logged);
        Assert.Contains(page.PageCode, line);
        Assert.Contains("only works on the main thread", line);
    });

    [Fact]
    public void A_page_that_fails_both_ways_is_logged_as_broken_only() => WithFix(true, () =>
    {
        var pieces = new PagesInPieces();
        var page = Page("game:blastingpowder", Fail);
        Assert.Contains("MikeFix prevented a crash", TextOf(pieces.AtOnce(capi, page, inPieces, () => Open(page))));
        Assert.DoesNotContain("only works on the main thread", Assert.Single(logged));
        Assert.False(pieces.Allowed(page));
    });

    [Fact]
    public void Switched_off_a_page_that_fails_both_ways_fails_as_in_the_game() => WithFix(false, () =>
    {
        var pieces = new PagesInPieces();
        var page = Page("game:blastingpowder", Fail);
        Assert.Equal("no such recipe", Assert.Throws<InvalidOperationException>((System.Action)(() => pieces.AtOnce(capi, page, inPieces, () => Open(page)))).Message);
        Assert.Empty(logged);
        Assert.False(pieces.Allowed(page));
    });

    [Fact]
    public void Any_number_of_broken_pages_leaves_the_others_in_pieces() => WithFix(true, () =>
    {
        var pieces = new PagesInPieces();
        for (int i = 0; i < 50; i++)
        {
            var page = Page("game:broken" + i, Fail);
            pieces.AtOnce(capi, page, inPieces, () => Open(page));
        }
        Assert.True(pieces.Allowed(Page("game:other", () => fine)));
        Assert.Equal(50, logged.Count);
    });

    /// <summary>Then it is of no use, and each page would be built twice.</summary>
    [Fact]
    public void If_every_page_fails_in_pieces_they_are_all_built_at_once() => WithFix(true, () =>
    {
        var pieces = new PagesInPieces();
        void Odd(int count) { for (int i = 0; i < count; i++) { var page = Page("game:odd", () => fine); pieces.AtOnce(capi, page, inPieces, () => Open(page)); } }
        var other = Page("game:other", () => fine);
        Odd(PagesInPieces.Enough - 1);
        pieces.Worked();
        Odd(PagesInPieces.Enough - 1);
        Assert.True(pieces.Allowed(other)); // one worked in between
        Odd(1);
        Assert.False(pieces.Allowed(other));
        Assert.Contains("until the game restarts", logged.Last());
    });

    [Fact]
    public void A_broken_page_neither_counts_nor_starts_the_count_again() => WithFix(true, () =>
    {
        var pieces = new PagesInPieces();
        void Try(int count, System.Func<RichTextComponentBase[]> build) { for (int i = 0; i < count; i++) { var page = Page("game:some", build); pieces.AtOnce(capi, page, inPieces, () => Open(page)); } }
        var other = Page("game:other", () => fine);
        Try(PagesInPieces.Enough - 1, () => fine);
        Try(5, Fail);
        Assert.True(pieces.Allowed(other));
        Try(1, () => fine);
        Assert.False(pieces.Allowed(other));
    });

    /// <summary>Leaving a page ends its building with an error of its own, which must not turn into the message.</summary>
    [Fact]
    public void A_page_that_is_left_while_it_is_built_is_not_broken() => WithFix(true, () =>
    {
        var work = new SlicedWork(() => Open(Page("game:slow", () => { SlicedWork.Pause(); return fine; })));
        work.Step(TimeSpan.Zero);
        Assert.False(work.Done);
        work.Cancel();
        Assert.True(work.Done);
        Assert.Null(work.Error);
        Assert.Empty(logged);
    });
}
