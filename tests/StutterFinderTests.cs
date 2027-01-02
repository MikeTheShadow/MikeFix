using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class StutterFinderTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "mikefix-stutter-" + Guid.NewGuid());

    public void Dispose()
    {
        ServerStops.Count(false);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    static long At(double ms) => 1 + (long)(ms * Stopwatch.Frequency / 1000);

    [Fact]
    public void A_server_that_stands_still_is_noticed_and_a_pause_is_not()
    {
        ServerStops.Clear();
        ServerStops.Count(true);
        ServerStops.Tick(At(0), 0);
        ServerStops.Tick(At(33), 0);
        ServerStops.Tick(At(500), 0); // less than half a second
        Assert.Equal(0, ServerStops.Read().Count);
        ServerStops.Tick(At(1400), 0);
        ServerStops.Count(false); // the game is paused
        ServerStops.Tick(At(1450), 0); // the server may still tick, or not
        ServerStops.Tick(At(9000), 0);
        ServerStops.Count(true);
        ServerStops.Tick(At(20_000), 0);
        ServerStops.Tick(At(20_600), 0);
        ServerStops.Count(false); // a short one, without a tick in between
        ServerStops.Count(true);
        ServerStops.Tick(At(22_000), 0);
        var (count, worst) = ServerStops.Read();
        Assert.Equal(2, count);
        Assert.Equal(900, worst, 3);
        ServerStops.Clear();
        Assert.Equal((0, 0), ServerStops.Read());
        // Cleaning up memory stops the server as well, but that is a cause of long frames and not the world being saved.
        ServerStops.Tick(At(30_000), 100);
        ServerStops.Clear(); // the time until here
        ServerStops.Tick(At(30_900), 850);
        Assert.Equal(0, ServerStops.Read().Count);
        ServerStops.Tick(At(31_900), 1050);
        Assert.Equal(1, ServerStops.Read().Count);
        Assert.Equal(800, ServerStops.Read().Worst, 3);
        ServerStops.Clear();
    }

    [Fact]
    public void The_last_report_is_kept_for_the_next_run()
    {
        var files = new StutterFiles(folder);
        Assert.Null(files.Before());
        Assert.Null(files.LastReport());
        var numbers = new StutterNumbers { Seconds = 900, Lost = 1234.5, Singleplayer = true, Causes = [new() { Cause = StutterCause.Window, Window = "GuiDialogInventory", Lost = 1234.5, Frames = 7 }] };
        Assert.Null(files.Save(numbers, "the report"));
        Assert.Null(files.Save(numbers, "the report"));
        Assert.Equal("the report", files.LastReport());
        var before = files.Before()!;
        Assert.Equal((900, 1234.5, true), (before.Seconds, before.Lost, before.Singleplayer));
        Assert.Equal((StutterCause.Window, "GuiDialogInventory", 7), (before.Causes[0].Cause, before.Causes[0].Window, before.Causes[0].Frames));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ \"Seconds\": ")]
    [InlineData("{ \"Causes\": null }")]
    [InlineData("{ \"Suggested\": null }")]
    [InlineData("{ \"Suggested\": [null] }")]
    [InlineData("{ \"Causes\": [null] }")]
    [InlineData("{ \"Suggested\": [{ \"What\": 99, \"From\": 0, \"To\": 1 }] }")]
    [InlineData("{ \"Suggested\": [{ \"What\": \"Later\", \"From\": 0, \"To\": 1 }] }")]
    [InlineData("[]")]
    public void A_broken_file_is_as_good_as_none(string text)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "stutter.json"), text);
        Assert.Null(new StutterFiles(folder).Before());
    }

    [Fact]
    public void A_report_that_cannot_be_saved_is_no_crash()
    {
        File.WriteAllText(folder, ""); // a file where the folder should be
        try { Assert.NotNull(new StutterFiles(folder).Save(new(), "")); }
        finally { File.Delete(folder); }
    }

    readonly Dictionary<StutterSetting, int> game = new() { [StutterSetting.ViewDistance] = 512, [StutterSetting.OptimizeRam] = 2, [StutterSetting.Shadows] = 3 };

    StutterChanges Changes(Action<StutterSetting, int>? write = null) => new(Path.Combine(folder, "stutter-undo.json"), what => game[what], write ?? ((what, value) => game[what] = value));

    static StutterChange To(StutterSetting what, int from, int to) => new() { What = what, From = from, To = to };

    [Fact]
    public void Changes_are_made_and_taken_back()
    {
        Assert.Contains("nothing to put back", Changes().Undo());
        Assert.Contains("nothing that can be changed", Changes().Apply([]));
        var said = Changes().Apply([To(StutterSetting.ViewDistance, 512, 384), To(StutterSetting.OptimizeRam, 2, 1), To(StutterSetting.Shadows, 4, 3)]);
        Assert.Equal((384, 1, 3), (game[StutterSetting.ViewDistance], game[StutterSetting.OptimizeRam], game[StutterSetting.Shadows]));
        Assert.Contains("View Distance: 512 to 384", said);
        Assert.Contains("\"Optimize somewhat\", from the next time you join", said);
        Assert.Contains("Shadows: already 3", said);
        Assert.Contains("join it again", said);

        Assert.Contains("Run .mikefix stutter start again", Changes().Apply([To(StutterSetting.ViewDistance, 384, 288)])); // after another run
        game[StutterSetting.OptimizeRam] = 0; // the player's own choice, which stays
        said = Changes().Undo();
        Assert.Equal((512, 0, 3), (game[StutterSetting.ViewDistance], game[StutterSetting.OptimizeRam], game[StutterSetting.Shadows]));
        Assert.Contains("left at 0", said);
        Assert.Contains("nothing to put back", Changes().Undo());
    }

    [Fact]
    public void What_the_player_has_changed_since_the_report_is_left_alone()
    {
        game[StutterSetting.ViewDistance] = 1024;
        Assert.Contains("Nothing was changed", Changes().Apply([To(StutterSetting.ViewDistance, 512, 384)]));
        Assert.Equal(1024, game[StutterSetting.ViewDistance]);
        Assert.Contains("nothing to put back", Changes().Undo());
    }

    [Fact]
    public void Nothing_is_changed_that_could_not_be_taken_back()
    {
        File.WriteAllText(folder, ""); // a file where the folder should be
        try
        {
            Assert.Contains("Nothing was changed", Changes().Apply([To(StutterSetting.ViewDistance, 512, 384)]));
            Assert.Equal(512, game[StutterSetting.ViewDistance]);
        }
        finally { File.Delete(folder); }
    }

    [Fact]
    public void One_that_fails_does_not_stop_the_others_and_can_be_put_back_later()
    {
        void Write(StutterSetting what, int value) { if (what == StutterSetting.OptimizeRam) throw new InvalidOperationException("no <b>"); game[what] = value; }
        Changes().Apply([To(StutterSetting.OptimizeRam, 2, 1), To(StutterSetting.ViewDistance, 512, 384)]);
        Assert.Contains("couldn't be changed: no (b)", Changes(Write).Undo());
        Assert.Equal((512, 1), (game[StutterSetting.ViewDistance], game[StutterSetting.OptimizeRam]));
        Changes().Undo();
        Assert.Equal(2, game[StutterSetting.OptimizeRam]);
    }

    [Fact]
    public void One_that_could_not_be_changed_is_not_taken_back_from_the_player()
    {
        static void Fail(StutterSetting what, int value) => throw new InvalidOperationException("no");
        Assert.Contains("Nothing was changed", Changes(Fail).Apply([To(StutterSetting.OptimizeRam, 2, 1)]));
        game[StutterSetting.OptimizeRam] = 1; // by the player
        Assert.Contains("nothing to put back", Changes().Undo());
        Assert.Equal(1, game[StutterSetting.OptimizeRam]);

        // What the first time has saved still counts after a second that failed.
        Changes().Apply([To(StutterSetting.ViewDistance, 512, 384)]);
        Changes(Fail).Apply([To(StutterSetting.ViewDistance, 384, 288)]);
        Changes().Undo();
        Assert.Equal(512, game[StutterSetting.ViewDistance]);
    }

    [Fact]
    public void One_that_fails_after_the_change_can_be_taken_back()
    {
        void Late(StutterSetting what, int value) { game[what] = value; throw new InvalidOperationException("shaders"); }
        var said = Changes(Late).Apply([To(StutterSetting.Shadows, 3, 2)]);
        Assert.Contains("Shadows: 3 to 2, but with an error", said);
        Assert.DoesNotContain("Nothing was changed", said);
        Changes().Undo();
        Assert.Equal(3, game[StutterSetting.Shadows]);
        Assert.Contains("nothing to put back", Changes().Undo());
    }

    [Fact]
    public void One_that_cannot_be_read_does_not_stop_the_others()
    {
        Changes().Apply([To(StutterSetting.OptimizeRam, 2, 1), To(StutterSetting.ViewDistance, 512, 384)]);
        var unreadable = new StutterChanges(Path.Combine(folder, "stutter-undo.json"), what => what == StutterSetting.OptimizeRam ? throw new IOException("locked") : game[what], (what, value) => game[what] = value);
        Assert.Contains("couldn't be read: locked", unreadable.Undo());
        Assert.Equal((512, 1), (game[StutterSetting.ViewDistance], game[StutterSetting.OptimizeRam]));
        Changes().Undo();
        Assert.Equal(2, game[StutterSetting.OptimizeRam]);
    }

    [Fact]
    public void One_that_cannot_even_be_read_after_it_failed_can_still_be_put_back()
    {
        bool locked = false;
        StutterChanges Locking() => new(Path.Combine(folder, "stutter-undo.json"), what => locked ? throw new IOException("locked") : game[what], (what, value) => { locked = true; throw new IOException("locked"); });
        Changes().Apply([To(StutterSetting.OptimizeRam, 2, 1)]);
        Assert.Contains("couldn't be changed", Locking().Undo());
        Changes().Undo();
        Assert.Equal(2, game[StutterSetting.OptimizeRam]);

        locked = false;
        Locking().Apply([To(StutterSetting.OptimizeRam, 2, 1)]); // nobody knows whether it was changed
        game[StutterSetting.OptimizeRam] = 1;
        Changes().Undo();
        Assert.Equal(2, game[StutterSetting.OptimizeRam]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[null]")]
    [InlineData("[{ \"What\": 99, \"From\": 0, \"To\": 1 }]")]
    [InlineData("[{ \"What\": \"Shad")]
    public void A_broken_file_of_old_values_is_named_and_kept(string text)
    {
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "stutter-undo.json");
        File.WriteAllText(file, text);
        Assert.Contains("stutter-undo.json", Changes().Undo());
        var said = Changes().Apply([To(StutterSetting.ViewDistance, 512, 384)]);
        Assert.Contains("stutter-undo.json", said);
        Assert.Contains("Nothing was changed", said);
        Assert.Equal(512, game[StutterSetting.ViewDistance]);
        Assert.Equal(text, File.ReadAllText(file));
    }

    [Theory]
    [InlineData(null, 10)]
    [InlineData("", 10)]
    [InlineData("10", 10)]
    [InlineData("45", 45)]
    [InlineData("120", 120)]
    [InlineData("9", null)]
    [InlineData("121", null)]
    [InlineData("-20", null)]
    [InlineData("1e1", null)]
    [InlineData("99999999999", null)]
    [InlineData("help", null)]
    public void It_looks_for_ten_minutes_or_longer(string? word, int? minutes) => Assert.Equal(minutes, StutterCommand.Minutes(word));

    /// <summary>A real client crashed when the SSAO was changed in the middle of a frame.</summary>
    [Fact]
    public void Settings_are_changed_between_two_frames_and_not_after_leaving()
    {
        void FrameEnds() => AccessTools.Method(typeof(StutterPatch), "AfterFrame").Invoke(null, null);
        int ran = 0;
        StutterPatch.BetweenFrames(() => ran++);
        Assert.Equal(0, ran);
        FrameEnds();
        FrameEnds();
        Assert.Equal(1, ran);
        StutterPatch.BetweenFrames(() => ran++);
        StutterPatch.ForgetBetweenFrames();
        FrameEnds();
        Assert.Equal(1, ran);
    }

    /// <summary>The patches are always there, also in the server's ticks, and then do nothing but look at this field.</summary>
    [Fact]
    public void Without_a_run_the_patches_do_nothing()
    {
        Assert.Null(StutterRun.Current);
        foreach (var name in new[] { "BeforeFrame", "BeforeNewFrame", "AfterNewFrame", "AfterFrame" }) AccessTools.Method(typeof(StutterPatch), name).Invoke(null, null);
        object[] state = [1L];
        AccessTools.Method(typeof(StutterPatch), "Before").Invoke(null, state);
        Assert.Equal(0L, state[0]);
        foreach (var name in new[] { "AfterTick", "AfterChunks", "AfterTasks", "AfterFlat", "AfterInput" })
            foreach (long since in new[] { 0L, 5L }) AccessTools.Method(typeof(StutterPatch), name).Invoke(null, [since]); // 5: the run has ended within the step
    }
}
