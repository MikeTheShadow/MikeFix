using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// The game shuts down with "Given pos contained NaN" when a player's motion is not a number. This stops the
/// player for a moment instead, repairs the values that would make it happen again right away, and logs all it
/// can about where the bad number came from. A broken position is left to the game: there is nothing to go back to.
/// </summary>
internal static class MotionGuardPatch
{
    const long LogEveryMs = 10_000;

    static readonly AccessTools.FieldRef<EntityBehaviorControlledPhysics, List<PModule>> modulesOf = AccessTools.FieldRefAccess<EntityBehaviorControlledPhysics, List<PModule>>("physicsModules");
    static readonly AccessTools.FieldRef<EntityBehaviorControlledPhysics, List<PModule>> customModulesOf = AccessTools.FieldRefAccess<EntityBehaviorControlledPhysics, List<PModule>>("customModules");
    static readonly AccessTools.FieldRef<PModuleOnGround, double> groundX = AccessTools.FieldRefAccess<PModuleOnGround, double>("motionDeltaX");
    static readonly AccessTools.FieldRef<PModuleOnGround, double> groundZ = AccessTools.FieldRefAccess<PModuleOnGround, double>("motionDeltaZ");

    /// <summary>What was reported about a player in this world. Weak, so that it doesn't keep a closed world in memory.</summary>
    static readonly ConditionalWeakTable<EntityPlayer, Reports> reports = [];

    sealed class Reports
    {
        public long? LoggedAt;
        public int Unlogged;
        public bool Told;
    }

    public static void Apply(Harmony harmony)
    {
        var physics = typeof(EntityBehaviorControlledPhysics);
        harmony.Patch(AccessTools.Method(physics, nameof(EntityBehaviorControlledPhysics.MotionAndCollision)), prefix: Own(nameof(BeforeStep)));
        harmony.Patch(AccessTools.Method(physics, nameof(EntityBehaviorControlledPhysics.ApplyTests)), prefix: Own(nameof(BeforeTests)));
        harmony.Patch(AccessTools.Method(typeof(EntityPlayer), nameof(EntityPlayer.OnGameTick)), postfix: Own(nameof(AfterPlayerTick)));
    }

    // Before other mods' prefixes, so that they get valid numbers too.
    static HarmonyMethod Own(string name) => new(typeof(MotionGuardPatch), name) { priority = Priority.First };

    static void BeforeStep(EntityBehaviorControlledPhysics __instance, EntityPos pos, EntityControls controls) =>
        Check(__instance, pos, controls, "already before the movement step, so from something outside it: being pushed, or another mod");

    static void BeforeTests(EntityBehaviorControlledPhysics __instance, EntityPos pos, EntityControls controls, bool remote)
    {
        if (!remote) Check(__instance, pos, controls, "within the movement step");
    }

    static void Check(EntityBehaviorControlledPhysics physics, EntityPos pos, EntityControls controls, string where)
    {
        if (IsValid(pos.Motion) || physics.Entity is not EntityPlayer player || !MF.Config.PreventInvalidMotionCrash) return;
        // Described first: the repair removes the evidence.
        string state = Describe(player, pos, controls, customModulesOf(physics));
        var repaired = Repair(player, pos, controls, modulesOf(physics));
        Log(player, "The motion of the player was not a number, which would have crashed the game. It arose {0}. Reset: {1}. {2}", where, string.Join(", ", repaired), state);
    }

    /// <summary>Works out the walking speed anew every tick, on both sides, so a bad part of it has to go.</summary>
    static void AfterPlayerTick(EntityPlayer __instance)
    {
        if (float.IsFinite(__instance.walkSpeed) || !MF.Config.PreventInvalidMotionCrash) return;
        string parts = SpeedParts(__instance);
        RepairWalkSpeed(__instance);
        Log(__instance, "The walking speed of the player was not a number, which would have crashed the game. Reset it. Its parts were: {0}", parts);
    }

    public static bool IsValid(Vec3d v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    /// <summary>Resets the motion and every value that would break it again. Returns the names of what was broken.</summary>
    public static List<string> Repair(EntityPlayer player, EntityPos pos, EntityControls controls, IEnumerable<PModule> modules)
    {
        var broken = new List<string>();
        void Vector(string name, Vec3d v)
        {
            if (IsValid(v)) return;
            v.Set(0, 0, 0);
            broken.Add(name);
        }

        Vector("motion", pos.Motion);
        Vector("walk direction", controls.WalkVector);
        Vector("fly direction", controls.FlyVector);
        if (!double.IsFinite(controls.GlideSpeed))
        {
            controls.GlideSpeed = 0;
            broken.Add("glide speed");
        }
        if (!float.IsFinite(player.walkSpeed))
        {
            RepairWalkSpeed(player);
            broken.Add("walking speed");
        }
        foreach (var ground in modules.OfType<PModuleOnGround>())
        {
            if (double.IsFinite(groundX(ground)) && double.IsFinite(groundZ(ground))) continue;
            groundX(ground) = groundZ(ground) = 0;
            broken.Add("ground speed");
        }
        foreach (string axis in new[] { "kbdirX", "kbdirY", "kbdirZ" })
        {
            if (double.IsFinite(player.WatchedAttributes.GetDouble(axis))) continue;
            player.WatchedAttributes.SetDouble(axis, 0);
            broken.Add("knockback " + axis[^1]);
        }
        // Looking level is a pitch of pi.
        if (!float.IsFinite(pos.Yaw)) { pos.Yaw = 0; broken.Add("yaw"); }
        if (!float.IsFinite(pos.Pitch)) { pos.Pitch = GameMath.PI; broken.Add("pitch"); }
        if (player.Api is ICoreClientAPI { Input: { } input })
        {
            if (!float.IsFinite(input.MouseYaw)) { input.MouseYaw = 0; broken.Add("mouse yaw"); }
            if (!float.IsFinite(input.MousePitch)) { input.MousePitch = GameMath.PI; broken.Add("mouse pitch"); }
        }
        return broken;
    }

    public static void RepairWalkSpeed(EntityPlayer player)
    {
        foreach (var (category, stats) in player.Stats)
        {
            if (category != "walkspeed") continue;
            var bad = stats.ValuesByKey.Where(s => !float.IsFinite(s.Value.Value) || !float.IsFinite(s.Value.Weight)).Select(s => (s.Key, s.Value.Persistent)).ToArray();
            foreach (var (code, persistent) in bad)
            {
                player.Stats.Remove(category, code);
                if (code == "base") player.Stats.Set(category, code, 1, persistent);
            }
            break;
        }
        float speed = player.Stats.GetBlended("walkspeed");
        player.walkSpeed = float.IsFinite(speed) ? speed : 1;
    }

    static string SpeedParts(EntityPlayer player)
    {
        foreach (var (category, stats) in player.Stats)
        {
            if (category == "walkspeed") return string.Join(", ", stats.ValuesByKey.Select(s => $"{s.Key}={s.Value.Value}*{s.Value.Weight}"));
        }
        return "none";
    }

    static string Describe(EntityPlayer player, EntityPos pos, EntityControls controls, IEnumerable<PModule> custom)
    {
        var text = new StringBuilder();
        // Each part on its own: the player may be in a state where some of this can't be read.
        void Add(string name, Func<object?> value)
        {
            object? found;
            try { found = value(); }
            catch (Exception e) { found = e.GetType().Name; }
            text.Append(name).Append(": ").Append(found ?? "-").Append("; ");
        }

        var attributes = player.WatchedAttributes;
        Add("Motion", () => $"{pos.Motion.X}/{pos.Motion.Y}/{pos.Motion.Z}");
        Add("position", () => $"{pos.X}/{pos.Y}/{pos.Z}, yaw {pos.Yaw}, pitch {pos.Pitch}");
        Add("walk direction", () => $"{controls.WalkVector.X}/{controls.WalkVector.Z}");
        Add("walking speed", () => $"{player.walkSpeed} ({SpeedParts(player)}), multiplier {controls.MovespeedMultiplier}");
        Add("knockback", () => $"{attributes.GetDouble("kbdirX")}/{attributes.GetDouble("kbdirY")}/{attributes.GetDouble("kbdirZ")}, hurt {attributes.GetInt("onHurtCounter")} times");
        Add("state", () => $"ground {player.OnGround}, swimming {player.Swimming}, climbing {controls.IsClimbing}, flying {controls.IsFlying}, gliding {controls.Gliding} at {controls.GlideSpeed}, sneaking {controls.Sneak}, sprinting {controls.Sprint}, alive {player.Alive}");
        Add("mode", () => player.Player?.WorldData.CurrentGameMode);
        Add("hands", () => $"{player.RightHandItemSlot?.Itemstack?.Collectible?.Code} and {player.LeftHandItemSlot?.Itemstack?.Collectible?.Code}");
        Add("Carry On", () => attributes["carryon:Carried"]?.ToJsonToken());
        Add("standing on", () => Block(player, pos, -0.05));
        Add("standing in", () => Block(player, pos, 0.01));
        Add("movement added by mods", () => string.Join(", ", custom.Select(m => m.GetType().FullName)));
        return text.ToString();
    }

    static string Block(EntityPlayer player, EntityPos pos, double above)
    {
        var block = player.World.BlockAccessor.GetBlockRaw((int)pos.X, (int)(pos.InternalY + above), (int)pos.Z);
        return $"{block.Code} (walking {block.WalkSpeedMultiplier}, drag {block.DragMultiplier})";
    }

    /// <summary>If something breaks the motion again every tick, the log and the chat must not fill up with it.</summary>
    static void Log(EntityPlayer player, string message, params object[] args)
    {
        var told = reports.GetOrCreateValue(player);
        long now = Environment.TickCount64;
        if (now - told.LoggedAt < LogEveryMs)
        {
            told.Unlogged++;
            return;
        }
        told.LoggedAt = now;
        var log = player.Api?.Logger;
        log?.Warning("[mikefix] " + message, args);
        if (told.Unlogged > 0) log?.Warning("[mikefix] This also happened {0} times since the last such message", told.Unlogged);
        told.Unlogged = 0;
        if (told.Told) return;
        told.Told = true;
        Tell(player);
    }

    /// <summary>Asks the player it happened to for the log it was written to, once per world session.</summary>
    static void Tell(EntityPlayer player)
    {
        if (player.Api is ICoreClientAPI client)
        {
            if (ReferenceEquals(client.World?.Player?.Entity, player)) client.ShowChatMessage(Request("client-main.log"));
        }
        else if (player.Api is ICoreServerAPI server && player.Player is IServerPlayer host && HasTheLog(server, host.PlayerUID))
        {
            host.SendMessage(GlobalConstants.GeneralChatGroup, Request("server-main.log"), EnumChatType.Notification);
        }
    }

    /// <summary>
    /// Only the player on whose computer the server runs. On a dedicated server that is nobody, and someone who joined over
    /// LAN mustn't be told the folders of the host's computer.
    /// </summary>
    internal static bool HasTheLog(ICoreServerAPI api, string playerUid) =>
        !api.Server.IsDedicated && ((ICoreAPI)api).World is ServerMain server && server.GetClientByUID(playerUid)?.IsSinglePlayerClient == true;

    // The game moves its logs away at the next start.
    static string Request(string file) =>
        $"[MikeFix] Just prevented a crash. To help find the cause, please send the file {file} to @MikeTheShadow on Discord before you start the game again. It is in this folder: {GamePaths.Logs}";
}
