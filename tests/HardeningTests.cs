using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Common;
using Vintagestory.GameContent;
using Vintagestory.Server;
using Vintagestory.ServerMods;
using Vintagestory.ServerMods.NoObf;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Things that could damage a world if they went wrong.</summary>
[Collection("config")]
public class HardeningTests
{
    // Block and item search

    static Block NewBlock(int id, string code) => new() { BlockId = id, Code = new AssetLocation(code) };

    static BlockList Blocks(params string[] codes)
    {
        var list = new BlockList((ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain)), 10);
        for (int i = 0; i < codes.Length; i++) list.Add(NewBlock(i, codes[i]));
        return list;
    }

    static void WithSearch(Action test)
    {
        var harmony = new Harmony("mikefix-tests-blocksearch");
        BlockSearchPatch.Apply(harmony);
        try { test(); }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    [Fact]
    public void Blocks_are_found_in_their_new_order_after_the_game_renumbered_them() => WithSearch(() =>
    {
        var blocks = Blocks("game:rock-a", "game:rock-b", "game:soil");
        Block a = blocks[0], b = blocks[1];
        Assert.Equal([a, b], blocks.Search(new AssetLocation("game:rock-*")));
        (a.BlockId, b.BlockId) = (1, 0);
        (blocks[0], blocks[1]) = (b, a);
        Assert.Equal([b, a], blocks.Search(new AssetLocation("game:rock-*")));
    });

    [Fact]
    public void A_block_that_took_the_place_of_another_is_found() => WithSearch(() =>
    {
        var blocks = Blocks("game:rock-a", "game:soil");
        Assert.Empty(blocks.Search(new AssetLocation("game:ore-*")));
        blocks[1] = NewBlock(1, "game:ore-gold");
        Assert.Equal([blocks[1]], blocks.Search(new AssetLocation("game:ore-*")));
        Assert.Empty(blocks.Search(new AssetLocation("game:soi*")));
    });

    [Fact]
    public void Items_are_found_in_their_new_order_after_the_game_renumbered_them() => WithSearch(() =>
    {
        var game = (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain));
        Item a = new() { ItemId = 0, Code = new AssetLocation("game:axe-a") }, b = new() { ItemId = 1, Code = new AssetLocation("game:axe-b") };
        game.Items = [a, b];
        Assert.Equal([a, b], game.SearchItems(new AssetLocation("game:axe-*")));
        (a.ItemId, b.ItemId) = (1, 0);
        (game.Items[0], game.Items[1]) = (b, a);
        Assert.Equal([b, a], game.SearchItems(new AssetLocation("game:axe-*")));
    });

    // Threads

    [Fact]
    public void Nobody_works_on_after_the_callers_own_part_failed()
    {
        for (int round = 0; round < 20; round++)
        {
            int running = 0;
            Assert.Throws<FormatException>(() => Threads.For(8, _ =>
            {
                Interlocked.Increment(ref running);
                Thread.Sleep(5);
                Interlocked.Decrement(ref running);
            }, () => { Thread.Sleep(2); throw new FormatException(); }));
            Assert.Equal(0, Volatile.Read(ref running));
        }
    }

    // Types

    static int failures;

    static void FailOnce(AssetLocation fullcode)
    {
        if (fullcode.Path == "thing-b" && Interlocked.Decrement(ref failures) == 0) throw new FormatException("once");
    }

    [Fact]
    public void If_one_variant_cannot_be_made_the_game_makes_the_whole_type_itself()
    {
        var harmony = new Harmony("mikefix-tests-types");
        bool before = MF.Config.CreateInParallel;
        MF.Config.CreateInParallel = false;
        try
        {
            TypeLoadingPatch.Apply(harmony);
            harmony.Patch(AccessTools.Method(typeof(BlockType), "CreateAndPopulate"), prefix: new HarmonyMethod(typeof(HardeningTests), nameof(FailOnce)));
            foreach (int fail in new[] { 0, 1 })
            {
                failures = fail;
                var type = new BlockType
                {
                    Code = new AssetLocation("game:thing"),
                    VariantGroups = [new RegistryObjectVariantGroup { Code = "kind", States = ["a", "b", "c"] }],
                    jsonObject = JObject.Parse("""{ "code": "thing", "resistance": 3 }"""),
                };
                var types = new List<RegistryObjectType>();
                AccessTools.Method(typeof(ModRegistryObjectTypeLoader), "GatherVariantsAndPopulate").Invoke(new ModRegistryObjectTypeLoader(), [type, types]);
                Assert.Equal(["thing-a", "thing-b", "thing-c"], types.Select(t => t.Code.Path));
            }
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            MF.Config.CreateInParallel = before;
        }
    }

    // Structures

    [Fact]
    public void A_structure_gives_back_its_spare_room_as_soon_as_it_was_packed()
    {
        var harmony = new Harmony("mikefix-tests-schematics");
        SchematicsPatch.Apply(harmony);
        try
        {
            var structure = new BlockSchematic { BlockIds = new(100), Indices = new(100), DecorIds = new(100), DecorIndices = new(100), Entities = new(100), BlockEntities = new(100) };
            structure.BlockEntitiesUnpacked[new BlockPos(1, 2, 3)] = "chest";
            Assert.True(structure.Pack(null, new BlockPos(0)));
            Assert.Equal("chest", structure.BlockEntities.Values.Single());
            Assert.Equal(0, structure.Indices.Capacity);
            Assert.Equal(0, structure.BlockIds.Capacity);
            Assert.InRange(structure.BlockEntities.EnsureCapacity(0), 1, 10);
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    // Patches

    static void Harmless() { }
    static bool Replacing() => true;
    static int Unlisted() => 3;
    static IEnumerable<CodeInstruction> Rewriting(IEnumerable<CodeInstruction> code) => code;

    static class MissesAField
    {
        static readonly AccessTools.FieldRef<List<int>, string> gone = AccessTools.FieldRefAccess<List<int>, string>("_size");
        public static void Postfix() => gone(null!);
        public static void Nothing() { }
    }

    /// <summary>Otherwise it would only be noticed in the middle of the game, by the thread that comes across it first.</summary>
    [Fact]
    public void A_feature_that_misses_a_field_of_the_game_is_off_from_the_start()
    {
        var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
        var target = AccessTools.Method(typeof(MissesAField), nameof(MissesAField.Nothing));
        Assert.False(Patches.Try(new Harmony("mikefix-tests-field"), log, "field", (own, _) => own.Patch(target, postfix: new HarmonyMethod(typeof(MissesAField), nameof(MissesAField.Postfix)))));
        Assert.Empty(Harmony.GetPatchInfo(target)?.Owners ?? new List<string>().AsReadOnly());
    }

    [Fact]
    public void A_feature_that_fails_half_way_leaves_nothing_behind()
    {
        var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
        var target = AccessTools.Method(typeof(HardeningTests), nameof(Unlisted));
        Assert.False(Patches.Try(new Harmony("mikefix-tests-half"), log, "half", (own, _) =>
        {
            own.Patch(target, prefix: new HarmonyMethod(typeof(HardeningTests), nameof(Harmless)));
            throw new MissingMethodException("the second one");
        }));
        Assert.Empty(Harmony.GetPatchInfo(target)?.Owners.ToList() ?? []);
    }

    [Fact]
    public void A_feature_is_off_if_the_game_has_other_code_than_it_replaces()
    {
        var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
        // never replaced by MikeFix, so not in its list
        var target = AccessTools.Method(typeof(AssetLocation), nameof(AssetLocation.ToShortString));
        Assert.False(KnownCode.Knows(target));
        Assert.False(new GameMethod("SpeedUpCrafting", target).IsUnchanged);
        Assert.False(Patches.Try(new Harmony("mikefix-tests-other"), log, "other", (own, _) => own.Patch(target, prefix: new HarmonyMethod(typeof(HardeningTests), nameof(Replacing)))));
        Assert.Empty(Harmony.GetPatchInfo(target)?.Owners.ToList() ?? []);
        Assert.False(Patches.Try(new Harmony("mikefix-tests-other"), log, "other", (own, _) => own.Patch(target, transpiler: new HarmonyMethod(typeof(HardeningTests), nameof(Rewriting)))));
        Assert.Empty(Harmony.GetPatchInfo(target)?.Owners.ToList() ?? []);
    }

    [Theory]
    [InlineData("Mod.dll", false)]
    [InlineData("src/Mod.cs", false)]
    [InlineData("native/lib.dll", false)]
    [InlineData("lib/Other.dll", true)]
    [InlineData("deep/down/Old.cs", true)]
    [InlineData("docs/readme.txt", false)]
    public void Mods_with_code_in_the_wrong_folder_are_left_to_the_game(string file, bool wrong)
    {
        var folder = Directory.CreateTempSubdirectory("mikefix-mod").FullName;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), "");
            Assert.Equal(wrong, ModLoadingPatch.HasMisplacedCode(folder));
        }
        finally { Directory.Delete(folder, true); }
    }

    // Mods

    [Fact]
    public void Mods_can_be_unpacked_at_the_same_time()
    {
        var folder = Directory.CreateTempSubdirectory("mikefix-zips").FullName;
        var harmony = new Harmony("mikefix-tests-modloading");
        var cached = (System.Collections.IDictionary)AccessTools.Field(typeof(ModLoadingPatch), "unpackFolderCache").GetValue(null)!;
        try
        {
            ModLoadingPatch.Apply(harmony);
            var random = new Random(1);
            var log = DispatchProxy.Create<ILogger, MemorySaversTests.Answers>();
            var files = Enumerable.Range(0, 48).Select(i =>
            {
                var file = Path.Combine(folder, $"mod{i}.zip");
                using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
                using var entry = zip.CreateEntry("modinfo.json", CompressionLevel.NoCompression).Open();
                var bytes = new byte[300_000];
                random.NextBytes(bytes);
                entry.Write(bytes);
                return file;
            }).ToArray();
            for (int round = 0; round < 5; round++)
            {
                var target = Path.Combine(folder, "unpack" + round);
                Threads.For(files.Length, i => ModContainer.CreateIfSourceTypeIsUnderstood(new FileInfo(files[i]), log, false)!.Unpack(target));
                var expected = files.Select(f => Path.GetFileName(f) + "_" + Convert.ToHexString(SHA1.HashData(File.ReadAllBytes(f)))[..12].ToLowerInvariant());
                Assert.Equal(expected.Order(), Directory.GetDirectories(target).Select(Path.GetFileName).Order());
                cached.Clear();
            }
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            cached.Clear();
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Items_are_found_whatever_the_case_like_in_the_game() => WithSearch(() =>
    {
        var game = (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain));
        var knife = new Item { ItemId = 0, Code = new AssetLocation("game", "knife-copper") };
        game.Items = [knife];
        AccessTools.Field(typeof(GameMain), "ItemsByCode").SetValue(game, new Dictionary<AssetLocation, Item> { [knife.Code] = knife });
        Assert.Equal([knife], game.SearchItems(new AssetLocation("game", "Knife-Copper")));
        Assert.Equal([knife], game.SearchItems(new AssetLocation("game", "knife-copper")));
        Assert.Empty(game.SearchItems(new AssetLocation("game", "knife-iron")));
    });

    // Registering

    static void NotThisOne() => throw new InvalidOperationException("refused by a mod");

    [Fact]
    public void An_item_that_a_mod_refuses_leaves_no_gap_behind()
    {
        Harmony ours = new("mikefix-tests-register"), other = new("another-mod-register");
        try
        {
            ObjectCreationPatch.Apply(ours);
            other.Patch(AccessTools.Method(typeof(ServerMain), "RegisterItem", [typeof(Item)]), prefix: new HarmonyMethod(typeof(HardeningTests), nameof(NotThisOne)) { priority = Priority.Last });
            var game = (ServerMain)RuntimeHelpers.GetUninitializedObject(typeof(ServerMain));
            game.Items = new List<Item>();
            AccessTools.Field(typeof(GameMain), "ItemsByCode").SetValue(game, new Dictionary<AssetLocation, Item>());
            var register = AccessTools.Method(typeof(ServerMain), "RegisterItem", [typeof(Item)]);
            Assert.Throws<TargetInvocationException>(() => register.Invoke(game, [new Item { Code = new AssetLocation("game:a") }]));
            Assert.Empty(game.Items);
            other.UnpatchAll(other.Id);
            var item = new Item { Code = new AssetLocation("game:a") };
            register.Invoke(game, [item]);
            Assert.Equal([item], game.Items);
        }
        finally
        {
            other.UnpatchAll(other.Id);
            ours.UnpatchAll(ours.Id);
        }
    }

    // Fixes for other mods

    public class UsesTorches { public List<CollectibleObject>? Found; public void OnLoaded(ICoreAPI api) => Found = api.World.Collectibles; }
    public class UsesSmokables { public List<CollectibleObject>? Found; public void OnLoaded(ICoreAPI api) => Found = api.World.Collectibles; }
    static void Nothing() { }

    [Fact]
    public void Each_mod_keeps_its_own_list_when_another_mod_patches_it_later()
    {
        Harmony ours = new("mikefix-tests-filters"), other = new("another-mod-filters");
        try
        {
            var patch = AccessTools.Method(typeof(ModFixesPatch), "PatchCollectibleFilter");
            var first = AccessTools.Method(typeof(UsesTorches), "OnLoaded");
            // Code that ours wasn't compared with is left to the mod.
            Assert.IsType<NotSupportedException>(Assert.Throws<TargetInvocationException>(() => patch.Invoke(null, [ours, typeof(UsesTorches).FullName, "CachedTorchholders", "0000"])).InnerException);
            Assert.Null(Harmony.GetPatchInfo(first));
            patch.Invoke(null, [ours, typeof(UsesTorches).FullName, "CachedTorchholders", KnownCode.FingerprintWithCalled(first)]);
            patch.Invoke(null, [ours, typeof(UsesSmokables).FullName, "CachedSmokables", KnownCode.FingerprintWithCalled(AccessTools.Method(typeof(UsesSmokables), "OnLoaded"))]);
            other.Patch(first, postfix: new HarmonyMethod(typeof(HardeningTests), nameof(Nothing)));
            Assert.Contains(PatchProcessor.GetCurrentInstructions(first), i => i.operand is MethodInfo { Name: "CachedTorchholders" });
        }
        finally
        {
            other.UnpatchAll(other.Id);
            ours.UnpatchAll(ours.Id);
        }
    }

    static BlockBehaviorDisplay Shelf(int divisions)
    {
        var shelf = new BlockBehaviorDisplay(new Block())
        {
            PlacementSurfaces = [new PlacementSurface { Size = new Size3i(16, 1, 16), VoxelPosition = new Vec3f(0, 8, 0) }],
            SelectionBoxes = [new CuboidfWithId(0f, 0.5f, 0f, 1f, 0.5f, 1f) { Id = "0-0-0" }],
        };
        AccessTools.Field(typeof(BlockBehaviorDisplay), "maxXDivisions").SetValue(shelf, divisions);
        AccessTools.Field(typeof(BlockBehaviorDisplay), "maxZDivisions").SetValue(shelf, divisions);
        return shelf;
    }

    /// <summary>True if the boxes were remembered, so that the mod's own code doesn't run.</summary>
    static bool Remembered(BlockBehaviorDisplay shelf, float angle)
    {
        object?[] args = [shelf, angle, null];
        bool run = (bool)AccessTools.Method(typeof(ModFixesPatch), "W4rd0sGridPrefix").Invoke(null, args)!;
        AccessTools.Method(typeof(ModFixesPatch), "W4rd0sGridPostfix").Invoke(null, [shelf, args[2]]);
        return !run;
    }

    [Fact]
    public void Shelves_only_get_the_boxes_of_equal_shelves_and_their_own_copy()
    {
        const float angle = 12.375f; // used nowhere else, what is remembered is kept
        BlockBehaviorDisplay first = Shelf(2), equal = Shelf(2), finer = Shelf(4);
        Assert.False(Remembered(first, angle));
        first.SelectionBoxes[0].Y1 = 9; // another mod moves the box of this one
        Assert.True(Remembered(equal, angle));
        Assert.Equal((0.5f, "0-0-0"), (equal.SelectionBoxes[0].Y1, equal.SelectionBoxes[0].Id));
        equal.SelectionBoxes[0].Y1 = 9;
        var third = Shelf(2);
        Assert.True(Remembered(third, angle));
        Assert.Equal(0.5f, third.SelectionBoxes[0].Y1);
        Assert.False(Remembered(finer, angle));
    }

    public static class ModCode
    {
        public static int Whole(int a) => Part(a) + new[] { a }.Sum(x => Other(x));
        public static int Whole2(int a) => Part2(a) + new[] { a }.Sum(x => Other(x));
        static int Part(int a) => a + 1;
        static int Part2(int a) => a + 2;
        static int Other(int a) => a * 3;
        public static IEnumerable<int> Many(int a) { yield return Part(a); }
        public static IEnumerable<int> Many2(int a) { yield return Part2(a); }
    }

    [Fact]
    public void A_mods_code_is_only_known_with_everything_it_calls_in_that_mod()
    {
        MethodInfo one = AccessTools.Method(typeof(ModCode), "Whole"), two = AccessTools.Method(typeof(ModCode), "Whole2");
        string print = KnownCode.FingerprintWithCalled(one);
        Assert.True(KnownCode.IsSame(one, "0000", print));
        Assert.False(KnownCode.IsSame(one, "0000"));
        Assert.False(KnownCode.IsSame(two, print));
    }

    /// <summary>The name is all that differs in the methods themselves: what they do is in classes the compiler made.</summary>
    [Fact]
    public void The_code_of_an_iterator_counts()
    {
        var made = new[] { "Many", "Many2" }.Select(n => KnownCode.CalledBy(AccessTools.Method(typeof(ModCode), n)).Select(m => m.Name).ToList()).ToList();
        Assert.Contains("Part", made[0]);
        Assert.Contains("Part2", made[1]);
    }

    // Settings

    [Fact]
    public void Settings_count_even_if_the_file_cannot_be_brought_up_to_date()
    {
        var folder = Directory.CreateTempSubdirectory("mikefix-readonly").FullName;
        var file = Path.Combine(folder, "mikefix.json");
        try
        {
            File.WriteAllText(file, """{ "Fixes": { "ShrinkModIcons": false } }""");
            File.SetUnixFileMode(file, UnixFileMode.UserRead);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.False(ConfigStore.Load(file).ShrinkModIcons);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(folder, true);
        }
    }
}

public class StaticSweeperTests
{
    sealed class World;
    sealed class Holder(object? what) { public object? What = what; }

    static class Registry
    {
        public static readonly Dictionary<string, Holder> ByName = [];
        public static readonly List<Holder> List = [];
        public static readonly HashSet<Holder> Set = [];
        public static readonly Queue<Holder> Mixed = [], AllOld = [];
        public static Holder? Single;
    }

    static class NeverUsed
    {
        public static readonly object Value = Fail();
        static object Fail()
        {
            NeverUsedRan = true;
            throw new InvalidOperationException("there is no world");
        }
    }

    static bool NeverUsedRan;

    static (World World, Holder Old, Holder Own) Fill()
    {
        var world = new World();
        Holder old = new(world), own = new("always needed");
        Registry.ByName.Clear(); Registry.List.Clear(); Registry.Set.Clear(); Registry.Mixed.Clear(); Registry.AllOld.Clear();
        foreach (var holder in new[] { old, own })
        {
            Registry.ByName[holder == old ? "old" : "own"] = holder;
            Registry.List.Add(holder);
            Registry.Set.Add(holder);
            Registry.Mixed.Enqueue(holder);
        }
        Registry.AllOld.Enqueue(old);
        Registry.Single = old;
        return (world, old, own);
    }

    static void Sweep(World world, bool newWorld = false)
    {
        int session = SessionRelease.Session;
        if (newWorld) SessionRelease.Started();
        StaticSweeper.Sweep([typeof(StaticSweeperTests).Assembly], new HashSet<object>(ReferenceEqualityComparer.Instance) { world }, [], clear => SessionRelease.ClearFor(session, clear));
    }

    [Fact]
    public void Only_what_leads_to_the_closed_world_is_taken_out_of_a_mods_collections()
    {
        var (world, _, own) = Fill();
        Sweep(world);
        Assert.Equal(["own"], Registry.ByName.Keys);
        Assert.Equal([own], Registry.List);
        Assert.Equal([own], Registry.Set);
        Assert.Equal(2, Registry.Mixed.Count); // can't take out a single one
        Assert.Empty(Registry.AllOld);
        Assert.Null(Registry.Single);
    }

    [Fact]
    public void Static_constructors_can_be_told_apart()
    {
        Assert.True(StaticConstructors.MayHaveRun(typeof(World))); // has none
        Assert.False(StaticConstructors.MayHaveRun(typeof(Later)));
        GC.KeepAlive(Later.Value);
        Assert.True(StaticConstructors.MayHaveRun(typeof(Later)));
    }

    static class Later { public static readonly object Value = new(); }

    [Fact]
    public void Nothing_is_cleared_once_the_next_world_has_started()
    {
        var (world, old, _) = Fill();
        Sweep(world, newWorld: true);
        Assert.Equal(2, Registry.ByName.Count);
        Assert.Equal(2, Registry.List.Count);
        Assert.Single(Registry.AllOld);
        Assert.Same(old, Registry.Single);
    }

    [Fact]
    public void Code_of_a_mod_that_never_ran_is_not_started_by_the_clean_up()
    {
        var (world, _, _) = Fill();
        Sweep(world);
        Assert.False(NeverUsedRan);
        Assert.Throws<TypeInitializationException>(() => NeverUsed.Value);
        Assert.True(NeverUsedRan);
    }
}
