using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public class MemorySaversTests
{
    static readonly Harmony harmony = new("mikefix-tests-savers");

    static MemorySaversTests()
    {
        StructurePacking.Apply(harmony);
        SentChunksPatch.Apply(harmony);
        HandbookPageInventoryPatch.Apply(harmony);
        JsonTextPatch.Apply(harmony);
    }

    [Fact]
    public void Every_patch_finds_the_code_it_changes()
    {
        var patched = harmony.GetPatchedMethods().Select(m => m.DeclaringType!.Name + "." + m.Name).ToHashSet();
        foreach (var name in new[] { "BlockSchematicStructure.Unpack", "BlockSchematicStructure.PlaceRespectingBlockLayers", "BlockSchematicPartial.PlacePartial", "WorldGenStructure.TryGenerate", "WorldGenVillage.TryGenerate",
            "ServerSystemSendChunks.sendAndEnqueueChunks", "GuiHandbookItemStackPage..ctor", "GuiHandbookMealRecipePage..ctor", "JsonObject.ToString" })
        {
            Assert.Contains(name, patched);
        }
    }

    // Structures

    static List<T>? Some<T>(Random random, Func<T> make) => random.Next(12) == 0 ? null : [.. Enumerable.Range(0, random.Next(200)).Select(_ => make())];

    static string Text(Random random) => new([.. Enumerable.Range(0, random.Next(60)).Select(_ => (char)random.Next(1, random.Next(10) == 0 ? 0xD000 : 127))]);

    static StructureContents.Parts Contents(Random random)
    {
        Dictionary<uint, string>? blockEntities = random.Next(12) == 0 ? null : [];
        for (int i = random.Next(50); i > 0 && blockEntities != null; i--) blockEntities[(uint)random.NextInt64(uint.MaxValue)] = Text(random);
        return new(Some(random, () => (uint)random.NextInt64(1L << 32)), Some(random, () => random.Next(int.MinValue, int.MaxValue)), Some(random, () => (uint)random.Next(5000)),
            Some(random, () => random.NextInt64(long.MinValue, long.MaxValue)), blockEntities, Some(random, () => Text(random)));
    }

    static void AssertSame(StructureContents.Parts expected, StructureContents.Parts actual)
    {
        Assert.Equal(expected.Indices, actual.Indices);
        Assert.Equal(expected.BlockIds, actual.BlockIds);
        Assert.Equal(expected.DecorIndices, actual.DecorIndices);
        Assert.Equal(expected.DecorIds, actual.DecorIds);
        Assert.Equal(expected.BlockEntities?.ToArray(), actual.BlockEntities?.ToArray()); // in the same order
        Assert.Equal(expected.Entities, actual.Entities);
    }

    static BlockSchematicStructure Structure(StructureContents.Parts parts)
    {
        var structure = new BlockSchematicStructure();
        parts.PutInto(structure);
        return structure;
    }

    [Fact]
    public void What_is_packed_comes_back_the_same()
    {
        var random = new Random(1);
        for (int i = 0; i < 2000; i++)
        {
            var parts = Contents(random);
            var stream = new MemoryStream();
            StructureContents.Write(parts, stream);
            AssertSame(parts, StructureContents.Read(stream.ToArray()));
        }
    }

    [Fact]
    public void A_packed_structure_is_back_as_soon_as_it_is_used()
    {
        var random = new Random(2);
        var packing = new StructurePacking(null!, null!);
        for (int i = 0; i < 200; i++)
        {
            var parts = Contents(random);
            if (parts.Count == 0 || parts.Indices == null || parts.BlockIds == null || parts.DecorIndices == null || parts.DecorIds == null || parts.BlockEntities == null || parts.Entities == null) continue;
            var structure = Structure(parts);
            Assert.NotNull(packing.Pack(structure));
            Assert.Empty(structure.Indices);
            Assert.Empty(structure.BlockEntities);
            Assert.Null(packing.Pack(structure)); // already is
            var copy = structure.ClonePacked();
            AssertSame(parts, StructureContents.Parts.Of(structure));
            AssertSame(parts, StructureContents.Parts.Of(copy));
        }
    }

    [Fact]
    public void Only_what_was_not_used_for_a_few_rounds_is_packed()
    {
        var packing = new StructurePacking(null!, DispatchProxy.Create<ILogger, FakeClient>());
        BlockSchematicStructure used = Structure(new([1], [2], [], [], [], [])), unused = Structure(new([3], [4], [], [], [], []));
        for (int i = 0; i < 6; i++)
        {
            used.ClonePacked();
            packing.Round([used, unused]);
            Assert.Single(used.Indices);
            Assert.Equal(i < 3 ? 1 : 0, unused.Indices.Count);
        }
        unused.ClonePacked();
        Assert.Null(packing.Pack(unused, 3)); // used just now
        Assert.Equal([3u], unused.Indices);
        for (int i = 0; i < 4; i++) packing.Round([used, unused]);
        Assert.Empty(unused.Indices);
    }

    [Fact]
    public async Task Nobody_placing_a_structure_ever_finds_it_empty()
    {
        var random = new Random(3);
        var packing = new StructurePacking(null!, null!);
        var structures = Enumerable.Range(0, 8).Select(_ => Structure(new([.. Enumerable.Range(0, 3000).Select(_ => (uint)random.Next())], [1, 2], [], [], new() { [5] = "five" }, ["one"]))).ToArray();
        var expected = structures.Select(s => s.Indices.ToArray()).ToArray();
        using var end = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int packed = 0, placed = 0;
        var users = Enumerable.Range(0, 3).Select(n => Task.Run(() =>
        {
            var mine = new Random(n);
            while (!end.IsCancellationRequested)
            {
                int k = mine.Next(structures.Length);
                StructurePacking.BeginPlacing(out bool state);
                try
                {
                    structures[k].ClonePacked(); // any method that uses it
                    for (int i = 0; i < 5; i++) Assert.Equal(expected[k], structures[k].Indices);
                    Assert.Equal("five", structures[k].BlockEntities[5]);
                    Interlocked.Increment(ref placed);
                }
                finally { StructurePacking.EndPlacing(state); }
                Thread.Sleep(0);
            }
        })).ToArray();
        while (!end.IsCancellationRequested) foreach (var structure in structures) if (packing.Pack(structure) != null) packed++;
        await Task.WhenAll(users);
        Assert.True(packed > 50 && placed > 50, $"{packed} {placed}");
    }

    [Fact]
    public void Unpacking_does_not_rename_blocks_a_second_time()
    {
        var packing = new StructurePacking(Fake<ICoreServerAPI>(("World", Fake<IServerWorldAccessor>(("BlockAccessor", Fake<IBlockAccessor>())))), null!);
        var structure = Structure(new([0], [2], [], [], [], []));
        structure.BlockCodes[2] = new AssetLocation("b"); // was "a" until the game renamed it
        AccessTools.Field(typeof(BlockSchematicStructure), "blocksByPos").SetValue(structure, new Block[1, 1, 1]);
        var before = BlockSchematic.BlockRemaps;
        var items = BlockSchematic.ItemRemaps;
        BlockSchematic.BlockRemaps = new Dictionary<string, Dictionary<string, string>> { ["test:v99.0.0"] = new() { ["a"] = "b", ["b"] = "c" } };
        BlockSchematic.ItemRemaps = new Dictionary<string, Dictionary<string, string>>();
        try
        {
            Assert.NotNull(packing.Pack(structure));
            structure.ClonePacked();
            Assert.Equal("b", structure.BlockCodes[2].Path);
            Assert.NotNull(AccessTools.Field(typeof(BlockSchematicStructure), "blocksByPos").GetValue(structure));
            structure.Remap(); // by the game itself, it still counts
            Assert.Equal("c", structure.BlockCodes[2].Path);
        }
        finally { (BlockSchematic.BlockRemaps, BlockSchematic.ItemRemaps) = (before, items); }
    }

    [Theory]
    [InlineData("ClonePacked")]
    [InlineData("Remap")] // without this one, blocks could be renamed twice
    public void If_another_mod_removes_the_patches_everything_is_unpacked_and_nothing_packed_again(string name)
    {
        var packing = new StructurePacking(null!, DispatchProxy.Create<ILogger, FakeClient>());
        BlockSchematicStructure first = Structure(new([1], [2], [], [], [], [])), second = Structure(new([3], [4], [], [], [], []));
        Assert.NotNull(packing.Pack(first));
        var removed = AccessTools.Method(typeof(BlockSchematicStructure), name);
        removed = AccessTools.Method(removed.DeclaringType, name);
        if (name == "Remap") harmony.Unpatch(removed, AccessTools.Method(typeof(StructurePacking), "BeforeRemap"));
        else harmony.Unpatch(removed, HarmonyPatchType.All, harmony.Id);
        try
        {
            for (int i = 0; i < 6; i++) packing.Round([first, second]);
            Assert.Equal([1u], first.Indices);
            Assert.Equal([3u], second.Indices);
        }
        finally { StructurePacking.Apply(harmony); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Nothing_is_packed_if_a_mod_could_remove_all_patches_meanwhile(bool limited)
    {
        var scope = new Harmony("mikefix-tests-scope");
        bool before = MF.Config.ScopeGlobalUnpatchAll;
        try
        {
            ScopedUnpatchAll.Apply(scope);
            MF.Config.ScopeGlobalUnpatchAll = limited;
            var server = Fake<ICoreServerAPI>(("Event", Fake<IServerEventAPI>()));
            Assert.Equal(limited, StructurePacking.Start(server, DispatchProxy.Create<ILogger, FakeClient>()) != null);
            scope.UnpatchAll(scope.Id);
            Assert.Null(StructurePacking.Start(server, DispatchProxy.Create<ILogger, FakeClient>()));
        }
        finally
        {
            MF.Config.ScopeGlobalUnpatchAll = before;
            scope.UnpatchAll(scope.Id);
        }
    }

    static T Fake<T>(params (string Property, object? Value)[] answers) where T : class
    {
        var fake = DispatchProxy.Create<T, Answers>();
        foreach (var (property, value) in answers) ((Answers)(object)fake).Values["get_" + property] = value;
        return fake;
    }

    public class Answers : DispatchProxy
    {
        public readonly Dictionary<string, object?> Values = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            Values.TryGetValue(method!.Name, out var value) ? value : method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null;
    }

    // Small leaks

    [Fact]
    public void Json_texts_are_the_same_but_not_kept()
    {
        string long1 = "{\"a\": \"" + Guid.NewGuid() + "\", \"b\": [1, 2.5, null, true]}";
        foreach (var json in new[] { long1, "\"text\"", "12.50", "null", "[]", "true" })
        {
            var token = JToken.Parse(json);
            Assert.Equal(token.ToString(), new JsonObject(token).ToString());
        }
        Assert.Null(new JsonObject((JToken?)null!).ToString());
        Assert.Null(string.IsInterned(new JsonObject(JToken.Parse(long1)).ToString()!));
        MF.Config.ForgetJsonTexts = false;
        try { Assert.NotNull(string.IsInterned(new JsonObject(JToken.Parse(long1)).ToString()!)); }
        finally { MF.Config.ForgetJsonTexts = true; }
    }

    class FakeClient : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => null;
    }

    [Fact]
    public void Handbook_pages_share_their_inventory()
    {
        Assert.Same(HandbookPageInventoryPatch.OneForAll(1, "not-used", null), HandbookPageInventoryPatch.OneForAll(1, "not-used", null));
        MF.Config.ShareHandbookPageInventory = false;
        try { Assert.NotSame(HandbookPageInventoryPatch.OneForAll(1, "not-used", null), HandbookPageInventoryPatch.OneForAll(1, "not-used", null)); }
        finally { MF.Config.ShareHandbookPageInventory = true; }
    }

    [Fact]
    public void The_list_of_sent_chunks_is_emptied()
    {
        var list = new FastList<string> { "a", "b" };
        var elements = AccessTools.Field(typeof(FastList<string>), "elements");
        SentChunksPatch.Forget(list, elements, AccessTools.Method(typeof(FastList<string>), "Clear"));
        Assert.All((string?[])elements.GetValue(list)!, Assert.Null);
        Assert.Equal(0, list.Count);
        list.Add("c");
        Assert.Equal("c", list[0]);
    }

    // Chunk meshes

    static MeshData Mesh(Random random, int corners, int perCorner)
    {
        var mesh = new MeshData(4000, 6000, false, true, true, true) { CustomInts = new CustomMeshDataPartInt(9000), CustomShorts = random.Next(2) == 0 ? new CustomMeshDataPartShort(9000) : null };
        mesh.CustomInts.InterleaveStride = 8;
        for (int i = 0; i < 9000; i++) mesh.CustomInts.Values[i] = random.Next(); // left over from the chunk before
        for (int i = 0; i < corners; i++)
        {
            mesh.AddVertexWithFlags(random.Next(32), random.Next(32), random.Next(32), 0.5f, 0.25f, random.Next(), random.Next());
            for (int k = 0; k < perCorner; k++) mesh.CustomInts.Add(random.Next());
            mesh.CustomShorts?.Add((short)random.Next(1000));
        }
        for (int i = 0; i < corners / 4 * 6; i++) mesh.AddIndex(random.Next(corners));
        return mesh;
    }

    [Fact]
    public void Freed_memory_can_be_returned_where_the_system_has_a_way()
    {
        bool done = FreedMemory.Return(null);
        if (!OperatingSystem.IsLinux()) Assert.False(done);
    }
}
