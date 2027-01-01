using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class PositionGuardTests : IDisposable
{
    const double Seen = 80_595_563_004_065.64;
    readonly Harmony harmony = new("mikefix-tests-position");
    readonly bool before = MF.Config.PreventAbsurdPositionFreeze;

    public void Dispose()
    {
        harmony.UnpatchAll(harmony.Id);
        MF.Config.PreventAbsurdPositionFreeze = before;
    }

    static EntityPlayer Player(EntityPos? spawn = null)
    {
        var world = DispatchProxy.Create<IWorldAccessor, MotionGuardTests.Nothing>();
        var answers = (MotionGuardTests.Nothing)(object)world;
        answers.Blocks = DispatchProxy.Create<IBlockAccessor, MotionGuardTests.Nothing>();
        answers.Answers["get_DefaultSpawnPosition"] = spawn;
        return new EntityPlayer { World = world };
    }

    /// <summary>The game's own loop, with its real class. It asks for a block each time round, which is what ends this test.</summary>
    [Fact]
    public void The_game_never_ends_its_search_at_such_a_height()
    {
        var blocks = DispatchProxy.Create<IBlockAccessor, Counting>();
        var counting = (Counting)(object)blocks;
        Assert.Throws<TargetInvocationException>(() => AccessTools.Method(typeof(CollisionTester), "getCollidingBlock").Invoke(new CollisionTester(),
            [blocks, new Cuboidf(-0.3f, 0, -0.3f, 0.3f, 1.8f, 0.3f), new Vec3d(10, Seen, 10), 0, true, false]));
        Assert.True(counting.Asked > 1000);
    }

    public class Counting : DispatchProxy
    {
        public int Asked;
        static readonly Block air = new();
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (++Asked > 1000) throw new TimeoutException("it goes on and on");
            return air;
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(1, -1)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(1, double.PositiveInfinity)]
    [InlineData(1, double.NegativeInfinity)]
    public void The_player_is_put_back(int axis, double sign)
    {
        MF.Config.PreventAbsurdPositionFreeze = true;
        var player = Player();
        player.Pos.SetPos(511_000.5, 161.5, 512_000.5);
        player.Pos.Dimension = 2;
        PositionGuardPatch.Guard(player);
        double[] place = [511_001, 162, 512_001];
        place[axis] = sign * Seen;
        player.Pos.SetPos(place[0], place[1], place[2]);
        player.Pos.Dimension = 0;
        player.Pos.Motion.Set(0, 0.03, 0);
        PositionGuardPatch.Guard(player);
        Assert.Equal((511_000.5, 161.5, 512_000.5, 2), (player.Pos.X, player.Pos.Y, player.Pos.Z, player.Pos.Dimension));
        Assert.Equal(0, player.Pos.Motion.Length());
    }

    [Fact]
    public void Off_nothing_is_changed()
    {
        MF.Config.PreventAbsurdPositionFreeze = false;
        var player = Player();
        PositionGuardPatch.Guard(player);
        player.Pos.SetPos(1, Seen, 1);
        PositionGuardPatch.Guard(player);
        Assert.Equal(Seen, player.Pos.Y);
    }

    /// <summary>Far teleports, deep falls and flights far above the world are nobody's business here.</summary>
    [Theory]
    [InlineData(8_000_000, 200, 8_000_000)]
    [InlineData(500_000, 1_000_000, 500_000)]
    [InlineData(500_000, -50_000, 500_000)]
    public void Real_places_are_left_alone(double x, double y, double z)
    {
        MF.Config.PreventAbsurdPositionFreeze = true;
        var player = Player();
        player.Pos.SetPos(1, 2, 3);
        PositionGuardPatch.Guard(player);
        player.Pos.SetPos(x, y, z);
        PositionGuardPatch.Guard(player);
        Assert.Equal((x, y, z), (player.Pos.X, player.Pos.Y, player.Pos.Z));
    }

    [Fact]
    public void Not_a_number_stays_with_the_game()
    {
        MF.Config.PreventAbsurdPositionFreeze = true;
        var player = Player();
        player.Pos.SetPos(1, 2, 3);
        PositionGuardPatch.Guard(player);
        player.Pos.Y = double.NaN;
        PositionGuardPatch.Guard(player);
        Assert.True(double.IsNaN(player.Pos.Y));
        // and isn't what a later absurd place goes back to
        player.Pos.Y = Seen;
        PositionGuardPatch.Guard(player);
        Assert.Equal(2, player.Pos.Y);
    }

    [Fact]
    public void Just_after_joining_it_is_the_spawn()
    {
        MF.Config.PreventAbsurdPositionFreeze = true;
        var player = Player(new EntityPos(500, 120, 600));
        player.Pos.SetPos(1, Seen, 1);
        PositionGuardPatch.Guard(player);
        Assert.Equal((500.0, 120.0, 600.0), (player.Pos.X, player.Pos.Y, player.Pos.Z));
    }

    [Fact]
    public void It_comes_before_the_search_that_froze()
    {
        MF.Config.PreventAbsurdPositionFreeze = true;
        PositionGuardPatch.Apply(harmony);
        var player = Player();
        player.Pos.SetPos(10, 20, 30);
        PositionGuardPatch.Guard(player);
        player.Pos.Y = Seen;
        // The rest of it needs more of a player than there is here. What counts is that it ends.
        var ends = Task.Run(() => Record.Exception(() => AccessTools.Method(typeof(EntityPlayer), "canStandUp").Invoke(player, null)));
        Assert.True(ends.Wait(5000));
        Assert.Equal(20, player.Pos.Y);
    }
}
