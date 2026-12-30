using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class LazyInventoryMeshesTests : IDisposable
{
    static LazyInventoryMeshesTests()
    {
        var harmony = new Harmony("mikefix-tests-meshes");
        LazyInventoryMeshesPatch.Apply(harmony);
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselator), nameof(ShapeTesselator.TesselateItem), [typeof(Item), typeof(CompositeShape), typeof(MeshData).MakeByRefType()]),
            prefix: new HarmonyMethod(typeof(LazyInventoryMeshesTests), nameof(TesselateItem)));
        harmony.Patch(AccessTools.Method(typeof(ShapeTesselatorManager), "TesselateBlockForInventory"),
            prefix: new HarmonyMethod(typeof(LazyInventoryMeshesTests), nameof(TesselateBlock)));
        harmony.Patch(AccessTools.Method(typeof(RenderAPIBase), nameof(RenderAPIBase.UploadMultiTextureMesh)),
            prefix: new HarmonyMethod(typeof(LazyInventoryMeshesTests), nameof(Upload)));
    }

    readonly int mainThreadBefore = RuntimeEnv.MainThreadId;
    static int uploads;

    public LazyInventoryMeshesTests()
    {
        RuntimeEnv.MainThreadId = Environment.CurrentManagedThreadId;
        uploads = 0;
    }

    public void Dispose() => RuntimeEnv.MainThreadId = mainThreadBefore;

    /// <summary>What the graphics driver does: without its context, so on any other thread, there is no mesh.</summary>
    sealed class FakeMesh(bool uploaded) : MeshRef
    {
        public override bool Initialized => uploaded;
    }

    static bool TesselateItem(ShapeTesselator __instance, Item item, CompositeShape forShape, out MeshData modeldata)
    {
        if (WithRealShapes(__instance)) __instance.TesselateShape("item", item.Code, forShape, out modeldata, null!);
        else modeldata = new MeshData(4, 6);
        return false;
    }

    static bool TesselateBlock(ShapeTesselatorManager __instance, Block block, ref MeshData __result)
    {
        if (WithRealShapes(__instance.Tesselator)) __instance.Tesselator.TesselateShape("block", block.Code, block.Shape, out __result, null!);
        else __result = new MeshData(4, 6);
        return false;
    }

    /// <summary>Whether the test wants the game to look up the shapes. The others have none.</summary>
    static bool WithRealShapes(ShapeTesselator tesselator) => tesselator.shapes != null;

    static bool Upload(ref MultiTextureMeshRef __result)
    {
        uploads++;
        __result = new MultiTextureMeshRef([new FakeMesh(Environment.CurrentManagedThreadId == RuntimeEnv.MainThreadId)], [7]);
        return false;
    }

    static T OnAnotherThread<T>(Func<T> get)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() => { try { result = get(); } catch (Exception e) { error = e; } });
        thread.Start();
        thread.Join();
        return error == null ? result : throw error;
    }

    static void RunMainThreadTasks(ClientMain game)
    {
        while (game.MainThreadTasks.TryDequeue(out var task)) task.Action();
    }

    static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));

    /// <summary>A client without a window: enough of one to look up the meshes of missing blocks and items.</summary>
    static ClientMain Client()
    {
        var game = Empty<ClientMain>();
        var meshes = Empty<ShapeTesselatorManager>();
        AccessTools.Field(typeof(ShapeTesselatorManager), "game").SetValue(meshes, game);
        meshes.blockModelRefsInventory = new MultiTextureMeshRef[3];
        meshes.itemModelRefsInventory = new MultiTextureMeshRef[3];
        meshes.altItemModelRefsInventory = new MultiTextureMeshRef[3][];
        meshes.unknownBlockModelRef = new MultiTextureMeshRef([], []);
        meshes.unknownItemModelRef = new MultiTextureMeshRef([], []);
        game.TesselatorManager = meshes;
        game.api = Empty<ClientCoreAPI>();
        AccessTools.Field(typeof(ClientCoreAPI), "renderapi").SetValue(game.api, Empty<RenderAPIGame>());
        game.MainThreadTasksLock = new object();
        game.MainThreadTasks = new Queue<ClientTask>();
        game.BlockAtlasManager = Empty<BlockTextureAtlasManager>();
        game.ItemAtlasManager = Empty<ItemTextureAtlasManager>();
        game.BlockAtlasManager.Size = game.ItemAtlasManager.Size = new Size2i(16, 16);
        return game;
    }

    static ItemRenderInfo Render(ClientMain game, ItemStack stack) =>
        InventoryItemRenderer.GetItemStackRenderInfo(game, new DummySlot(stack), EnumItemRenderTarget.Gui, 0);

    [Fact]
    public void A_block_in_a_slot_gets_its_mesh_when_it_is_first_drawn()
    {
        var game = Client();
        var block = new Block { Code = new AssetLocation("game:gone"), BlockId = 2, IsMissing = true };

        Assert.Same(game.TesselatorManager.unknownBlockModelRef, Render(game, new ItemStack(block)).ModelRef);
    }

    [Fact]
    public void An_item_in_a_slot_gets_its_mesh_when_it_is_first_drawn()
    {
        var game = Client();
        var item = new Item { Code = new AssetLocation("game:gone"), ItemId = 2 };

        Assert.Same(game.TesselatorManager.unknownItemModelRef, Render(game, new ItemStack(item)).ModelRef);
    }

    static Item Club(int alternates = 0)
    {
        var shape = new CompositeShape { Base = new AssetLocation("game:item/tool/club/ruined/warhammer") };
        if (alternates > 0) shape.BakedAlternates = [.. Enumerable.Range(0, alternates).Select(_ => new CompositeShape())];
        return new Item { Code = new AssetLocation("game:club-warhammer-ruined"), ItemId = 2, Shape = shape };
    }

    /// <summary>Items lying on the ground are looked up by the thread that builds the chunks (2026-12-23 crash).</summary>
    [Fact]
    public void An_item_first_needed_on_another_thread_can_be_drawn_afterwards()
    {
        var game = Client();
        var club = Club();

        OnAnotherThread(() => game.TesselatorManager.GetDefaultItemMeshRef(club));

        var mesh = Render(game, new ItemStack(club)).ModelRef;
        Assert.NotEmpty(mesh.meshrefs);
        Assert.All(mesh.meshrefs, part => Assert.True(part.Initialized));
    }

    [Fact]
    public void A_block_first_needed_on_another_thread_can_be_drawn_afterwards()
    {
        var game = Client();
        var block = new Block { Code = new AssetLocation("game:crock"), BlockId = 2 };

        OnAnotherThread(() => game.TesselatorManager.GetDefaultBlockMeshRef(block));

        var mesh = Render(game, new ItemStack(block)).ModelRef;
        Assert.NotEmpty(mesh.meshrefs);
        Assert.All(mesh.meshrefs, part => Assert.True(part.Initialized));
    }

    /// <summary>Ground storage keeps the mesh it got and draws it itself, without asking again.</summary>
    [Fact]
    public void The_mesh_given_to_another_thread_is_filled_in_by_the_main_thread()
    {
        var game = Client();
        var club = Club();
        var kept = OnAnotherThread(() => game.TesselatorManager.GetDefaultItemMeshRef(club));
        Assert.NotNull(kept);
        Assert.Empty(kept.meshrefs); // draws nothing until then

        RunMainThreadTasks(game);

        Assert.True(kept.Initialized);
        Assert.Equal([7], kept.textureids);
        Assert.Same(kept, Render(game, new ItemStack(club)).ModelRef);
        Assert.Equal(1, uploads);
    }

    [Fact]
    public void A_mesh_thrown_away_before_it_was_filled_in_is_not_uploaded()
    {
        var game = Client();
        OnAnotherThread(() => game.TesselatorManager.GetDefaultItemMeshRef(Club())).Dispose();

        RunMainThreadTasks(game);

        Assert.Equal(0, uploads);
    }

    [Fact]
    public void Other_shapes_of_an_item_first_needed_on_another_thread_can_be_drawn_too()
    {
        var game = Client();
        var stack = new ItemStack(Club(alternates: 2));
        stack.Attributes.SetInt("renderVariant", 2);

        OnAnotherThread(() => game.TesselatorManager.GetDefaultItemMeshRef(stack.Item));

        var mesh = Render(game, stack).ModelRef;
        Assert.Same(game.TesselatorManager.altItemModelRefsInventory[2][1], mesh);
        Assert.True(mesh.Initialized);
        RunMainThreadTasks(game);
        Assert.Equal(3, uploads);
    }

    [Fact]
    public void Reloading_shapes_while_a_chunk_asks_for_an_item_leaves_both_or_neither_of_its_meshes()
    {
        var game = Client();
        var meshes = game.TesselatorManager;
        // Large, so that there is time between clearing the first and the second.
        meshes.itemModelRefsInventory = new MultiTextureMeshRef[300_000];
        meshes.altItemModelRefsInventory = new MultiTextureMeshRef[300_000][];
        var club = Club(alternates: 2);
        var reload = AccessTools.Method(typeof(LazyInventoryMeshesPatch), "ReloadPrefix").CreateDelegate<Action<ShapeTesselatorManager>>();
        for (int round = 0; round < 200; round++)
        {
            bool stop = false;
            var chunks = new Thread(() => { while (!Volatile.Read(ref stop)) meshes.GetDefaultItemMeshRef(club); });
            chunks.Start();
            reload(meshes);
            Volatile.Write(ref stop, true);
            chunks.Join();
            Assert.Equal(meshes.itemModelRefsInventory[2] == null, meshes.altItemModelRefsInventory[2] == null);
            game.MainThreadTasks.Clear();
        }
    }

    /// <summary>A client that knows the shapes of a shirt and its collar by the names they had while loading.</summary>
    static void WithShapes(Action<ClientMain> test, params string[] names)
    {
        var game = Client();
        var shapes = new Vintagestory.API.Datastructures.OrderedDictionary<AssetLocation, UnloadableShape>();
        foreach (var name in names) shapes[new AssetLocation(name)] = new UnloadableShape { Loaded = true, Elements = [] };
        game.TesselatorManager.shapes = shapes;
        game.Platform = Empty<ClientPlatformWindows>();
        AccessTools.Field(typeof(ClientPlatformWindows), "logger").SetValue(game.Platform, new Vintagestory.Common.NullLogger());
        var perThread = AccessTools.Field(typeof(ShapeTesselatorManager), "TLTesselator");
        perThread.SetValue(null, null);
        try { test(game); }
        finally { perThread.SetValue(null, null); }
    }

    /// <summary>
    /// What some mods do with the shape of a worn item, for example OverhaulLib with the collar of a shirt (30 December 2026): they add the folder and ending to the
    /// item's own name, not to a copy. The game has made the picture long before that. Here it was only made afterwards, and pressing C crashed the client.
    /// </summary>
    static void Rename(AssetLocation shape) => shape.WithPathAppendixOnce(".json").WithPathPrefixOnce("shapes/");

    [Theory]
    [InlineData("cloth/shirt", "cloth/collar")]
    [InlineData("cloth/shirt", "cloth/collar.json")]
    [InlineData("cloth/shirt", "shapes/cloth/collar")]
    public void An_item_can_be_drawn_after_a_mod_has_changed_the_names_of_its_shapes(string shirt, string collar) => WithShapes(game =>
    {
        var shape = new CompositeShape { Base = new AssetLocation(shirt), Overlays = [new CompositeShape { Base = new AssetLocation(collar), offsetX = 3 }] };
        var item = new Item { Code = new AssetLocation("game:shirt"), ItemId = 2, Shape = shape };
        Rename(shape.Base);
        Rename(shape.Overlays[0].Base);

        Assert.NotEmpty(Render(game, new ItemStack(item)).ModelRef.meshrefs);

        Assert.Equal("shapes/cloth/shirt.json", shape.Base.Path); // what the mod made of them is left alone
        Assert.Equal("shapes/cloth/collar.json", shape.Overlays[0].Base.Path);
    }, shirt, collar);

    [Fact]
    public void A_block_can_be_drawn_after_a_mod_has_changed_the_name_of_its_shape() => WithShapes(game =>
    {
        var block = new Block { Code = new AssetLocation("game:chest"), BlockId = 2, Shape = new CompositeShape { Base = new AssetLocation("block/chest") } };
        Rename(block.Shape.Base);

        Assert.NotEmpty(Render(game, new ItemStack(block)).ModelRef.meshrefs);
    }, "block/chest", "block/other");

    /// <summary>Only the pictures made late need this. Everything else keeps the game's own answer.</summary>
    [Fact]
    public void A_shape_somebody_else_draws_is_looked_up_like_in_the_game() => WithShapes(game =>
    {
        var shape = new CompositeShape { Base = new AssetLocation("shapes/block/chest.json") };

        Assert.Throws<System.IO.FileNotFoundException>(() => game.TesselatorManager.Tesselator.TesselateShape("block", new AssetLocation("game:chest"), shape, out _, null!));
    }, "block/chest", "block/other");
}
