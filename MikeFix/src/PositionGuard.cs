using System;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;

namespace MikeFix;

/// <summary>
/// Seen once: from one moment to the next, the height of a swimming player was 80,595,563,004,065 blocks. The game then looks for blocks around the player in a loop over whole
/// numbers that ends at the largest one there is, so it never ends, and the window is frozen for good. Why the height jumped isn't known. This puts the player back where it
/// was at its last good moment, and logs what could lead to the cause. A position that isn't a number is left to the game, which says so and closes.
/// </summary>
internal static class PositionGuardPatch
{
    /// <summary>In blocks. No world is nearly as large, and whole numbers end at twice as much.</summary>
    internal const double Absurd = 1 << 30;
    const long LogEveryMs = 10_000;

    /// <summary>Weak, so that it doesn't keep a closed world in memory.</summary>
    static readonly ConditionalWeakTable<EntityPlayer, Last> lasts = [];

    sealed class Last
    {
        public bool Known;
        public double X, Y, Z;
        public int Dimension;
        public long At, LoggedAt = long.MinValue / 2;
    }

    public static void Apply(Harmony harmony)
    {
        // Before the other mods' own, so that they get a good position as well. The first one is where it froze: in between, other code may have moved the player.
        var guard = new HarmonyMethod(typeof(PositionGuardPatch), nameof(Guard)) { priority = Priority.First };
        harmony.Patch(AccessTools.Method(typeof(EntityPlayer), "canStandUp"), prefix: guard);
        harmony.Patch(AccessTools.Method(typeof(EntityPlayer), nameof(EntityPlayer.OnGameTick)), prefix: guard);
    }

    static bool IsAbsurd(double value) => Math.Abs(value) >= Absurd; // not true for what isn't a number, but for infinity

    internal static void Guard(EntityPlayer __instance)
    {
        if (!MF.Config.PreventAbsurdPositionFreeze) return;
        var pos = __instance.Pos;
        if (pos == null) return;
        if (!IsAbsurd(pos.X) && !IsAbsurd(pos.Y) && !IsAbsurd(pos.Z))
        {
            if (double.IsNaN(pos.X + pos.Y + pos.Z)) return;
            var good = lasts.GetOrCreateValue(__instance);
            (good.X, good.Y, good.Z, good.Dimension, good.At, good.Known) = (pos.X, pos.Y, pos.Z, pos.Dimension, Environment.TickCount64, true);
            return;
        }
        PutBack(__instance, pos, lasts.GetOrCreateValue(__instance));
    }

    static void PutBack(EntityPlayer player, EntityPos pos, Last last)
    {
        string was = $"{pos.X}/{pos.Y}/{pos.Z} in dimension {pos.Dimension}, motion {pos.Motion.X}/{pos.Motion.Y}/{pos.Motion.Z}";
        if (!last.Known)
        {
            // Just after joining. Nowhere else to go.
            var spawn = player.World?.DefaultSpawnPosition;
            if (spawn == null) return;
            (last.X, last.Y, last.Z, last.Dimension, last.At) = (spawn.X, spawn.Y, spawn.Z, spawn.Dimension, Environment.TickCount64);
        }
        pos.SetPos(last.X, last.Y, last.Z);
        pos.Dimension = last.Dimension;
        pos.Motion.Set(0, 0, 0);

        long now = Environment.TickCount64;
        if (now - last.LoggedAt < LogEveryMs) return;
        last.LoggedAt = now;
        string state;
        try { state = Describe(player); }
        catch (Exception e) { state = e.GetType().Name; } // the player may be in a state where some of this can't be read
        player.Api?.Logger?.Warning("[mikefix] The player was at an impossible place, which would have frozen the game for good: {0}. Put back to {1}/{2}/{3}, where it was {4} ms before. {5}",
            was, last.X, last.Y, last.Z, now - last.At, state);
    }

    static string Describe(EntityPlayer player)
    {
        var controls = player.Controls;
        string hands = $"{player.RightHandItemSlot?.Itemstack?.Collectible?.Code} and {player.LeftHandItemSlot?.Itemstack?.Collectible?.Code}";
        return $"Swimming {player.Swimming}, ground {player.OnGround}, climbing {controls.IsClimbing}, flying {controls.IsFlying}, gliding {controls.Gliding}, mounted on {player.MountedOn?.GetType().FullName ?? "nothing"}, "
            + $"walking speed {player.walkSpeed}, hands {hands}. Mods that change how the player moves: {string.Join(", ", Movers())}";
    }

    static string[] Movers() => [.. Harmony.GetAllPatchedMethods().ToList()
        .Where(m => m.DeclaringType is { } type && (typeof(EntityPlayer).IsAssignableFrom(type) || type == typeof(EntityPos) || type.Name.Contains("Physics") || type.Name.StartsWith("PModule") || type.Name.Contains("CollisionTester")))
        .SelectMany(m => Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>()).Where(o => !o.StartsWith("mikefix", StringComparison.OrdinalIgnoreCase)).Distinct()];
}
