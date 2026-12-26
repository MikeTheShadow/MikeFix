using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.GameContent;
using Xunit;

namespace MikeFix.Tests;

public class SlicedWorkTests
{
    static readonly TimeSpan NoTime = TimeSpan.Zero;
    static readonly TimeSpan Plenty = TimeSpan.FromSeconds(30);

    static void Finish(SlicedWork work)
    {
        for (int i = 0; i < 1000 && !work.Done; i++) work.Step(NoTime);
        Assert.True(work.Done);
    }

    [Fact]
    public void Work_stops_at_a_pause_once_its_time_is_up_and_goes_on_at_the_next_step()
    {
        var log = new List<string>();
        var work = new SlicedWork(() =>
        {
            log.Add("a");
            SlicedWork.Pause();
            log.Add("b");
            SlicedWork.Pause();
            log.Add("c");
        });

        work.Step(NoTime);
        Assert.Equal(["a"], log);
        Assert.False(work.Done);
        work.Step(NoTime);
        Assert.Equal(["a", "b"], log);
        work.Step(NoTime);
        Assert.Equal(["a", "b", "c"], log);
        Assert.True(work.Done);
        Assert.Null(work.Error);
    }

    [Fact]
    public void Work_runs_through_its_pauses_while_it_has_time()
    {
        int reached = 0;
        var work = new SlicedWork(() =>
        {
            for (; reached < 50; reached++) SlicedWork.Pause();
        });

        work.Step(Plenty);

        Assert.True(work.Done);
        Assert.Equal(50, reached);
    }

    [Fact]
    public void Work_never_runs_at_the_same_time_as_the_thread_that_steps_it()
    {
        int busy = 0, clashes = 0;
        void Alone()
        {
            if (Interlocked.Increment(ref busy) != 1) Interlocked.Increment(ref clashes);
            Thread.SpinWait(200);
            Interlocked.Decrement(ref busy);
        }
        var work = new SlicedWork(() =>
        {
            for (int i = 0; i < 200; i++)
            {
                Alone();
                SlicedWork.Pause();
            }
        });

        for (int i = 0; i < 1000 && !work.Done; i++)
        {
            work.Step(NoTime);
            Alone();
        }

        Assert.True(work.Done);
        Assert.Equal(0, clashes);
    }

    [Fact]
    public void Main_thread_jobs_run_on_the_stepping_thread_and_finish_before_the_work_goes_on()
    {
        int main = Environment.CurrentManagedThreadId, ranOn = 0, seen = 0, workThread = 0;
        var work = new SlicedWork(() =>
        {
            workThread = Environment.CurrentManagedThreadId;
            SlicedWork.OnMainThread(() => ranOn = Environment.CurrentManagedThreadId);
            seen = ranOn;
        });

        Finish(work);

        Assert.NotEqual(main, workThread);
        Assert.Equal(main, ranOn);
        Assert.Equal(main, seen);
    }

    static int deletedOn;
    static bool Delete() { deletedOn = Environment.CurrentManagedThreadId; return false; }

    /// <summary>A mod may do that in its part of a handbook page. Only the main thread can talk to the graphics card.</summary>
    [Fact]
    public void Meshes_and_textures_are_left_to_the_main_thread()
    {
        var platform = (Vintagestory.Client.NoObf.ClientPlatformWindows)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Vintagestory.Client.NoObf.ClientPlatformWindows));
        HarmonyLib.Harmony ours = new("mikefix-tests-uploads"), game = new("mikefix-tests-graphics");
        try
        {
            LazyPages.ApplyUploads(ours);
            foreach (var name in new[] { "DeleteMesh", "GLDeleteTexture", "UpdateMesh" })
                game.Patch(HarmonyLib.AccessTools.Method(platform.GetType(), name), prefix: new(typeof(SlicedWorkTests), nameof(Delete)) { priority = HarmonyLib.Priority.Last });
            foreach (Action delete in new Action[] { () => platform.DeleteMesh(null), () => platform.GLDeleteTexture(1) })
            {
                deletedOn = 0;
                var work = new SlicedWork(delete);
                Finish(work);
                Assert.Null(work.Error);
                Assert.Equal(Environment.CurrentManagedThreadId, deletedOn);
            }
            // Rare enough to build the whole page at once instead.
            deletedOn = 0;
            var update = new SlicedWork(() => platform.UpdateMesh(null, null));
            Finish(update);
            Assert.IsType<InvalidOperationException>(update.Error);
            Assert.Equal(0, deletedOn);
            platform.UpdateMesh(null, null); // the game itself still can
            Assert.Equal(Environment.CurrentManagedThreadId, deletedOn);
        }
        finally
        {
            ours.UnpatchAll(ours.Id);
            game.UnpatchAll(game.Id);
        }
    }

    [Fact]
    public void A_failing_main_thread_job_fails_inside_the_work()
    {
        string? caught = null;
        var work = new SlicedWork(() =>
        {
            try { SlicedWork.OnMainThread(() => throw new InvalidOperationException("no texture")); }
            catch (InvalidOperationException e) { caught = e.Message; }
        });

        Finish(work);

        Assert.Equal("no texture", caught);
        Assert.Null(work.Error);
    }

    [Fact]
    public void An_error_in_the_work_is_reported_and_not_thrown_at_the_game()
    {
        var work = new SlicedWork(() => throw new InvalidOperationException("broken mod"));

        Finish(work);

        Assert.Equal("broken mod", work.Error?.Message);
    }

    [Fact]
    public void Cancelling_ends_the_work_at_its_pause_and_runs_its_cleanup()
    {
        bool cleanedUp = false, wentOn = false;
        var work = new SlicedWork(() =>
        {
            try
            {
                SlicedWork.Pause();
                wentOn = true;
            }
            finally { cleanedUp = true; }
        });
        work.Step(NoTime);

        work.Cancel();

        Assert.True(work.Done);
        Assert.True(cleanedUp);
        Assert.False(wentOn);
        Assert.Null(work.Error);
    }

    [Fact]
    public void Cancelling_work_that_swallows_every_error_still_ends_it()
    {
        int rounds = 0;
        var work = new SlicedWork(() =>
        {
            for (; rounds < 20; rounds++)
            {
                try { SlicedWork.Pause(); }
                catch (Exception) { }
            }
        });
        work.Step(NoTime);

        work.Cancel();

        Assert.True(work.Done);
    }

    [Fact]
    public void Outside_sliced_work_pausing_does_nothing_and_main_thread_jobs_run_directly()
    {
        bool ran = false;

        SlicedWork.Pause();
        SlicedWork.OnMainThread(() => ran = true);

        Assert.True(ran);
        Assert.False(SlicedWork.Inside);
    }
}

public class LazyDescriptionTests
{
    class Described : Item
    {
        public int Asked;
        public bool Broken;
        public override string GetHeldItemName(ItemStack stack) => "Copper Ingot";
        public override void GetHeldItemInfo(ItemSlot slot, StringBuilder text, IWorldAccessor world, bool debug)
        {
            Asked++;
            if (Broken) throw new InvalidOperationException("broken mod");
            text.Append("Melts at 1084 \u00b0C, Schm\u00fcckt");
        }
    }

    static readonly ICoreClientAPI api = DispatchProxy.Create<ICoreClientAPI, HandbookMatchingTests.FakeApi>();

    static LazyDescriptionTests() => LazyDescriptions.Apply(new HarmonyLib.Harmony("mikefix-tests-descriptions"));

    static GuiHandbookItemStackPage Page(Described item) => new(api, new ItemStack(item));

    [Fact]
    public void A_page_made_while_the_list_loads_has_its_name_and_gets_the_same_text_later()
    {
        var item = new Described { Code = "game:ingot-copper" };
        var usual = Page(item);
        item.Asked = 0;

        var waiting = LazyDescriptions.Begin();
        var page = Page(item);
        LazyDescriptions.End();

        Assert.Equal(0, item.Asked);
        Assert.Equal(usual.TextCacheTitle, page.TextCacheTitle);
        Assert.Contains("Copper", page.GetPageText().Text);

        LazyDescriptions.Fill(waiting, api, () => false);
        Assert.Equal(usual.TextCacheAll, page.TextCacheAll);
        Assert.Contains("1084", page.TextCacheAll);
    }

    [Fact]
    public void Pages_made_at_any_other_time_are_described_right_away()
    {
        var item = new Described { Code = "game:ingot-copper" };

        Assert.Contains("1084", Page(item).TextCacheAll);
    }

    [Fact]
    public void Text_another_mod_added_to_a_page_is_kept()
    {
        var waiting = LazyDescriptions.Begin();
        var page = Page(new Described { Code = "game:ingot-copper" });
        LazyDescriptions.End();
        page.TextCacheAll += " extra words";

        LazyDescriptions.Fill(waiting, api, () => false);

        Assert.Contains("1084", page.TextCacheAll);
        Assert.EndsWith(" extra words", page.TextCacheAll);
    }

    [Fact]
    public void One_broken_description_does_not_stop_the_others()
    {
        var waiting = LazyDescriptions.Begin();
        var broken = Page(new Described { Code = "game:broken", Broken = true });
        var fine = Page(new Described { Code = "game:fine" });
        LazyDescriptions.End();

        LazyDescriptions.Fill(waiting, api, () => false);

        Assert.Contains("Copper", broken.TextCacheAll);
        Assert.Contains("1084", fine.TextCacheAll);
    }

    [Fact]
    public void Filling_in_stops_when_the_world_closes()
    {
        var item = new Described { Code = "game:ingot-copper" };
        var waiting = LazyDescriptions.Begin();
        Page(item);
        Page(item);
        LazyDescriptions.End();

        LazyDescriptions.Fill(waiting, api, () => item.Asked >= 1);

        Assert.Equal(1, item.Asked);
    }
}
