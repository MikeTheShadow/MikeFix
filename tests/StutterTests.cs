using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Vintagestory.API.Common;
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

    [Fact]
    public void The_file_has_the_run_over_time_and_every_long_frame()
    {
        var tally = Warm();
        var frame = Ordinary((FramePart.Tasks, 300));
        frame.Pause = 12;
        tally.CountLong(frame, new("GuiDialogInventory", false, 7, new(2027, 1, 2, 13, 5, 9)));
        tally.Count(frame);
        var now = tally.Result();
        var samples = new StutterSamples();
        string[] game = [.. Enumerable.Repeat("0", StutterSamples.Columns.Length - 8 - Frame.PartCount)];
        samples.Write(default, 5, game); // nothing counted, so no line
        for (int i = 0; i < 99; i++) samples.Add(Ordinary());
        samples.AddLong(300);
        samples.Add(frame);
        samples.Write(new(2027, 1, 2, 13, 5, 10), 65, game);
        Assert.False(samples.Any);
        var row = Assert.Single(samples.Rows);
        Assert.Equal(StutterSamples.Columns.Length, row.Length);
        Assert.Equal(("13:05:10", "1:05", "1.9", "52.6", "3.2", "316.0", "1", "300"), (row[0], row[1], row[2], row[3], row[4], row[5], row[6], row[7]));
        Assert.Equal("3.00", row[8 + (int)FramePart.Tasks]);
        now.Samples = samples.Rows;
        now.Problems = ["13:05:08 Error: broken"];

        var lines = StutterData.Text(now, ["Mods (1): mikefix"]).Split('\n', StringSplitOptions.TrimEntries);
        Assert.Equal(StutterData.Mark, lines[0]);
        Assert.Contains("Mods (1): mikefix", lines);
        Assert.Contains("13:05:08 Error: broken", lines);
        Assert.Contains(lines, l => l.StartsWith("13:05:10  1:05  1.9 "));
        var columns = lines.Last(l => l.StartsWith("clock ")).Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var one = lines.Single(l => l.StartsWith("13:05:09")).Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(columns.Length, one.Length);
        Assert.Equal(("0:03", "16.0", "316.0", "12.0", "7", "Tasks", "GuiDialogInventory"), (one[1], one[2], one[3], one[4], one[^3], one[^2], one[^1]));
        Assert.Equal(columns.Length, lines.Single(l => l.StartsWith("average ")).Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length);
        Assert.DoesNotContain(lines, l => l.EndsWith("more are left out."));
    }

    [Fact]
    public void The_game_still_knows_the_refresh_rate_under_these_names()
    {
        var type = typeof(Vintagestory.Client.NoObf.ClientPlatformWindows);
        foreach (string name in StutterData.ToRefreshRate)
            type = StutterData.Member(type, name) switch { System.Reflection.PropertyInfo p => p.PropertyType, System.Reflection.FieldInfo f => f.FieldType, _ => throw new MissingMemberException(type.Name, name) };
        Assert.Equal(typeof(int), type);
    }

    [Fact]
    public void Problems_are_kept_once_and_without_names()
    {
        var problems = new StutterProblems();
        for (int i = 0; i < 2; i++) problems.OnLog(EnumLogType.Error, "{0} lost /home/some one/mods/x and /home/some%20one/y\nat line 5", "Someone");
        problems.OnLog(EnumLogType.Notification, "all is well");
        problems.OnLog(EnumLogType.Warning, "{broken");
        problems.OnLog(EnumLogType.Warning, "{5}", 1);
        problems.OnLog(EnumLogType.Error, null!);
        problems.OnLog(EnumLogType.Warning, "no answer from 10.0.0.12:42420 or play.example.org for Saves/My world.vcdbs");
        Assert.Equal(["Error: (player) lost ~/mods/x and ~/y", "Warning: {broken", "Warning: {5}", "Error: ", "Warning: no answer from (address) or (server) for Saves/(world).vcdbs"],
            problems.Lines([("Someone", "(player)"), ("/home/some one", "~"), ("play.example.org", "(server)"), (null!, "?")]).Select(l => l[9..]));
        for (int i = 0; i < 500; i++) problems.OnLog(EnumLogType.Warning, "{0}", i);
        Assert.Equal(200, problems.Lines([]).Count);
    }

    [Fact]
    public void Endless_stutter_does_not_fill_the_memory()
    {
        var tally = Warm();
        for (int i = 0; i < StutterTally.MostFrames + 5; i++) tally.CountLong(Ordinary((FramePart.Tasks, 300)), default);
        Assert.Equal(StutterTally.MostFrames, tally.Result().Frames.Count);
        Assert.Contains("5 more are left out.", StutterData.Text(tally.Result(), []));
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
        Assert.Contains("review what you have installed", StutterReport.Text(Run(Of(StutterCause.Regular)), null, Setup()));
        Assert.DoesNotContain("review what you have installed", StutterReport.Text(Run(Of(StutterCause.Memory)), null, Setup()));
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
        List<string> Suggest(CauseSum most, Action<StutterSetup>? change = null) => Both(Run(most, Of(StutterCause.Screen, 2500)), Setup(change)); // it waits for the card as well
        var some = Suggest(Of(cause), s => (s.Shadows, s.Ssao, s.ViewDistance) = (2, 1, 1024));
        Assert.Equal(3, some.Count);
        Assert.Contains("Shadows", some[0]);
        Assert.Contains("SSAO", some[1]);
        Assert.Contains("1024 to 768", some[2]);
        Assert.Empty(Suggest(Of(cause), s => s.Shadows = 1));
    }

    /// <summary>A mod that holds up the game while it draws looks the same as a slow graphics card, except that the game doesn't wait for the card itself.</summary>
    [Fact]
    public void Drawing_alone_says_nothing_about_the_graphics_card()
    {
        void All(StutterSetup s) => (s.Shadows, s.Ssao, s.ViewDistance) = (2, 1, 1024);
        Assert.Empty(Suggest(Of(StutterCause.Drawing), All));
        Assert.Contains("review what you have installed", StutterReport.Text(Run(Of(StutterCause.Drawing)), null, Setup(All)));
        Assert.DoesNotContain("review what you have installed", StutterReport.Text(Run(Of(StutterCause.Drawing), Of(StutterCause.Screen)), null, Setup(All)));
    }

    // --- The server

    static StutterNumbers Heard(Action<ServerSilence> what, double seconds = 120)
    {
        var silence = new ServerSilence();
        what(silence);
        var numbers = new StutterNumbers { Seconds = seconds, ViewDistance = 512 };
        silence.Result(numbers);
        return numbers;
    }

    /// <summary>Something every so many milliseconds, seen from frames of 10 ms.</summary>
    static long Hear(ServerSilence silence, long from, int times, int every)
    {
        for (int i = 1; i <= times; i++) silence.Frame(from + i * every, 10, 0);
        return from + times * every;
    }

    [Fact]
    public void A_server_that_hangs_is_noticed()
    {
        var run = Heard(s =>
        {
            long at = Hear(s, 1000, 600, 100);
            s.Frame(at += 1510, 10, 0);
            at = Hear(s, at, 300, 100);
            s.Frame(at += 1010, 10, 0);
            Hear(s, at, 300, 100);
        });
        Assert.Equal((2, 1500, 0), (run.Silences, run.WorstSilence, run.SlowMs));
        var text = StutterReport.Text(run, null, Setup());
        Assert.Contains("It went silent 2 times, for up to 1.5s", text);
        Assert.Contains("None: your game itself hardly stutters", text);
        Assert.DoesNotContain("slow to answer", text);
        Assert.Equal(text, CompatTalk.Safe(text));
    }

    [Fact]
    public void A_slow_server_is_noticed()
    {
        var run = Heard(s => Hear(s, Hear(s, 1000, 1000, 100), 80, 260));
        Assert.Equal((0, 80 * 250), (run.Silences, run.SlowMs));
        Assert.Contains("It was slow to answer for 20s in all", StutterReport.Text(run, null, Setup()));
    }

    [Fact]
    public void Usual_silence_long_frames_pauses_and_quiet_servers_are_not_held_against_the_server()
    {
        var run = Heard(s =>
        {
            long at = Hear(s, 1000, 600, 130);
            s.Frame(at += 580, 10, 0); // one short silence, as measured on a good server
            s.Frame(at += 3000, 2950, 0); // the game itself stood still, and couldn't look
            at = Hear(s, at, 300, 100);
            s.Skip(at); // the menu was open
            s.Frame(at, 10, 0);
            Hear(s, at + 60_000, 300, 100);
        });
        Assert.Equal(0, run.Silences);
        Assert.DoesNotContain("The server", StutterReport.Text(run, null, Setup()));
        Assert.Equal(0, Heard(s => Hear(s, 1000, 60, 2000)).Silences); // hardly anything ever arrives
    }

    /// <summary>First a pause in which nothing could be read, then a long frame during which the packets went on.</summary>
    [Fact]
    public void A_pause_and_a_long_frame_after_each_other_are_both_taken_off()
    {
        var run = Heard(s =>
        {
            long at = Hear(s, 1000, 600, 100);
            for (int i = 0; i < 3; i++)
            {
                s.Frame(at, 816, 800);
                s.Frame(at += 1610, 800, 0);
                at = Hear(s, at, 30, 100);
            }
        });
        Assert.Equal((0, 0), (run.Silences, run.SlowMs));
    }

    /// <summary>It stops the thread that reads packets as well, which may only go on after the frame with the pause.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void Cleaning_up_memory_is_not_held_against_the_server(int arrivedBeforeThePause)
    {
        var run = Heard(s =>
        {
            long at = Hear(s, 1000, 300, 100);
            for (int i = 0; i < 20; i++)
            {
                s.Frame(at += arrivedBeforeThePause, 2110, 2100);
                s.Frame(at += 2110, 16, 0);
                at = Hear(s, at, 30, 100);
            }
        });
        Assert.Equal((0, 0), (run.Silences, run.SlowMs));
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
        Assert.Equal("Shadows 3 2, Ssao 2 1, ViewDistance 512 384", Of1(StutterCause.Screen));
        var land = Of(StutterCause.NewLand);
        land.ChunksWaiting = 60;
        var change = StutterReport.Suggest(Run(land), Setup())[0].Change!;
        Assert.Equal((StutterSetting.ChunkLimiter, 3, 4), (change.What, change.From, change.To));
        var book = Of(StutterCause.Window);
        book.Window = "GuiDialogHandbook";
        change = StutterReport.Suggest(Run(book), Setup(s => s.Config.NarrowHandbookPages = false))[0].Change!;
        Assert.Equal((StutterSetting.NarrowHandbookPages, 0, 1), (change.What, change.From, change.To));

        var text = StutterReport.Text(Run(Of(StutterCause.Memory)), null, Setup(All));
        Assert.Contains("can make these changes", text);
        Assert.Contains("Only number 2 has to be done by hand", text);
        Assert.DoesNotContain("by hand", StutterReport.Text(Run(Of(StutterCause.Screen)), null, Setup(All)));
        var full = Of(StutterCause.Memory);
        full.WithMemoryNearlyFull = 20;
        Assert.Contains("Numbers 1 and 3 have to be done by hand", StutterReport.Text(Run(full), null, Setup(All)));
        Assert.DoesNotContain("can make these changes", StutterReport.Text(Run(Of(StutterCause.Memory)), null, Setup(s => s.ServerGc = true))); // nothing in it can be
    }

    [Fact]
    public void Small_causes_get_no_suggestion_and_the_biggest_comes_first()
    {
        void Change(StutterSetup s) => (s.OptimizeRam, s.Shadows) = (2, 4);
        var some = Both(Run(Of(StutterCause.Screen, 6000), Of(StutterCause.Memory, 4000)), Setup(Change));
        Assert.Contains("Shadows", some[0]);
        Assert.Contains("Optimize", some[1]);
        Assert.Single(Both(Run(Of(StutterCause.Screen, 9000), Of(StutterCause.Memory, 1000)), Setup(Change)));
        Assert.Empty(Both(Run(Of(StutterCause.Memory, 400, 2)), Setup(Change)));
        var single = Of(StutterCause.Memory, 800, 1);
        single.WorstFrame = 800;
        Assert.Single(Both(Run(single), Setup(Change)));
    }

    [Fact]
    public void A_smooth_game_is_told_so()
    {
        var run = Run(Of(StutterCause.Memory, 900));
        Assert.Contains("No significant stutter", StutterReport.Text(run, null, Setup(s => s.OptimizeRam = 2)));
        run.Seconds = 120; // the same in two minutes is a lot
        Assert.DoesNotContain("No significant", StutterReport.Text(run, null, Setup()));
        run = Run(Of(StutterCause.Memory, 800, 1));
        run.WorstFrame = run.Causes[0].WorstFrame = 800;
        Assert.DoesNotContain("No significant", StutterReport.Text(run, null, Setup()));
        Assert.Contains("No significant stutter", StutterReport.Text(Run(), null, Setup()));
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
            Assert.Contains("Benchmark report: 10.5m", text);
            Assert.Contains("stood still once, for up to 1.9s", text);
            Assert.Contains("Longest frame: 300ms", text);
            Assert.Equal(text, CompatTalk.Safe(text));
            // The window has the same, with bold headings and no other tags.
            run.Causes[0] = new() { Cause = StutterCause.Window, Window = "GuiDialogList<thing>{0}", Frames = 20, Lost = 12_340, WorstFrame = 300 };
            var shown = StutterReport.Text(run, run, Setup(), window: true);
            Assert.Contains("<strong>Causes:</strong>", shown);
            Assert.Contains("List(thing)(0)", shown);
            var plain = shown.Replace("<strong>", "").Replace("</strong>", "");
            Assert.Equal(StutterReport.Text(run, run, Setup()), plain);
            Assert.Equal(plain, CompatTalk.Safe(plain));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
