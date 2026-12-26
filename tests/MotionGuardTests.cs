using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class MotionGuardTests
{
    /// <summary>Answers everything with nothing, which is enough to get to the game's check.</summary>
    public class Nothing : DispatchProxy
    {
        public IBlockAccessor? Blocks;
        public Dictionary<string, object?> Answers = [];
        public List<string> Chat = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "ShowChatMessage") Chat.Add((string)args![0]!);
            if (Answers.TryGetValue(method.Name, out var answer)) return answer;
            if (method.Name == "get_BlockAccessor") return Blocks;
            return method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
        }
    }

    static EntityPlayer Player()
    {
        var world = DispatchProxy.Create<IWorldAccessor, Nothing>();
        ((Nothing)(object)world).Blocks = DispatchProxy.Create<IBlockAccessor, Nothing>();
        return new EntityPlayer { World = world };
    }

    static T Fake<T>(params (string Property, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, Nothing>();
        foreach (var (property, value) in answers) ((Nothing)(object)fake).Answers["get_" + property] = value;
        return fake;
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public void Only_the_player_it_happened_to_is_told_and_only_once(bool self, int messages)
    {
        var harmony = new Harmony("mikefix-tests-motion");
        try
        {
            MotionGuardPatch.Apply(harmony);
            var player = Player();
            var me = (ClientPlayer)RuntimeHelpers.GetUninitializedObject(typeof(ClientPlayer));
            var data = RuntimeHelpers.GetUninitializedObject(typeof(ClientWorldPlayerData));
            AccessTools.Field(typeof(ClientWorldPlayerData), "entityplayer").SetValue(data, self ? player : Player());
            AccessTools.Field(typeof(ClientPlayer), "worlddata").SetValue(me, data);
            var api = Fake<ICoreClientAPI>(("World", Fake<IClientWorldAccessor>(("Player", me))));
            player.Api = api;
            for (int i = 0; i < 3; i++)
            {
                var pos = new EntityPos(10, 20, 30);
                pos.Motion.Set(double.NaN, 0, 0);
                Assert.False(IsTheCrash(RunGameCheck(player, pos)));
            }
            var chat = ((Nothing)(object)api).Chat;
            Assert.Equal(messages, chat.Count);
            Assert.All(chat, m => Assert.Contains("client-main.log to @MikeTheShadow on Discord", m));
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    static ServerWorldPlayerData Data(string uid)
    {
        var data = new ServerWorldPlayerData();
        AccessTools.Field(typeof(ServerWorldPlayerData), "PlayerUID").SetValue(data, uid);
        return data;
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    public void Only_the_host_is_told_where_the_log_is(bool dedicated, bool isHost, bool told)
    {
        var client = (ConnectedClient)RuntimeHelpers.GetUninitializedObject(typeof(ConnectedClient));
        client.IsSinglePlayerClient = isHost;
        client.WorldData = Data("someone");
        var console = (ServerConsoleClient)RuntimeHelpers.GetUninitializedObject(typeof(ServerConsoleClient));
        console.WorldData = Data("console");
        var server = (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain));
        server.Clients = new() { [1] = client };
        AccessTools.Field(typeof(ServerMain), "ServerConsoleClient").SetValue(server, console);
        var api = Fake<ICoreServerAPI>(("Server", Fake<IServerAPI>(("IsDedicated", dedicated))), ("World", server));
        Assert.Equal(told, MotionGuardPatch.HasTheLog(api, "someone"));
        Assert.False(MotionGuardPatch.HasTheLog(api, "someone else"));
    }

    static Exception? RunGameCheck(EntityPlayer player, EntityPos pos)
    {
        var physics = new EntityBehaviorPlayerPhysics(player);
        typeof(Entity).GetProperty("Properties")!.SetValue(player, new EntityProperties());
        return Record.Exception(() => physics.ApplyTests(pos, player.Controls, 1 / 60f, false));
    }

    static bool IsTheCrash(Exception? e) => e is ArgumentException && e.Message.Contains("contained NaN");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_game_only_crashes_without_the_guard(bool guard)
    {
        var harmony = new Harmony("mikefix-tests-motion");
        bool before = MF.Config.PreventInvalidMotionCrash;
        try
        {
            MotionGuardPatch.Apply(harmony);
            MF.Config.PreventInvalidMotionCrash = guard;
            var pos = new EntityPos(10, 20, 30);
            pos.Motion.Set(double.NaN, 0.1, 0.2);

            Assert.Equal(!guard, IsTheCrash(RunGameCheck(Player(), pos)));
            Assert.Equal(guard, MotionGuardPatch.IsValid(pos.Motion));
            Assert.Equal((10d, 20d, 30d), (pos.X, pos.Y, pos.Z));
        }
        finally
        {
            MF.Config.PreventInvalidMotionCrash = before;
            harmony.UnpatchAll(harmony.Id);
        }
    }

    [Fact]
    public void Valid_motion_is_left_alone_and_a_broken_position_is_left_to_the_game()
    {
        var harmony = new Harmony("mikefix-tests-motion");
        try
        {
            MotionGuardPatch.Apply(harmony);
            var pos = new EntityPos(double.NaN, 20, 30);
            pos.Motion.Set(0.3, 0.1, 0.2);
            Assert.True(IsTheCrash(RunGameCheck(Player(), pos)));
            Assert.Equal((0.3, 0.1, 0.2), (pos.Motion.X, pos.Motion.Y, pos.Motion.Z));
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    [Fact]
    public void Values_that_would_break_it_again_are_repaired()
    {
        var player = Player();
        var pos = new EntityPos(10, 20, 30) { Yaw = float.NaN, Pitch = 3 };
        pos.Motion.Set(double.NaN, double.NaN, double.NaN);
        player.Controls.WalkVector.Set(double.NaN, 0, 1);
        player.Controls.GlideSpeed = double.NaN;
        player.WatchedAttributes.SetDouble("kbdirX", double.NaN);
        player.WatchedAttributes.SetDouble("kbdirY", 0.5);
        var ground = new PModuleOnGround();
        AccessTools.Field(typeof(PModuleOnGround), "motionDeltaX").SetValue(ground, double.NaN);

        var repaired = MotionGuardPatch.Repair(player, pos, player.Controls, [new PModuleGravity(), ground]);

        Assert.Equal(["motion", "walk direction", "glide speed", "ground speed", "knockback X", "yaw"], repaired);
        Assert.Equal(0d, AccessTools.Field(typeof(PModuleOnGround), "motionDeltaX").GetValue(ground));
        Assert.Equal(0.5, player.WatchedAttributes.GetDouble("kbdirY"));
        Assert.Equal(3, pos.Pitch);
        Assert.Empty(MotionGuardPatch.Repair(player, pos, player.Controls, [ground]));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Only_the_broken_part_of_the_walking_speed_goes(float bad)
    {
        var player = Player();
        player.Stats.Set("walkspeed", "carryon:Hands", bad);
        player.Stats.Set("walkspeed", "wearablemod", -0.25f, true);
        player.walkSpeed = player.Stats.GetBlended("walkspeed");
        Assert.False(float.IsFinite(player.walkSpeed));

        MotionGuardPatch.RepairWalkSpeed(player);

        Assert.Equal(0.75f, player.walkSpeed);
        Assert.Equal(0.75f, player.Stats.GetBlended("walkspeed"));
        Assert.Equal(["base", "wearablemod"], player.Stats["walkspeed"].ValuesByKey.Select(s => s.Key).Order());
    }

    [Fact]
    public void A_broken_base_speed_becomes_normal_speed()
    {
        var player = Player();
        player.Stats.Set("walkspeed", "base", float.NaN, true);
        MotionGuardPatch.RepairWalkSpeed(player);
        Assert.Equal(1f, player.walkSpeed);
    }

    [Fact]
    public void Every_patch_finds_the_code_it_changes()
    {
        var harmony = new Harmony("mikefix-tests-motion");
        try
        {
            MotionGuardPatch.Apply(harmony);
            Assert.Equal(3, harmony.GetPatchedMethods().Count());
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
}
