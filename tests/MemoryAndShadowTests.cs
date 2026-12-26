using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HarmonyLib;
using SkiaSharp;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class MemoryAndShadowTests
{
    static MemoryAndShadowTests()
    {
        string game = Environment.GetEnvironmentVariable("VINTAGE_STORY") ?? "/opt/vintagestory";
        NativeLibrary.SetDllImportResolver(typeof(SKBitmap).Assembly, (name, _, _) =>
            NativeLibrary.TryLoad(Path.Combine(game, "Lib", name + ".so"), out var handle) ? handle : IntPtr.Zero);
    }

    [Fact]
    public void Every_patch_finds_the_code_it_changes()
    {
        var harmony = new Harmony("mikefix-tests-memory");
        SchematicsPatch.Apply(harmony);
        ShapeUnloadingPatch.Apply(harmony);
        SoundMemoryPatch.Apply(harmony);
        FarShadowsPatch.Apply(harmony);
        Assert.Equal(12, harmony.GetPatchedMethods().Count());
    }

    // Shapes

    [Theory]
    [InlineData("block/a.json", false, true)]
    [InlineData("block/a.json", true, false)]
    [InlineData(null, false, false)] // made by a mod while loading, like the lamps of Oil Lamps Anywhere
    public void Only_assets_that_can_be_read_again_are_dropped(string? file, bool patched, bool expected) =>
        Assert.Equal(expected, AssetUnloader.CanReadAgain(new Asset([1], new AssetLocation("shapes/block/a.json"), null) { FilePath = file, IsPatched = patched }));

    static UnloadableShape LoadedShape() => new() { Loaded = true, Elements = [new ShapeElement { Name = "x" }] };

    [Fact]
    public void Only_shapes_that_can_be_read_again_are_unloaded()
    {
        UnloadableShape plain = LoadedShape(), kept = LoadedShape(), noFile = LoadedShape(), twice = LoadedShape(), cube = LoadedShape();
        kept.KeepLoaded();
        var shapes = new Dictionary<AssetLocation, UnloadableShape>
        {
            [new("plain")] = plain, [new("kept")] = kept, [new("nofile")] = noFile, [new("one")] = twice, [new("two")] = twice, [new("cube")] = cube,
        };
        Assert.Equal(1, ShapeUnloadingPatch.Unload(shapes, cube, l => l.Path != "nofile"));
        Assert.False(plain.Loaded);
        Assert.All(new[] { kept, noFile, twice, cube }, s => Assert.True(s.Loaded && s.Elements != null));
    }

    static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    /// <summary>Unloads a shape and has it read again from a file, the way the game does, but without a game.</summary>
    static void WithUnloadedShape(Action<UnloadableShape, ShapeTesselator> test)
    {
        const string json = "{textures:{a:'block/a'},elements:[{name:'body',from:[0,0,0],to:[1,1,1],faces:{},children:[{name:'arm',from:[0,0,0],to:[1,1,1],faces:{}}]}],animations:[{name:'Wave',code:'wave',quantityframes:2,keyframes:[]}]}";
        var before = ScreenManager.Platform;
        var harmony = new Harmony("mikefix-tests-reload");
        try
        {
            ShapeUnloadingPatch.Apply(harmony);
            var file = new AssetLocation("shapes/block/x.json");
            var assets = new AssetManager("", EnumAppSide.Client) { Assets = new() { [file] = new Asset(System.Text.Encoding.UTF8.GetBytes(json), file, null) }, allAssetsLoaded = true };
            var platform = Empty<ClientPlatformWindows>();
            AccessTools.Field(typeof(ClientPlatformWindows), "assetManager").SetValue(platform, assets);
            AccessTools.Field(typeof(ClientPlatformWindows), "logger").SetValue(platform, new NullLogger());
            ScreenManager.Platform = platform;
            var game = Empty<ClientMain>();
            game.Platform = platform;
            var shape = new UnloadableShape { Loaded = true };
            Assert.True(shape.Load(game, new AssetLocationAndSource("block/x")));
            var shapes = new Vintagestory.API.Datastructures.OrderedDictionary<AssetLocation, UnloadableShape> { [new("block/x")] = shape };
            Assert.Equal(1, ShapeUnloadingPatch.Unload(shapes, null, _ => true));
            Assert.Null(shape.Elements);
            test(shape, new ShapeTesselator(game, shapes, null, null));
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            ScreenManager.Platform = before;
        }
    }

    [Fact]
    public void An_unloaded_shape_is_complete_again_when_it_is_drawn() => WithUnloadedShape((shape, tesselator) =>
    {
        ShapeUnloadingPatch.TesselatePrefix(tesselator, shape);
        Assert.True(shape.Loaded);
        Assert.Equal("arm", shape.Elements[0].Children![0].Name);
        Assert.Equal("wave", shape.Animations[0].Code);
        Assert.NotNull(shape.AnimationsByCrc32);
        Assert.NotNull(shape.JointsById);
    });

    /// <summary>
    /// With optimizeRamMode 2 the game unloads the shapes itself, and doesn't read those again that are drawn on top of another, like the collar of a cobalt mantle.
    /// Its own inventory pictures are made before that. Ours come later, and crashed.
    /// </summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_shape_the_game_itself_unloads_is_complete_again_when_it_is_drawn(bool lazyPictures, bool unloading) => WithUnloadedShape((_, tesselator) =>
    {
        var before = (MF.Config.LazyInventoryMeshes, MF.Config.UnloadShapesAfterLoad);
        try
        {
            (MF.Config.LazyInventoryMeshes, MF.Config.UnloadShapesAfterLoad) = (lazyPictures, unloading);
            var collar = LoadedShape();
            ShapeUnloadingPatch.BeforeTheGameUnloads(new Dictionary<AssetLocation, UnloadableShape> { [new("block/x")] = collar }, null, _ => true);
            collar.Unload();
            ShapeUnloadingPatch.TesselatePrefix(tesselator, collar);
            Assert.Equal("arm", collar.Elements?[0].Children?[0].Name);
            Assert.NotNull(collar.JointsById);
        }
        finally { (MF.Config.LazyInventoryMeshes, MF.Config.UnloadShapesAfterLoad) = before; }
    });

    [Fact]
    public void The_game_keeps_shapes_that_could_not_be_read_again()
    {
        UnloadableShape plain = LoadedShape(), noFile = LoadedShape(), twice = LoadedShape(), cube = LoadedShape();
        var shapes = new Dictionary<AssetLocation, UnloadableShape> { [new("plain")] = plain, [new("nofile")] = noFile, [new("one")] = twice, [new("two")] = twice, [new("cube")] = cube };
        ShapeUnloadingPatch.BeforeTheGameUnloads(shapes, cube, l => l.Path != "nofile");
        Assert.False(plain.keepLoaded);
        Assert.All(new[] { noFile, twice, cube }, s => Assert.True(s.keepLoaded));
    }

    [Fact]
    public void Threads_that_need_an_unloaded_shape_at_once_all_get_a_complete_one() => WithUnloadedShape((shape, tesselator) =>
    {
        for (int round = 0; round < 200; round++)
        {
            int incomplete = 0;
            System.Threading.Tasks.Parallel.For(0, 8, _ =>
            {
                ShapeUnloadingPatch.TesselatePrefix(tesselator, shape);
                if (shape.Elements?[0].Children?[0].Name != "arm") System.Threading.Interlocked.Increment(ref incomplete);
            });
            Assert.Equal(0, incomplete);
            shape.Unload();
        }
    });

    /// <summary>A file whose contents are dropped the moment they have been read, as when all assets are unloaded just then.</summary>
    public class DroppedAsset : DispatchProxy
    {
        public Asset File = null!;
        public byte[] Contents = [];
        public int Reads;
        bool there = true;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method!.Name)
            {
                case "IsLoaded": return there;
                case "get_Data":
                    bool now = there && Reads++ > 0;
                    if (!now) there = false;
                    return now ? Contents : null;
                case "get_Location": return File.Location;
                case "get_Origin": return Origin;
                default: throw new NotSupportedException(method.Name);
            }
        }

        IAssetOrigin Origin
        {
            get
            {
                var origin = DispatchProxy.Create<IAssetOrigin, ReadsAgain>();
                ((ReadsAgain)(object)origin).Read = () => there = true;
                return origin;
            }
        }
    }

    public class ReadsAgain : DispatchProxy
    {
        public Action Read = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Read();
            return true;
        }
    }

    [Fact]
    public void A_shape_is_complete_even_if_its_file_is_dropped_from_memory_meanwhile() => WithUnloadedShape((shape, tesselator) =>
    {
        var assets = (AssetManager)ScreenManager.Platform.AssetManager;
        var (location, file) = assets.Assets.Single();
        var dropped = DispatchProxy.Create<IAsset, DroppedAsset>();
        ((DroppedAsset)(object)dropped).File = (Asset)file;
        ((DroppedAsset)(object)dropped).Contents = file.Data;
        assets.Assets[location] = dropped;
        ShapeUnloadingPatch.TesselatePrefix(tesselator, shape);
        Assert.Equal("arm", shape.Elements?[0].Children?[0].Name);
    });

    static readonly byte[] triangle = System.Text.Encoding.UTF8.GetBytes("v 0 0 0\nv 1 0 0\nv 0 1 0\nvt 0 0\nvn 0 0 1\nf 1/1/1 2/1/1 3/1/1\n");
    static readonly AssetLocation slope = new("shapes/block/slope.obj");

    static int CornersOf(IAsset obj)
    {
        new ObjTesselator().Load(obj, out var mesh, new TextureAtlasPosition(), new TesselationMetaData(), -1);
        return mesh.VerticesCount;
    }

    static void WithConfig(bool lazyPictures, bool dropFiles, bool unloadShapes, Action test)
    {
        var c = MF.Config;
        var before = (c.LazyInventoryMeshes, c.UnloadClientAssetsAfterLoad, c.UnloadShapesAfterLoad);
        try
        {
            (c.LazyInventoryMeshes, c.UnloadClientAssetsAfterLoad, c.UnloadShapesAfterLoad) = (lazyPictures, dropFiles, unloadShapes);
            test();
        }
        finally { (c.LazyInventoryMeshes, c.UnloadClientAssetsAfterLoad, c.UnloadShapesAfterLoad) = before; }
    }

    /// <summary>
    /// The files are dropped after loading, by the game and by UnloadClientAssetsAfterLoad. An obj model, like the one of slopetestobj, is read from its file each time.
    /// </summary>
    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, false)] // nothing of ours needs the file later or drops it, so this is left to the game
    public void An_obj_model_can_still_be_drawn_after_its_file_was_dropped(bool lazyPictures, bool dropFiles, bool unloadShapes, bool ours) => WithUnloadedShape((_, _) => WithConfig(lazyPictures, dropFiles, unloadShapes, () =>
    {
        var dropped = DispatchProxy.Create<IAsset, DroppedAsset>();
        ((DroppedAsset)(object)dropped).File = new Asset([], slope, null);
        ((DroppedAsset)(object)dropped).Contents = triangle;
        ((AssetManager)ScreenManager.Platform.AssetManager).Assets[slope] = dropped;
        if (ours) Assert.Equal(3, CornersOf(dropped));
        else Assert.Throws<ArgumentNullException>(() => CornersOf(dropped));
    }));

    /// <summary>A file that another thread drops right after its contents were looked at once.</summary>
    public class ReadableOnce : DispatchProxy
    {
        int reads;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_Data" => reads++ == 0 ? triangle : null,
            "get_Location" => slope,
            "get_Origin" => null,
            _ => throw new NotSupportedException(method.Name),
        };
    }

    [Fact]
    public void An_obj_model_is_complete_even_if_its_file_is_dropped_from_memory_meanwhile() => WithUnloadedShape((_, _) => WithConfig(true, true, true, () =>
        Assert.Equal(3, CornersOf(DispatchProxy.Create<IAsset, ReadableOnce>()))));

    [Fact]
    public void An_obj_model_whose_file_has_gone_draws_nothing_instead_of_crashing() => WithUnloadedShape((_, _) => WithConfig(true, true, true, () =>
        Assert.Equal(0, CornersOf(new Asset(null, slope, null)))));

    [Fact]
    public void A_shape_whose_file_has_gone_draws_nothing_instead_of_crashing() => WithUnloadedShape((shape, tesselator) =>
    {
        ((AssetManager)ScreenManager.Platform.AssetManager).Assets.Clear();
        ShapeUnloadingPatch.TesselatePrefix(tesselator, shape);
        Assert.NotNull(shape.Elements);
        Assert.Empty(shape.Elements);
    });

    // Sounds

    [Theory]
    [InlineData(3, false, 0)] // released: the game has to decode it again
    [InlineData(3, true, 3)]
    [InlineData(2, true, 2)]
    [InlineData(1, false, 1)] // another thread is decoding it
    [InlineData(0, false, 0)]
    public void Only_a_released_sound_is_decoded_again(int loaded, bool hasData, int expected)
    {
        var sound = Sound(loaded);
        if (!hasData) sound.Pcm = null;
        SoundMemoryPatch.DecodeAgain(sound);
        Assert.Equal(expected, sound.Loaded);
    }

    /// <summary>Then nothing was released here, so a sound without data is as the game wants it.</summary>
    [Fact]
    public void Sounds_are_left_to_the_game_when_nothing_is_ever_released()
    {
        var before = MF.Config;
        var released = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(typeof(SoundMemoryPatch), "released"));
        bool earlier = released();
        try
        {
            MF.Config = new MikeFixConfig { ReleaseUnusedSounds = false, FreeMenuMusic = false };
            released() = false;
            var sound = Sound(3);
            sound.Pcm = null;
            SoundMemoryPatch.DecodeAgain(sound);
            Assert.Equal(3, sound.Loaded);
            released() = true; // the setting was changed after some had been released
            SoundMemoryPatch.DecodeAgain(sound);
            Assert.Equal(0, sound.Loaded);
        }
        finally
        {
            MF.Config = before;
            released() = earlier;
        }
    }

    static AudioMetaData Sound(int loaded) => new(new Asset(new AssetLocation("sounds/a.ogg")) { FilePath = "a.ogg" }) { Loaded = loaded, Pcm = new byte[10], Channels = 2 };

    [Fact]
    public void A_sound_a_mod_made_itself_is_kept_because_nothing_can_read_it_again()
    {
        var made = Sound(3);
        ((Asset)made.Asset).FilePath = null;
        Assert.Equal(0, SoundMemoryPatch.Release([made], (long)SoundMemoryPatch.UnusedFor.TotalMilliseconds + 1));
        Assert.NotNull(made.Pcm);
    }

    /// <summary>Another thread has just said that a released sound has to be decoded again, but hasn't begun. The game fails without the sound.</summary>
    [Fact]
    public void A_sound_that_is_about_to_be_decoded_again_is_there_when_it_is_played()
    {
        var sample = Sound(0);
        sample.Pcm = null;
        var sound = (LoadedSoundNative)RuntimeHelpers.GetUninitializedObject(typeof(LoadedSoundNative));
        GC.SuppressFinalize(sound); // it has never been made properly
        AccessTools.Field(typeof(LoadedSoundNative), "sample").SetValue(sound, sample);
        var harmony = new Harmony("mikefix-tests-decode");
        harmony.Patch(AccessTools.Method(typeof(AudioMetaData), nameof(AudioMetaData.Load)), prefix: new HarmonyMethod(typeof(MemoryAndShadowTests), nameof(Decode)));
        try { AccessTools.Method(typeof(SoundMemoryPatch), "UploadPrefix").Invoke(null, [sound]); }
        finally { harmony.UnpatchAll(harmony.Id); }
        Assert.NotNull(sample.Pcm);
    }

    static bool Decode(AudioMetaData __instance, ref bool __result)
    {
        (__instance.Pcm, __instance.Loaded) = (new byte[1], 2);
        __result = true;
        return false;
    }

    [Fact]
    public void Sounds_unused_for_long_are_released_but_still_count_as_playable()
    {
        AudioMetaData unused = Sound(3), notPlayedYet = Sound(2);
        long now = (long)SoundMemoryPatch.UnusedFor.TotalMilliseconds + 1;
        Assert.Equal(0, SoundMemoryPatch.Release([unused, notPlayedYet], 1000));
        Assert.Equal(1, SoundMemoryPatch.Release([unused, notPlayedYet], now));
        Assert.Null(unused.Pcm);
        Assert.Equal((3, 2), (unused.Loaded, unused.Channels));
        Assert.NotNull(notPlayedYet.Pcm);
    }

    [Theory]
    [InlineData("game:sounds/weather/wind-leafy.ogg", true)]
    [InlineData("game:sounds/environment/creek.ogg", true)]
    [InlineData("othermod:sounds/weather/wind.ogg", false)]
    [InlineData("game:sounds/block/dirt1.ogg", false)]
    public void Weather_and_surroundings_stay_ready(string location, bool kept) => Assert.Equal(kept, SoundMemoryPatch.IsKept(new AssetLocation(location)));

    [Fact]
    public void Sounds_blocks_make_by_themselves_are_recognised_with_their_variants()
    {
        var ambient = SoundMemoryPatch.AmbientSounds([new Block { Sounds = new BlockSounds { Ambient = new AssetLocation("sounds/effect/fire*") } }, null, new Block()]);
        Assert.Contains(SoundMemoryPatch.FileOf(new AssetLocation("sounds/effect/fire2.ogg")), ambient);
        Assert.DoesNotContain(SoundMemoryPatch.FileOf(new AssetLocation("sounds/effect/water2.ogg")), ambient);
    }

    // Mod icons

    [Theory]
    [InlineData(2048, 2048, 256, 256)]
    [InlineData(1024, 512, 256, 128)]
    [InlineData(3000, 2, 256, 1)]
    public void Large_icons_shrink_and_keep_their_proportions(int w, int h, int newW, int newH)
    {
        using var large = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        large.Erase(SKColors.Red);
        using var small = ModIcons.Smaller(large);
        Assert.Equal((newW, newH, SKColorType.Bgra8888, SKAlphaType.Unpremul), (small!.Width, small.Height, small.ColorType, small.AlphaType));
        Assert.Equal(SKColors.Red, small.GetPixel(newW / 2, newH / 2));
    }

    /// <summary>After leaving a world quickly, the next one may already be shrinking the same icon on another thread. Freeing it there would crash the game.</summary>
    [Fact]
    public void A_replaced_icon_is_not_freed_while_anyone_may_still_use_it()
    {
        using var large = new SKBitmap(1000, 1000);
        var icon = new BitmapExternal(large);
        ModIcons.Shrink([icon], run => run(), System.Reflection.DispatchProxy.Create<ILogger, MemorySaversTests.Answers>());
        Assert.Equal(256, icon.bmp.Width);
        Assert.NotEqual(IntPtr.Zero, large.Handle);
        icon.bmp.Dispose();
    }

    [Fact]
    public void Small_icons_are_left_alone()
    {
        using var icon = new SKBitmap(256, 100);
        Assert.Null(ModIcons.Smaller(icon));
    }

    // Shadows

    static float[] SomeMatrix()
    {
        var m = Mat4f.Create();
        Mat4f.RotateY(m, m, 0.7f);
        Mat4f.RotateX(m, m, 1.1f);
        Mat4f.Scale(m, m, [0.01f, 0.02f, 0.005f]);
        Mat4f.Translate(m, m, 3, -2, 5);
        return m;
    }

    [Fact]
    public void A_kept_shadow_picture_still_fits_the_world_after_the_camera_moved()
    {
        var picture = new FarShadowsPatch.KeptPicture();
        Vec3d before = new(1000, 120, -500), after = new(1001.5, 119, -498), tree = new(1040, 110, -470);
        var drawn = SomeMatrix();
        picture.Drawn(before, 0, drawn);
        var live = new float[16];
        Assert.True(picture.TryKeep(3, after, 10, live));

        float[] Spot(float[] m, Vec3d camera) => Mat4f.MulWithVec4(m, [(float)(tree.X - camera.X), (float)(tree.Y - camera.Y), (float)(tree.Z - camera.Z), 1]);
        foreach (var (expected, actual) in Spot(drawn, before).Zip(Spot(live, after))) Assert.Equal(expected, actual, 4);
    }

    /// <summary>On the lowest quality there is only one picture, with the player's own shadow in it (reported by the first tester).</summary>
    [Fact]
    public void Nothing_is_skipped_by_default_or_where_far_shadows_are_all_there_are()
    {
        Assert.Equal(1, new MikeFixConfig().RedrawFarShadowsEvery);
        Assert.Equal([1, 1, 3, 3, 3], Enumerable.Range(0, 5).Select(quality => FarShadowsPatch.Every(3, quality)));
    }

    [Theory]
    [InlineData(1, "1111")]
    [InlineData(2, "1010")]
    [InlineData(3, "1001")]
    public void Far_shadows_are_drawn_in_every_nth_frame(int every, string expected)
    {
        var picture = new FarShadowsPatch.KeptPicture();
        var camera = new Vec3d();
        string drawn = "";
        for (int frame = 0; frame < expected.Length; frame++)
        {
            bool keep = picture.TryKeep(every, camera, frame, new float[16]);
            if (!keep) picture.Drawn(camera, frame, SomeMatrix());
            drawn += keep ? '0' : '1';
        }
        Assert.Equal(expected, drawn);
    }

    [Theory]
    [InlineData(5, 10)]   // teleported or flying very fast
    [InlineData(0, 101)]  // low frame rate, or no shadows for a while
    public void An_outdated_shadow_picture_is_not_kept(double moved, long ms)
    {
        var picture = new FarShadowsPatch.KeptPicture();
        picture.Drawn(new Vec3d(), 0, SomeMatrix());
        Assert.False(picture.TryKeep(3, new Vec3d(moved, 0, 0), ms, new float[16]));
    }
}
