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

    static bool TesselateItem(out MeshData modeldata)
    {
        modeldata = new MeshData(4, 6);
        return false;
    }

    static bool TesselateBlock(ref MeshData __result)
    {
        __result = new MeshData(4, 6);
        return false;
    }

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
}
