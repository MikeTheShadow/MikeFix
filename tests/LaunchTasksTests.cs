using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class LaunchTasksTests
{
    static ClientMain Game()
    {
        ScreenManager.FrameProfiler ??= new FrameProfilerUtil(_ => { });
        var game = (ClientMain)RuntimeHelpers.GetUninitializedObject(typeof(ClientMain));
        game.GameLaunchTasks = new Queue<ClientTask>();
        game.MainThreadTasks = new Queue<ClientTask>();
        game.MainThreadTasksLock = new object();
        AccessTools.Field(typeof(ClientMain), "reversedQueue").SetValue(game, new Queue<ClientTask>());
        return game;
    }

    static void Patched(bool on, Action test)
    {
        Harmony ours = new("mikefix-tests-launch-tasks");
        var before = MF.Config;
        MF.Config = new MikeFixConfig { SpeedUpLaunchTasks = on };
        try
        {
            LaunchTasksPatch.Apply(ours);
            test();
        }
        finally
        {
            ours.UnpatchAll(ours.Id);
            MF.Config = before;
        }
    }

    /// <summary>While the client waits for the blocks, that step puts itself back each time, and other threads add what they have finished.</summary>
    [Fact]
    public void Steps_added_by_other_threads_while_the_client_waits_all_run_once_and_in_order() => Patched(true, () =>
    {
        const int Rounds = 150, Threads = 2, Each = 200;
        for (int round = 0; round < Rounds; round++)
        {
            var game = Game();
            var ran = Enumerable.Range(0, Threads).Select(_ => new List<int>()).ToArray();
            int busy = Threads;
            void Wait()
            {
                if (Volatile.Read(ref busy) > 0) game.EnqueueGameLaunchTask(Wait, "BlockTesselation");
            }
            game.EnqueueGameLaunchTask(Wait, "blockTesselation");
            Exception? failed = null;
            var others = Enumerable.Range(0, Threads).Select(t => new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < Each; i++)
                    {
                        int number = i;
                        game.EnqueueGameLaunchTask(() => ran[t].Add(number), "blockInventoryTesselation");
                        Thread.SpinWait(50);
                    }
                }
                catch (Exception e) { failed = e; }
                Interlocked.Decrement(ref busy);
            })).ToArray();
            foreach (var other in others) other.Start();
            while (Volatile.Read(ref busy) > 0) game.ExecuteMainThreadTasks(0);
            foreach (var other in others) other.Join();
            for (int frame = 0; frame < Threads * Each + 5; frame++) game.ExecuteMainThreadTasks(0);
            Assert.Null(failed);
            Assert.All(ran, its => Assert.Equal(Enumerable.Range(0, Each), its));
        }
    });

    [Fact]
    public void A_step_that_only_waits_is_not_repeated_until_the_time_is_up() => Patched(true, () =>
    {
        var game = Game();
        int waited = 0, others = 0;
        void Wait()
        {
            waited++;
            game.EnqueueGameLaunchTask(Wait, "BlockTesselation");
        }
        game.EnqueueGameLaunchTask(Wait, "BlockTesselation");
        for (int i = 1; i <= 5; i++)
        {
            int number = i; // each step is one of its own, as in the game
            game.EnqueueGameLaunchTask(() => others += number, "other");
        }
        game.ExecuteMainThreadTasks(0);
        Assert.Equal(1 + 2 + 3 + 4 + 5, others);
        Assert.InRange(waited, 1, 3);
    });

    [Theory]
    [InlineData(true, 10)]
    [InlineData(false, 1)]
    public void Short_steps_run_in_one_frame_only_with_the_setting_on(bool on, int expected) => Patched(on, () =>
    {
        var game = Game();
        int ran = 0;
        for (int i = 0; i < 10; i++)
        {
            int number = i;
            game.EnqueueGameLaunchTask(() => ran = number + 1, "short");
        }
        game.ExecuteMainThreadTasks(0);
        Assert.Equal(expected, ran);
    });

    /// <summary>A missing mod, for example: the game closes the world in a step and shows the reason. Whatever still waits would find a closed world.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void After_a_step_that_closes_the_world_nothing_else_runs(bool on) => Patched(on, () =>
    {
        foreach (bool stepsLeft in new[] { true, false })
        {
            var game = Game();
            int after = 0;
            game.EnqueueGameLaunchTask(() => game.disposed = true, "closes");
            if (stepsLeft) game.EnqueueGameLaunchTask(() => after++, "step");
            game.MainThreadTasks.Enqueue(new ClientTask { Action = () => after++, Code = "packet" });
            game.ExecuteMainThreadTasks(0);
            Assert.True(game.disposed);
            Assert.Equal(0, after);
        }
    });
}
