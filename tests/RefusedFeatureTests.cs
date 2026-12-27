using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.ServerMods.NoObf;
using Vintagestory.Server;
using Xunit;

namespace MikeFix.Tests;

/// <summary>
/// If the game has other code than a feature was made for, its patches are taken back. What the feature does outside of them has to stop as well:
/// otherwise it drops something that only its patches bring back.
/// </summary>
[Collection("installed game")]
public class RefusedFeatureTests : IDisposable
{
    readonly Harmony harmony = new("mikefix-tests-refused");
    readonly ILogger log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
    readonly MikeFixConfig before = MF.Config;
    readonly ConcurrentDictionary<MethodBase, bool> answers = (ConcurrentDictionary<MethodBase, bool>)AccessTools.Field(typeof(KnownCode), "answers").GetValue(null)!;
    readonly List<MethodBase> changed = [];

    public RefusedFeatureTests()
    {
        MF.Config = new MikeFixConfig();
        RemoveOurs("mikefix"); // what other tests have left
        ScopedUnpatchAll.Apply(new Harmony(harmony.Id + "-scope")); // not one of the features tested here
    }

    public void Dispose()
    {
        MF.Config = before;
        foreach (var method in changed) answers.TryRemove(method, out _);
        RemoveOurs(harmony.Id);
        Patches.ForgetAll();
    }

    static void RemoveOurs(string id)
    {
        foreach (var owner in Harmony.GetAllPatchedMethods().ToList().SelectMany(m => Harmony.GetPatchInfo(m)?.Owners ?? Enumerable.Empty<string>()).Where(o => o.StartsWith(id)).Distinct().ToList())
            new Harmony(owner).UnpatchAll(owner);
    }

    /// <summary>As after an update of the game that changes this method.</summary>
    void Change(MethodBase method)
    {
        changed.Add(method);
        answers[method] = false;
    }

    List<string> Apply(params string[] names) => Patches.Apply(Patches.For(dedicatedServer: false).Where(f => names.Contains(f.Name)), harmony, log);

    static T Proxy<T>(params (string Name, object? Value)[] values) where T : class
    {
        var proxy = DispatchProxy.Create<T, MemorySaversTests.Answers>();
        foreach (var (name, value) in values) ((MemorySaversTests.Answers)(object)proxy).Values[name] = value;
        return proxy;
    }

    // Join packet

    static readonly MethodBase send = AccessTools.Method(typeof(ServerMain), "SendServerAssets");

    static (ICoreServerAPI Api, BoxedPacket Packet) Server()
    {
        var server = (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain));
        GC.SuppressFinalize(server);
        var packet = (BoxedPacket)Activator.CreateInstance(typeof(BoxedPacket).Assembly.GetType("Vintagestory.Server.BoxedPacket_ServerAssets", true)!, true)!;
        (packet.buffer, packet.Length) = (new byte[5000], 4000);
        AccessTools.Field(typeof(ServerMain), "serverAssetsPacket").SetValue(server, packet);
        return (Proxy<ICoreServerAPI>(("get_World", server)), packet);
    }

    [Fact]
    public void The_join_packet_stays_as_it_is_if_nothing_would_unpack_it()
    {
        Change(send);
        Assert.Equal([JoinPacketPatch.Name], Apply(JoinPacketPatch.Name));
        var (api, packet) = Server();
        JoinPacketPatch.StoreWhenBuilt(api, log, TimeSpan.Zero);
        Assert.NotNull(packet.buffer);
    }

    [Fact]
    public void The_join_packet_is_compressed_while_the_feature_is_on()
    {
        Assert.Empty(Apply(JoinPacketPatch.Name));
        var (api, packet) = Server();
        JoinPacketPatch.StoreWhenBuilt(api, log, TimeSpan.Zero);
        Assert.Null(packet.buffer);
    }

    [Fact]
    public void The_join_packet_stays_as_it_is_if_another_mod_has_removed_the_patches()
    {
        Assert.Empty(Apply(JoinPacketPatch.Name));
        harmony.Unpatch(send, HarmonyPatchType.All, "*");
        var (api, packet) = Server();
        JoinPacketPatch.StoreWhenBuilt(api, log, TimeSpan.Zero);
        Assert.NotNull(packet.buffer);
    }

    // What only the patches bring back has to stay if a mod could remove them later.

    [Fact]
    public void The_join_packet_stays_as_it_is_if_a_mod_could_remove_the_patches_later()
    {
        MF.Config.ScopeGlobalUnpatchAll = false;
        Assert.Empty(Apply(JoinPacketPatch.Name));
        var (api, packet) = Server();
        JoinPacketPatch.StoreWhenBuilt(api, log, TimeSpan.Zero);
        Assert.NotNull(packet.buffer);
    }

    [Fact]
    public void Nothing_of_the_client_is_dropped_if_a_mod_could_remove_the_patches_later()
    {
        MF.Config.ScopeGlobalUnpatchAll = false;
        Assert.Empty(Apply(SoundMemoryPatch.Name, ShapeUnloadingPatch.Name, LazyInventoryMeshesPatch.Name));
        Assert.Equal((false, false), DropSounds());
        Assert.False(DropsFiles());
        Assert.True((bool)AccessTools.Method(typeof(LazyInventoryMeshesPatch), "TesselateItemsPrefix").Invoke(null, [5, 0])!);
    }

    /// <summary>The menu and all worlds of a start share the sounds, but each world reads the settings again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sounds_released_in_an_earlier_world_are_decoded_again_even_without_the_patches(bool limited)
    {
        Assert.Empty(Apply(SoundMemoryPatch.Name));
        var sound = Sound();
        SoundMemoryPatch.Drop(Playing(sound));
        Assert.Null(sound.Pcm);

        MF.Config.ScopeGlobalUnpatchAll = limited;
        SoundMemoryPatch.WorldStarts();
        Assert.Equal(limited ? 3 : 0, sound.Loaded); // the game decodes those with 0
    }

    [Fact]
    public void All_sounds_are_decoded_early_if_a_mod_could_remove_the_patches_later()
    {
        MF.Config.ScopeGlobalUnpatchAll = false;
        Assert.Empty(Apply(SoundMemoryPatch.Name));
        AccessTools.Method(typeof(SoundMemoryPatch), "LoadSoundsSlowPrefix").Invoke(null, [null]); // would look at the blocks of the game
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reloading_shapes_only_clears_pictures_that_are_made_late(bool limited)
    {
        MF.Config.ScopeGlobalUnpatchAll = limited;
        var manager = (ShapeTesselatorManager)RuntimeHelpers.GetUninitializedObject(typeof(ShapeTesselatorManager));
        GC.SuppressFinalize(manager);
        manager.itemModelRefsInventory = [new MultiTextureMeshRef([], [])];
        AccessTools.Method(typeof(LazyInventoryMeshesPatch), "ReloadPrefix").Invoke(null, [manager]);
        Assert.Equal(limited, manager.itemModelRefsInventory[0] == null);
    }

    /// <summary>The files can go while the game reads a shape, and only our way of reading it tries again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Shapes_are_read_safely_whenever_their_files_are_dropped(bool dropped)
    {
        (MF.Config.UnloadShapesAfterLoad, MF.Config.LazyInventoryMeshes, MF.Config.UnloadClientAssetsAfterLoad) = (false, false, dropped);
        var shape = new UnloadableShape { Loaded = true, Elements = [] };
        Assert.Equal(!dropped, AccessTools.Method(typeof(ShapeUnloadingPatch), "LoadPrefix").Invoke(null, [shape, null, null, false]));
    }

    [Fact]
    public void A_feature_that_has_lost_one_of_its_patches_does_not_count_as_on()
    {
        Assert.Empty(Apply(SoundMemoryPatch.Name));
        Assert.True(Patches.IsOn(SoundMemoryPatch.Name));
        harmony.Unpatch(AccessTools.Method(typeof(AudioMetaData), nameof(AudioMetaData.Load)), HarmonyPatchType.All, "*");
        Assert.False(Patches.IsOn(SoundMemoryPatch.Name));
    }

    [Fact]
    public void A_mod_that_removes_all_patches_leaves_ours()
    {
        Assert.Empty(Apply(JoinPacketPatch.Name));
        new Harmony("mikefix-tests-careless").UnpatchAll();
        Assert.True(Patches.WillStay(JoinPacketPatch.Name));
    }

    // Sounds

    static AudioMetaData Sound() => new(new Asset(new AssetLocation("sounds/a.ogg")) { FilePath = "a.ogg" }) { Loaded = 3, Pcm = new byte[10], Channels = 2 };

    static LoadedSoundNative Playing(AudioMetaData sample)
    {
        var sound = (LoadedSoundNative)RuntimeHelpers.GetUninitializedObject(typeof(LoadedSoundNative));
        GC.SuppressFinalize(sound);
        AccessTools.Field(typeof(LoadedSoundNative), "sample").SetValue(sound, sample);
        return sound;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Sounds_are_only_released_if_they_would_be_decoded_again(bool fits)
    {
        if (!fits) Change(AccessTools.Method(typeof(LoadedSoundNative), "createSoundSource"));
        Assert.Equal(fits ? [] : [SoundMemoryPatch.Name], Apply(SoundMemoryPatch.Name));
        Assert.Equal((fits, fits), DropSounds());
    }

    static (bool Unused, bool Menu) DropSounds()
    {
        var (unused, menu, where) = (Sound(), Sound(), new AssetLocation("mikefix-tests:sounds/a.ogg"));
        ScreenManager.soundAudioData[where] = unused;
        try { SoundMemoryPatch.ReleaseUnused(long.MaxValue / 2); } // also right after the computer was started
        finally { ScreenManager.soundAudioData.Remove(where); }
        SoundMemoryPatch.Drop(Playing(menu));
        return (unused.Pcm == null, menu.Pcm == null);
    }

    // Shapes

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Files_are_only_dropped_if_shapes_are_read_again_safely(bool fits)
    {
        if (!fits) Change(AccessTools.Method(typeof(UnloadableShape), nameof(UnloadableShape.Load)));
        Assert.Equal(fits ? [] : [ShapeUnloadingPatch.Name], Apply(ShapeUnloadingPatch.Name));
        Assert.Equal(fits, DropsFiles());
    }

    bool DropsFiles()
    {
        MF.Config.ClientAssetCategoriesToUnload = ["shapes"];
        var asset = new Asset([1, 2], new AssetLocation("shapes/block/a.json"), null) { FilePath = "a.json" };
        var api = Proxy<ICoreClientAPI>(("get_Assets", Proxy<IAssetManager>(("get_AllAssets", new Dictionary<AssetLocation, IAsset> { [asset.Location] = asset }))));
        AssetUnloader.Run(api, log);
        return asset.Data == null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pictures_are_only_made_late_if_shapes_are_read_again_safely(bool fits)
    {
        if (!fits) Change(AccessTools.Method(typeof(UnloadableShape), nameof(UnloadableShape.Load)));
        string[] both = [LazyInventoryMeshesPatch.Name, ShapeUnloadingPatch.Name];
        Assert.Equal(fits ? [] : both.Order(), Apply(both).Order());
        Assert.All(both, name => Assert.Equal(fits, Patches.IsOn(name)));
        Assert.Equal(fits, Patches.AnyApplied(harmony));
    }

    // Blocks and items

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Blocks_are_only_created_by_several_threads_if_the_game_creates_them_as_known(bool fits)
    {
        if (!fits) Change(AccessTools.Method(typeof(BlockType), nameof(BlockType.CreateBlock)));
        Assert.Equal(fits ? [] : [ObjectCreationPatch.Name], Apply(ObjectCreationPatch.Name));
        var registry = ServerMain.ClassRegistry;
        ServerMain.ClassRegistry = new ClassRegistry();
        try { Assert.Equal(fits, ObjectCreationPatch.ForServer(Server().Api) != null); }
        finally { ServerMain.ClassRegistry = registry; }
    }

    // Handbook

    public class Recorder : MemorySaversTests.Answers
    {
        public readonly List<string> Asked = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Asked.Add(method!.Name);
            return base.Invoke(method, args);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_index_of_the_handbook_is_only_made_if_pages_use_it(bool fits)
    {
        if (!fits) Change(AccessTools.Method(typeof(CollectibleBehaviorHandbookTextAndExtraInfo), "GetHandbookInfo"));
        Assert.Equal(fits ? [] : [PageScans.Name], Apply(PageScans.Name));
        var events = DispatchProxy.Create<IClientEventAPI, Recorder>();
        PageScans.Prepare(Proxy<ICoreClientAPI>(("get_Event", events), ("get_ObjectCache", new Dictionary<string, object> { ["handbookallstacks"] = Array.Empty<ItemStack>() })));
        Assert.Equal(fits, ((Recorder)(object)events).Asked.Contains("RegisterGameTickListener"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_handbook_of_another_mod_is_left_alone_if_ours_is_off(bool fits)
    {
        if (!fits) Change(AccessTools.Method(typeof(CookingRecipe), nameof(CookingRecipe.GenerateRandomMeal)));
        Assert.Equal(fits ? [] : [HandbookPatch.Name], Apply(HandbookPatch.Name));
        var api = DispatchProxy.Create<ICoreClientAPI, Recorder>();
        HandbookPatch.ApplyToCulinaryArtillery(harmony, api, log);
        Assert.Equal(fits, ((Recorder)(object)api).Asked.Contains("get_ModLoader"));
    }

    // All

    [Fact]
    public void No_feature_counts_as_on_after_it_was_refused()
    {
        foreach (var (name, _) in Patches.For(dedicatedServer: false))
        {
            Assert.False(Patches.Try(harmony, log, name, (own, _) =>
            {
                own.Patch(AccessTools.Method(typeof(RefusedFeatureTests), nameof(Target)), prefix: new HarmonyMethod(typeof(RefusedFeatureTests), nameof(Harmless)));
                throw new NotSupportedException();
            }));
            Assert.False(Patches.IsOn(name));
            Assert.False(Patches.AnyApplied(harmony));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)] static int Target() => 1;
    static void Harmless() { }
}
