using System;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Vintagestory.API.Datastructures;
using Vintagestory.Server;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class RegionSavingTests : IDisposable
{
    readonly Harmony harmony = new("mikefix-tests-regions");
    readonly MikeFixConfig before = MF.Config;

    public RegionSavingTests() => MF.Config = new MikeFixConfig();

    public void Dispose() { harmony.UnpatchAll(harmony.Id); MF.Config = before; }

    sealed class OfAMod : IntDataMap2D;

    [Fact]
    public void Regions_are_packed_as_the_game_packs_them()
    {
        var random = new Random(1);
        var regions = Enumerable.Range(0, 60).Select(i =>
        {
            var region = ServerMapRegion.CreateNew();
            foreach (var name in new[] { "copper", "tin", "iron" }) region.OreMaps[name] = new IntDataMap2D { Size = 20, Data = Enumerable.Range(0, 400).Select(_ => random.Next(i + 1)).ToArray() };
            region.SetModdata("weatherState", BitConverter.GetBytes(i));
            return region;
        }).ToArray();
        var game = regions.Select(r => r.ToBytes()).ToArray();
        foreach (var r in regions) r.DirtyForSaving = true;
        Assert.Equal(game, RegionSavingPatch.Pack(regions));
        Assert.All(regions, r => Assert.False(r.DirtyForSaving));
        Assert.Empty(RegionSavingPatch.Pack([])!);
        Assert.Single(RegionSavingPatch.Pack([regions[0]])!);

        // One that can't be packed: the game gets them all back, to do it itself.
        foreach (var r in regions) r.DirtyForSaving = true;
        regions[30].OreMaps["odd"] = new OfAMod();
        Assert.ThrowsAny<Exception>(() => regions[30].ToBytes());
        Assert.Null(RegionSavingPatch.Pack(regions));
        Assert.All(regions, r => Assert.True(r.DirtyForSaving));
    }

    /// <summary>Otherwise an older one would be loaded in place of it, and the next save would even put that one over it.</summary>
    [Fact]
    public void Unloaded_regions_are_saved_first_and_loaded_ones_over_them()
    {
        using var files = new SmallWorldFiles();
        using var database = new Vintagestory.Common.GameDatabase(new SmallWorldLayoutTests.NoLog());
        Assert.True(database.OpenConnection(files.At("plain"), 2, true, false));
        static Vintagestory.Common.Database.DbChunk At(int x, byte[] data) => new(new Vintagestory.Common.Database.ChunkPos(x, 0, 7, 0), data);
        database.SetStageMapRegions([At(1, [1]), At(2, [2])]);
        RegionSavingPatch.Write(database, [At(1, [3])]);
        Assert.Null(database.GetStageMapRegion(1, 7));
        Assert.Null(database.GetStageMapRegion(2, 7));
        Assert.Equal([3], database.GetMapRegion(1, 7));
        Assert.Equal([2], database.GetMapRegion(2, 7));
    }

    [Fact]
    public void The_pause_is_noticed_sooner_but_never_given_up_sooner()
    {
        PauseSoonerPatch.Apply(harmony); // fails if the game's code isn't as expected
        AccessTools.Method(typeof(PauseSoonerPatch), "Begin").Invoke(null, null);
        var clock = Stopwatch.StartNew(); int counted = 0, first = 0;
        while (counted < 200) { int n = PauseSoonerPatch.Wait(); if (first == 0) first = n; counted += n; }
        Assert.InRange(first, 1, 9);
        Assert.True(clock.Elapsed.TotalMilliseconds >= counted, $"{clock.Elapsed.TotalMilliseconds} ms, counted {counted}");
        // On Windows a sleep can be over in half a millisecond, or take sixteen. The game counts ten for each.
        AccessTools.Method(typeof(PauseSoonerPatch), "Begin").Invoke(null, null);
        Assert.Equal(20, Enumerable.Range(0, 40).Sum(_ => PauseSoonerPatch.Count(0.5)));
        Assert.Equal(20, PauseSoonerPatch.Count(16) + PauseSoonerPatch.Count(3000));
        MF.Config = new MikeFixConfig { NoticePauseSooner = false };
        AccessTools.Method(typeof(PauseSoonerPatch), "Begin").Invoke(null, null);
        Assert.Equal(10, PauseSoonerPatch.Wait());
    }
}
