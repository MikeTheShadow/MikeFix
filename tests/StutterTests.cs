using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Xunit;

namespace MikeFix.Tests;

public class StutterTests
{
    /// <summary>60 fps with vsync: 10 of 16 ms waiting for the screen.</summary>
    static readonly (FramePart, double)[] ordinary = [(FramePart.Screen, 10), (FramePart.Drawing, 4), (FramePart.Regular, 1), (FramePart.Chunks, 0.5), (FramePart.Flat, 0.5)];

    static Frame Ordinary(params (FramePart Part, double More)[] more)
    {
        var frame = new Frame();
        foreach (var (part, ms) in ordinary.Concat(more)) frame[part] += ms;
        frame.Total = frame.Parts.Sum();
        return frame;
    }

    static StutterTally Warm()
    {
        var tally = new StutterTally();
        for (int i = 0; i < StutterTally.Remembered; i++) tally.Count(Ordinary());
        return tally;
    }

    static StutterCause Cause(Frame frame, bool window = false)
    {
        var tally = Warm();
        Assert.True(tally.IsLong(frame));
        return tally.CauseOf(frame, window);
    }

    [Fact]
    public void Only_frames_much_longer_than_usual_are_long()
    {
        var tally = Warm();
        Assert.Equal(16, tally.UsualFrame, 6);
        Assert.False(tally.IsLong(Ordinary()));
        Assert.False(tally.IsLong(Ordinary((FramePart.Drawing, 24)))); // one picture of the screen missed is not enough
        Assert.True(tally.IsLong(Ordinary((FramePart.Drawing, 25.1))));
        Assert.False(new StutterTally().IsLong(Ordinary((FramePart.Drawing, 1000)))); // nothing to compare with yet
    }

    [Fact]
    public void Slow_games_need_twice_their_usual_frame()
    {
        var tally = new StutterTally();
        for (int i = 0; i < StutterTally.Remembered; i++) tally.Count(new Frame { Total = 60 });
        Assert.False(tally.IsLong(new Frame { Total = 110 }));
        Assert.True(tally.IsLong(new Frame { Total = 120 }));
    }

    [Theory]
    [InlineData(FramePart.Screen, StutterCause.Screen)]
    [InlineData(FramePart.Drawing, StutterCause.Drawing)]
    [InlineData(FramePart.Regular, StutterCause.Regular)]
    [InlineData(FramePart.Chunks, StutterCause.LandChanges)]
    [InlineData(FramePart.Tasks, StutterCause.Tasks)]
    [InlineData(FramePart.Input, StutterCause.Input)]
    [InlineData(FramePart.Flat, StutterCause.Overlays)]
    [InlineData(FramePart.Limiter, StutterCause.Unknown)]
    [InlineData(FramePart.Rest, StutterCause.Unknown)]
    internal void The_part_that_grew_most_is_the_cause(FramePart part, StutterCause cause) => Assert.Equal(cause, Cause(Ordinary((part, 80))));

    [Fact]
    public void New_land_and_windows_are_told_from_the_rest()
    {
        var chunks = Ordinary((FramePart.Chunks, 80));
        chunks.NewLandRecently = true;
        Assert.Equal(StutterCause.NewLand, Cause(chunks));
        var tasks = Ordinary((FramePart.Tasks, 80));
        tasks.NewLandRecently = true;
        Assert.Equal(StutterCause.Tasks, Cause(tasks));
        tasks.NewLandNow = true;
        Assert.Equal(StutterCause.LandArriving, Cause(tasks));
        Assert.Equal(StutterCause.Window, Cause(Ordinary((FramePart.Input, 80)), window: true));
        Assert.Equal(StutterCause.Window, Cause(Ordinary((FramePart.Flat, 80)), window: true));
        Assert.Equal(StutterCause.Regular, Cause(Ordinary((FramePart.Regular, 80)), window: true));
    }

    /// <summary>The wait for the screen gets shorter in a long frame, so two parts can each have grown by more than half.</summary>
    [Fact]
    public void Of_two_the_bigger_one_counts() =>
        Assert.Equal(StutterCause.Drawing, Cause(Ordinary((FramePart.Screen, -10), (FramePart.Chunks, 20), (FramePart.Drawing, 27))));

    [Fact]
    public void Nothing_is_claimed_when_no_part_stands_out() =>
        Assert.Equal(StutterCause.Unknown, Cause(Ordinary((FramePart.Chunks, 30), (FramePart.Regular, 30), (FramePart.Drawing, 30))));

    [Fact]
    public void A_cleanup_counts_wherever_it_falls()
    {
        var inTick = Ordinary((FramePart.Regular, 200));
        inTick.Pause = 190;
        Assert.Equal(StutterCause.Memory, Cause(inTick));
        // Started by another thread while the main one waits for the screen.
        var inScreen = Ordinary((FramePart.Screen, 191));
        inScreen.Pause = inScreen.PauseInScreen = 200;
        Assert.Equal(StutterCause.Memory, Cause(inScreen));
    }

    [Fact]
    public void A_slow_graphics_card_is_not_blamed_on_a_shorter_cleanup()
    {
        var frame = Ordinary((FramePart.Screen, 100));
        frame.Pause = frame.PauseInScreen = 60;
        Assert.Equal(StutterCause.Unknown, Cause(frame));
        frame.Pause = frame.PauseInScreen = 10;
        Assert.Equal(StutterCause.Screen, Cause(frame));
    }

    /// <summary>45 ms of cleanup in the tick would make it look like 70 of 100, though it took 25 itself.</summary>
    [Fact]
    public void A_short_cleanup_does_not_make_its_part_the_cause()
    {
        var frame = Ordinary((FramePart.Chunks, 30), (FramePart.Regular, 70));
        frame.Pause = 45;
        Assert.Equal(StutterCause.Unknown, Cause(frame));
    }

    [Fact]
    public void A_run_is_summed_up()
    {
        var tally = Warm();
        foreach (var (part, ms, window) in new (FramePart, double, string?)[] { (FramePart.Input, 50, "GuiDialogInventory"), (FramePart.Input, 70, "GuiDialogInventory"), (FramePart.Input, 30, "GuiDialogWorldMap"), (FramePart.Drawing, 100, "GuiDialogWorldMap") })
        {
            var frame = Ordinary((part, ms));
            tally.CountLong(frame, new(window, false, 10));
            tally.Count(frame);
        }
        var result = tally.Result();
        Assert.Equal((4, 250.0, 116.0), (result.LongFrames, Math.Round(result.Lost, 6), Math.Round(result.WorstFrame, 6)));
        Assert.Equal(16, result.UsualFrame, 6);
        Assert.Equal([(StutterCause.Window, "GuiDialogInventory", 2, 120.0), (StutterCause.Drawing, null, 1, 100.0), (StutterCause.Window, "GuiDialogWorldMap", 1, 30.0)],
            result.Causes.Select(c => (c.Cause, c.Window, c.Frames, Math.Round(c.Lost, 6))));
        Assert.Equal(10, result.Causes[0].ChunksWaiting, 6);
    }

    [Fact]
    public void What_is_usual_follows_the_game()
    {
        var tally = Warm();
        var slow = Ordinary((FramePart.Drawing, 24)); // 40 instead of 16 ms
        for (int i = 0; i < 120; i++) tally.Count(slow);
        Assert.Equal(40, tally.UsualFrame, 6); // half of the last 240
        Assert.True(Warm().IsLong(Ordinary((FramePart.Drawing, 50))));
        Assert.False(tally.IsLong(Ordinary((FramePart.Drawing, 50))));
        // Parts follow as well: of 50 ms more than usual, drawing is now to blame for 20 only.
        Assert.Equal(StutterCause.Regular, tally.CauseOf(Ordinary((FramePart.Drawing, 44), (FramePart.Regular, 30)), false));
        for (int i = 0; i < 60; i++) tally.Count(slow);
        Assert.Equal(40, tally.Result().UsualFrame, 6); // 16, 16, 40, 40: of two in the middle the later one
        for (int i = 0; i < 600; i++) tally.Count(Ordinary());
        Assert.Equal(16, tally.Result().UsualFrame, 6); // most of the run, not the end or the middle of it
    }

    [Fact]
    public void Ordinary_frames_make_no_garbage()
    {
        var (tally, frame) = (Warm(), Ordinary());
        for (int i = 0; i < 1000; i++) { _ = tally.IsLong(frame); tally.Count(frame); }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 6000; i++) { _ = tally.IsLong(frame); tally.Count(frame); }
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4096); // the list of usual frames may grow once
    }

    // --- Suggestions

    static StutterNumbers Run(params CauseSum[] causes) => new()
    {
        Seconds = 900, UsualFrame = 16, LongFrames = causes.Sum(c => c.Frames), Lost = causes.Sum(c => c.Lost), WorstFrame = causes.Select(c => c.WorstFrame).DefaultIfEmpty().Max(), Singleplayer = true, ViewDistance = 512, Causes = [.. causes],
    };

    static CauseSum Of(StutterCause cause, double lost = 10_000, int frames = 20) => new() { Cause = cause, Lost = lost, Frames = frames, WorstFrame = 300, WorstPause = 300 };

    static StutterSetup Setup(Action<StutterSetup>? change = null)
    {
        var setup = new StutterSetup { OptimizeRam = 1, ViewDistance = 256, ChunkLimiter = 3 };
        change?.Invoke(setup);
        return setup;
    }

    static List<string> Both(StutterNumbers run, StutterSetup setup) => [.. StutterReport.Suggest(run, setup).Select(s => $"{s.Do} {s.Why}")];

    static List<string> Suggest(CauseSum cause, Action<StutterSetup>? change = null) => Both(Run(cause), Setup(change));

    [Fact]
    public void Nothing_is_suggested_without_a_reason()
    {
        foreach (var cause in Enum.GetValues<StutterCause>()) Assert.Empty(Suggest(Of(cause)));
        Assert.Contains("No setting is known", StutterReport.Text(Run(Of(StutterCause.Regular)), null, Setup()));
        Assert.Contains("half of your mods", StutterReport.Text(Run(Of(StutterCause.Regular)), null, Setup()));
        Assert.DoesNotContain("half of your mods", StutterReport.Text(Run(Of(StutterCause.Memory)), null, Setup()));
    }

    [Fact]
    public void Memory()
    {
        void All(StutterSetup s) { s.OptimizeRam = 2; s.ServerGc = true; s.Config.RestIdleChunkThread = true; s.ViewDistance = 512; }
        var some = Suggest(Of(StutterCause.Memory), All);
        Assert.Equal(3, some.Count);
        Assert.Contains("Optimize somewhat", some[0]);
        Assert.Contains("DOTNET_gcServer", some[1]);
        Assert.Contains("RestIdleChunkThread off", some[2]);

        var full = Of(StutterCause.Memory);
        full.WithMemoryNearlyFull = 7;
        some = Suggest(full, All);
        Assert.Contains("Close other programs", some[0]);
        Assert.Contains("512 to 384", some[1]);
        Assert.Contains("DOTNET_gcServer", some[2]);
        Assert.DoesNotContain(some, s => s.Contains("Optimize somewhat") || s.Contains("RestIdle"));

        // With room for more: these two would need more memory, so they are left out on purpose.
        void Needing(StutterSetup s) { s.OptimizeRam = 2; s.Config.RestIdleChunkThread = true; }
        Assert.Contains("Close other programs", Assert.Single(Suggest(full, Needing)));
        full.WithMemoryNearlyFull = 6; // of 20: less than a third
        Assert.Equal(2, Suggest(full, Needing).Count);

        // Divided by cores, there is something better to try first. What is on already is said so, and not only hinted at.
        Assert.Contains("Add DOTNET_GCHeapCount=8", Assert.Single(Suggest(Of(StutterCause.Memory), s => (s.ServerGc, s.GcHeaps) = (true, 24))));
        Assert.Contains("remove DOTNET_gcServer=1 where you start the game It is on now", Assert.Single(Suggest(Of(StutterCause.Memory), s => (s.ServerGc, s.GcHeaps) = (true, 8))));
        Assert.Empty(Suggest(Of(StutterCause.Memory), s => s.GcHeaps = 24));

        var brief = Of(StutterCause.Memory);
        brief.WorstPause = 90;
        Assert.Empty(Suggest(brief, s => s.ServerGc = true));
        var elsewhere = Run(Of(StutterCause.Memory));
        elsewhere.Singleplayer = false;
        Assert.Empty(Both(elsewhere, Setup(s => s.Config.RestIdleChunkThread = true)));
    }

    [Theory]
    [InlineData(StutterCause.Screen)]
    [InlineData(StutterCause.Drawing)]
    public void Graphics(StutterCause cause)
    {
        var some = Suggest(Of(cause), s => (s.Shadows, s.Ssao, s.ViewDistance) = (2, 1, 1024));
        Assert.Equal(3, some.Count);
        Assert.Contains("Shadows", some[0]);
        Assert.Contains("SSAO", some[1]);
        Assert.Contains("1024 to 768", some[2]);
        Assert.Empty(Suggest(Of(cause), s => s.Shadows = 1));
    }

    [Fact]
    public void New_land()
    {
        var land = Of(StutterCause.NewLand);
        land.ChunksWaiting = 25;
        Assert.Contains("chunkVerticesUploadRateLimiter 4", Assert.Single(Suggest(land)));
        Assert.Empty(Suggest(land, s => s.ChunkLimiter = 4)); // 25 of 48: it is not what decides
        Assert.Empty(Suggest(land, s => s.ChunkLimiter = -1));
        land.ChunksWaiting = 100_000;
        Assert.Empty(Suggest(land, s => s.ChunkLimiter = 6));
        land.Cause = StutterCause.LandArriving; // the setting doesn't reach that
        Assert.Empty(Suggest(land, s => s.ViewDistance = 1024));
    }

    [Fact]
    public void Handbook()
    {
        var book = Of(StutterCause.Window);
        book.Window = "GuiDialogSurvivalHandbook";
        Assert.Empty(Suggest(book));
        Assert.Contains("LoadHandbookLazily on", Assert.Single(Suggest(book, s => s.Config.LoadHandbookLazily = false)));
        book.Window = "GuiDialogInventory";
        Assert.Empty(Suggest(book, s => s.Config.LoadHandbookLazily = false));
    }

    [Fact]
    public void What_can_be_applied_says_the_same_as_the_text()
    {
        void All(StutterSetup s) { (s.OptimizeRam, s.ServerGc, s.ViewDistance, s.Shadows, s.Ssao) = (2, true, 512, 3, 2); s.Config.RestIdleChunkThread = true; }
        string Of1(StutterCause cause) => string.Join(", ", StutterReport.Suggest(Run(Of(cause)), Setup(All)).Select(s => s.Change is { } c ? $"{c.What} {c.From} {c.To}" : "by hand"));
        Assert.Equal("OptimizeRam 2 1, by hand, RestIdleChunkThread 1 0", Of1(StutterCause.Memory));
        Assert.Equal("Shadows 3 2, Ssao 2 1, ViewDistance 512 384", Of1(StutterCause.Drawing));
        var land = Of(StutterCause.NewLand);
        land.ChunksWaiting = 60;
        var change = StutterReport.Suggest(Run(land), Setup())[0].Change!;
        Assert.Equal((StutterSetting.ChunkLimiter, 3, 4), (change.What, change.From, change.To));
        var book = Of(StutterCause.Window);
        book.Window = "GuiDialogHandbook";
        change = StutterReport.Suggest(Run(book), Setup(s => s.Config.NarrowHandbookPages = false))[0].Change!;
        Assert.Equal((StutterSetting.NarrowHandbookPages, 0, 1), (change.What, change.From, change.To));

        var text = StutterReport.Text(Run(Of(StutterCause.Memory)), null, Setup(All));
        Assert.Contains("stutter fix", text);
        Assert.Contains("Only number 2 has to be done by hand", text);
        Assert.DoesNotContain("by hand", StutterReport.Text(Run(Of(StutterCause.Drawing)), null, Setup(All)));
        var full = Of(StutterCause.Memory);
        full.WithMemoryNearlyFull = 20;
        Assert.Contains("Numbers 1 and 3 have to be done by hand", StutterReport.Text(Run(full), null, Setup(All)));
        Assert.DoesNotContain("stutter fix", StutterReport.Text(Run(Of(StutterCause.Memory)), null, Setup(s => s.ServerGc = true))); // nothing in it can be
    }

    [Fact]
    public void Small_causes_get_no_suggestion_and_the_biggest_comes_first()
    {
        void Change(StutterSetup s) => (s.OptimizeRam, s.Shadows) = (2, 4);
        var some = Both(Run(Of(StutterCause.Drawing, 6000), Of(StutterCause.Memory, 4000)), Setup(Change));
        Assert.Contains("Shadows", some[0]);
        Assert.Contains("Optimize", some[1]);
        Assert.Single(Both(Run(Of(StutterCause.Drawing, 9000), Of(StutterCause.Memory, 1000)), Setup(Change)));
        Assert.Empty(Both(Run(Of(StutterCause.Memory, 400, 2)), Setup(Change)));
        var single = Of(StutterCause.Memory, 800, 1);
        single.WorstFrame = 800;
        Assert.Single(Both(Run(single), Setup(Change)));
    }

    [Fact]
    public void A_smooth_game_is_told_so()
    {
        var run = Run(Of(StutterCause.Memory, 900));
        Assert.Contains("hardly any stutter", StutterReport.Text(run, null, Setup(s => s.OptimizeRam = 2)));
        run.Seconds = 120; // the same in two minutes is a lot
        Assert.DoesNotContain("hardly any", StutterReport.Text(run, null, Setup()));
        run = Run(Of(StutterCause.Memory, 800, 1));
        run.WorstFrame = run.Causes[0].WorstFrame = 800;
        Assert.DoesNotContain("hardly any", StutterReport.Text(run, null, Setup()));
        Assert.Contains("hardly any stutter", StutterReport.Text(Run(), null, Setup()));
    }

    // --- Comparing and wording

    [Fact]
    public void Two_runs_are_compared()
    {
        StutterNumbers Lost(double ms) => Run(Of(StutterCause.Memory, ms));
        Assert.Contains("better", StutterReport.Compare(Lost(10_000), Lost(5000)));
        Assert.Contains("worse", StutterReport.Compare(Lost(5000), Lost(10_000)));
        Assert.Contains("no clear difference", StutterReport.Compare(Lost(10_000), Lost(8000)));
        Assert.Contains("no clear difference", StutterReport.Compare(Run(), Run()));
        var half = Lost(5000);
        half.Seconds = 450; // as much per minute
        Assert.Contains("no clear difference", StutterReport.Compare(Lost(10_000), half));

        var other = Lost(10_000);
        (other.ViewDistance, other.BlocksMoved) = (384, 150);
        var text = StutterReport.Compare(Lost(10_000), other);
        Assert.Contains("512 then and is 384 now", text);
        Assert.DoesNotContain("hard to compare", text);
        other.BlocksMoved = 2000;
        Assert.Contains("travelled much more", StutterReport.Compare(Lost(10_000), other));
        other.Singleplayer = false;
        Assert.Contains("multiplayer", StutterReport.Compare(Lost(10_000), other));
    }

    [Theory]
    [InlineData("GuiDialogCommandHandbook", "The handbook")]
    [InlineData("GuiDialogInventory", "The inventory")]
    [InlineData("GuiDialogBlockEntityFirepit", "The window \"Block Entity Firepit\"")]
    [InlineData("GuiDialog", "The window \"Dialog\"")]
    [InlineData("HUDThing", "The window \"HUDThing\"")]
    public void Windows_get_a_name(string type, string name) => Assert.Equal(name, StutterReport.WindowName(type));

    [Fact]
    public void Numbers_are_the_same_in_every_language_and_the_chat_can_show_it()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new("de-DE");
            var run = Run(Of(StutterCause.Memory, 12_340));
            (run.Seconds, run.ServerStops, run.WorstServerStop) = (630, 1, 1900);
            var text = StutterReport.Text(run, run, Setup(s => (s.OptimizeRam, s.Shadows, s.ServerGc) = (2, 4, true)));
            Assert.Contains("Stutter report: 10.5m", text);
            Assert.Contains("stood still once, for up to 1.9s", text);
            Assert.Contains("Longest frame: 300ms", text);
            Assert.Equal(text, CompatTalk.Safe(text));
            // The chat has the same, with bold headings and no other tags.
            run.Causes[0] = new() { Cause = StutterCause.Window, Window = "GuiDialogList<thing>{0}", Frames = 20, Lost = 12_340, WorstFrame = 300 };
            var chat = StutterReport.Text(run, run, Setup(), chat: true);
            Assert.Contains("<strong>Causes:</strong>", chat);
            Assert.Contains("List(thing)(0)", chat);
            var plain = chat.Replace("<strong>", "").Replace("</strong>", "");
            Assert.Equal(StutterReport.Text(run, run, Setup()), plain);
            Assert.Equal(plain, CompatTalk.Safe(plain));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
