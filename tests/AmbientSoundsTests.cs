using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using MikeFix;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Xunit;

namespace MikeFix.Tests;

/// <summary>The sounds of blocks nearby are found on another thread, but used to be decoded on the main one.</summary>
[Collection("config")]
public class AmbientSoundsTests : IDisposable
{
    static readonly List<string> decoded = [];
    static bool fail;

    readonly Harmony test = new("test.ambient-sounds");
    readonly bool before = MF.Config.DecodeAmbientSoundsEarly;
    readonly Dictionary<AssetLocation, AudioData> sounds = [];

    public AmbientSoundsTests()
    {
        decoded.Clear();
        fail = false;
        MF.Config.DecodeAmbientSoundsEarly = true;
        test.Patch(AccessTools.Method(typeof(AudioMetaData), "DoLoad"), prefix: new HarmonyMethod(typeof(AmbientSoundsTests), nameof(Instead)));
    }

    public void Dispose()
    {
        test.UnpatchAll(test.Id);
        MF.Config.DecodeAmbientSoundsEarly = before;
    }

    static bool Instead(AudioMetaData __instance)
    {
        if (fail) throw new InvalidOperationException("broken file");
        decoded.Add(__instance.Asset.Location.Path);
        __instance.Loaded = 2;
        return false;
    }

    AudioMetaData Add(string path, int loaded = 0)
    {
        var sound = new AudioMetaData(new Asset(new AssetLocation(path))) { Loaded = loaded };
        sounds[new AssetLocation(path)] = sound;
        return sound;
    }

    static Dictionary<FastVec3i, Dictionary<AssetLocation, AmbientSound>> Found(params string[] sections)
    {
        int i = 0;
        return sections.ToDictionary(_ => new FastVec3i(i++, 0, 0), s => s.Split(',').ToDictionary(p => new AssetLocation(p), _ => (AmbientSound)RuntimeHelpers.GetUninitializedObject(typeof(AmbientSound))));
    }

    [Fact]
    public void Decodes_each_found_sound_once()
    {
        Add("sounds/environment/creek.ogg");
        Add("sounds/environment/waterfall.ogg");
        Add("sounds/environment/other.ogg");
        AmbientSoundsPatch.Decode(Found("sounds/environment/creek", "sounds/environment/creek,sounds/environment/waterfall"), sounds);
        Assert.Equal(["sounds/environment/creek.ogg", "sounds/environment/waterfall.ogg"], decoded.Order());
    }

    [Theory]
    [InlineData(1)] // another thread is at it
    [InlineData(2)]
    [InlineData(3)] // in the sound system, perhaps playing
    public void Leaves_sounds_alone_that_are_not_new(int loaded)
    {
        var sound = Add("sounds/environment/creek.ogg", loaded);
        AmbientSoundsPatch.Decode(Found("sounds/environment/creek"), sounds);
        Assert.Empty(decoded);
        Assert.Equal(loaded, sound.Loaded);
    }

    [Fact]
    public void Unknown_sounds_are_left_to_the_game()
    {
        AmbientSoundsPatch.Decode(Found("sounds/environment/missing,sounds/environment/many*"), sounds);
        Assert.Empty(decoded);
    }

    /// <summary>Otherwise the sound would count as being decoded for good, and the game would never try.</summary>
    [Fact]
    public void A_sound_that_fails_can_be_tried_by_the_game()
    {
        var sound = Add("sounds/environment/creek.ogg");
        fail = true;
        AmbientSoundsPatch.Decode(Found("sounds/environment/creek"), sounds);
        Assert.Equal(0, sound.Loaded);
    }

    [Fact]
    public void Does_nothing_when_off()
    {
        MF.Config.DecodeAmbientSoundsEarly = false;
        Add("sounds/environment/creek.ogg");
        AmbientSoundsPatch.Decode(Found("sounds/environment/creek"), sounds);
        Assert.Empty(decoded);
    }

    [Fact]
    public void Fits_the_scan_of_the_game()
    {
        var own = new Harmony("test.ambient-sounds.fits");
        try { AmbientSoundsPatch.Apply(own); Assert.Single(own.GetPatchedMethods()); }
        finally { own.UnpatchAll(own.Id); }
    }
}
