using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.GameContent;
using Vintagestory.ServerMods;

namespace MikeFix;

/// <summary>What of a structure is only needed while it is being placed, in one compressed piece.</summary>
internal static class StructureContents
{
    /// <summary>The parts that are packed, as they are in a structure at one moment.</summary>
    public sealed record Parts(List<uint>? Indices, List<int>? BlockIds, List<uint>? DecorIndices, List<long>? DecorIds, Dictionary<uint, string>? BlockEntities, List<string>? Entities)
    {
        public static Parts Of(BlockSchematic s) => new(s.Indices, s.BlockIds, s.DecorIndices, s.DecorIds, s.BlockEntities, s.Entities);

        public void PutInto(BlockSchematic s) =>
            (s.Indices, s.BlockIds, s.DecorIndices, s.DecorIds, s.BlockEntities, s.Entities) = (Indices, BlockIds, DecorIndices, DecorIds, BlockEntities, Entities);

        /// <summary>Not null, so that a mod which looks into a packed structure finds nothing instead of crashing.</summary>
        public static Parts Empty() => new([], [], [], [], [], []);

        public bool IsSameAs(Parts o) => ReferenceEquals(Indices, o.Indices) && ReferenceEquals(BlockIds, o.BlockIds) && ReferenceEquals(DecorIndices, o.DecorIndices)
            && ReferenceEquals(DecorIds, o.DecorIds) && ReferenceEquals(BlockEntities, o.BlockEntities) && ReferenceEquals(Entities, o.Entities);

        public int Count => (Indices?.Count ?? 0) + (BlockIds?.Count ?? 0) + (DecorIndices?.Count ?? 0) + (DecorIds?.Count ?? 0) + (BlockEntities?.Count ?? 0) + (Entities?.Count ?? 0);

        /// <summary>About how many bytes these take in memory, without the texts seen before: many structures share theirs.</summary>
        public long Bytes(HashSet<string> seen)
        {
            return 4L * (Indices?.Capacity ?? 0) + 4L * (BlockIds?.Capacity ?? 0) + 4L * (DecorIndices?.Capacity ?? 0) + 8L * (DecorIds?.Capacity ?? 0)
                + (BlockEntities?.Values.Sum(t => 24L + Text(t)) ?? 0) + (Entities?.Sum(t => 8L + Text(t)) ?? 0);

            long Text(string? text) => text != null && seen.Add(text) ? 22L + 2 * text.Length : 0;
        }
    }

    /// <summary>The order of the block entities is kept: the game places them in it, and draws random numbers for each.</summary>
    public static void Write(Parts parts, MemoryStream to)
    {
        using var writer = new BinaryWriter(to, System.Text.Encoding.UTF8, leaveOpen: true);
        // Positions mostly count up, so the steps between them compress far better.
        Numbers(parts.Indices is { } at ? Steps(at) : null);
        Numbers(parts.BlockIds is { } ids ? CollectionsMarshal.AsSpan(ids).ToArray() : null);
        Numbers(parts.DecorIndices is { } decorAt ? Steps(decorAt) : null);
        Numbers(parts.DecorIds is { } decors ? CollectionsMarshal.AsSpan(decors).ToArray() : null);
        Numbers(parts.BlockEntities is { } entities ? Steps([.. entities.Keys]) : null);
        if (parts.BlockEntities != null) foreach (var text in parts.BlockEntities.Values) Text(text);
        writer.Write(parts.Entities?.Count ?? -1);
        if (parts.Entities != null) foreach (var text in parts.Entities) Text(text);

        void Numbers<T>(T[]? numbers) where T : unmanaged
        {
            writer.Write(numbers?.Length ?? -1);
            writer.Write(MemoryMarshal.AsBytes(numbers.AsSpan()));
        }

        void Text(string? text)
        {
            if (text == null) { writer.Write(-1); return; }
            // These are texts of plain characters, one byte is enough for each. The lowest bit says if that is so.
            bool narrow = text.AsSpan().IndexOfAnyExceptInRange('\0', '\u00ff') < 0;
            writer.Write(text.Length << 1 | (narrow ? 1 : 0));
            if (narrow)
            {
                var bytes = ArrayPool<byte>.Shared.Rent(text.Length);
                System.Text.Encoding.Latin1.GetBytes(text, bytes);
                writer.Write(bytes, 0, text.Length);
                ArrayPool<byte>.Shared.Return(bytes);
            }
            else writer.Write(MemoryMarshal.AsBytes(text.AsSpan()));
        }
    }

    public static Parts Read(ReadOnlySpan<byte> from)
    {
        var rest = from;
        var indices = Sums(Numbers<uint>(ref rest));
        var ids = Numbers<int>(ref rest);
        var decorIndices = Sums(Numbers<uint>(ref rest));
        var decorIds = Numbers<long>(ref rest);
        Dictionary<uint, string>? blockEntities = null;
        if (Sums(Numbers<uint>(ref rest)) is { } keys)
        {
            blockEntities = new(keys.Count);
            foreach (var key in keys) blockEntities.Add(key, Text(ref rest)!);
        }
        List<string>? entities = null;
        int count = Number(ref rest);
        if (count >= 0)
        {
            entities = new(count);
            for (int i = 0; i < count; i++) entities.Add(Text(ref rest)!);
        }
        if (rest.Length != 0) throw new InvalidDataException($"{rest.Length} bytes too many in a packed structure");
        return new(indices, ids, decorIndices, decorIds, blockEntities, entities);

        static int Number(ref ReadOnlySpan<byte> rest)
        {
            int number = MemoryMarshal.Read<int>(rest);
            rest = rest[4..];
            return number;
        }

        static List<T>? Numbers<T>(ref ReadOnlySpan<byte> rest) where T : unmanaged
        {
            int count = Number(ref rest);
            if (count < 0) return null;
            int length = count * Unsafe.SizeOf<T>();
            var list = new List<T>(count);
            CollectionsMarshal.SetCount(list, count);
            rest[..length].CopyTo(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(list)));
            rest = rest[length..];
            return list;
        }

        static string? Text(ref ReadOnlySpan<byte> rest)
        {
            int head = Number(ref rest);
            if (head < 0) return null;
            int length = head >> 1, bytes = (head & 1) == 1 ? length : 2 * length;
            var text = (head & 1) == 1 ? System.Text.Encoding.Latin1.GetString(rest[..bytes]) : new string(MemoryMarshal.Cast<byte, char>(rest[..bytes]));
            rest = rest[bytes..];
            return text;
        }
    }

    static uint[] Steps(List<uint> numbers)
    {
        var steps = new uint[numbers.Count];
        uint last = 0;
        for (int i = 0; i < steps.Length; i++) (steps[i], last) = (unchecked(numbers[i] - last), numbers[i]);
        return steps;
    }

    static List<uint>? Sums(List<uint>? steps)
    {
        uint last = 0;
        foreach (ref var number in CollectionsMarshal.AsSpan(steps)) number = last = unchecked(last + number);
        return steps;
    }
}

/// <summary>
/// The game unpacks a structure the first time it considers it for a place, in each direction, and keeps that for as long as the
/// server runs. What only placing needs is compressed here once it hasn't been used for a while, and brought back when it is.
/// Sizes, entrances, connectors and whatever else the game looks at to choose a place stay.
/// </summary>
internal sealed class StructurePacking(ICoreServerAPI api, ILogger logger)
{
    public const string Name = "unused structures";

    readonly ICoreServerAPI sapi = api;
    readonly ILogger log = logger;
    public const int RoundMs = 20_000;
    /// <summary>For how many rounds nobody must have used a structure.</summary>
    const int IdleRounds = 3;

    sealed class State
    {
        public StructurePacking? Owner;
        public byte[]? Packed;
        public int Length;
        public bool WasUnpacked;
        public int Idle;
        public int Uses;
    }

    static readonly ConditionalWeakTable<BlockSchematic, State> states = new();
    static readonly AccessTools.FieldRef<BlockSchematicStructure, Block[,,]?> blocksByPos = AccessTools.FieldRefAccess<BlockSchematicStructure, Block[,,]?>("blocksByPos");
    static readonly AccessTools.FieldRef<BlockSchematicStructure, Dictionary<int, Block>?> fluidsByPos = AccessTools.FieldRefAccess<BlockSchematicStructure, Dictionary<int, Block>?>("FluidBlocksByPos");

    /// <summary>
    /// Held for reading while the game places structures, however long that takes. Everything else that uses one only has the
    /// time of the idle rounds, which is plenty for a command.
    /// </summary>
    static readonly ReaderWriterLockSlim placing = new(LockRecursionPolicy.SupportsRecursion);

    static IEnumerable<MethodBase> Users()
    {
        BindingFlags own = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        string[] names = ["Unpack", "Init", "ClonePacked", "TransformWhilePacked", "LoadMetaInformationAndValidate", "Remap", "Place", "PlaceOnlyBlocks", "PlaceDecors", "PlaceReplacingBlocks",
            "PlaceRespectingBlockLayers", "PlacePartial", "PlaceEntitiesAndBlockEntities", "GetJustPositions", "Pack", "AddArea", "ToJson", "Save", "PasteToMiniDimension"];
        return new[] { typeof(BlockSchematic), typeof(BlockSchematicStructure), typeof(BlockSchematicPartial) }.SelectMany(t => t.GetMethods(own)).Where(m => names.Contains(m.Name));
    }

    static IEnumerable<MethodBase> Placers =>
    [
        AccessTools.Method(typeof(WorldGenStructure), "TryGenerate") ?? throw new MissingMethodException("WorldGenStructure.TryGenerate"),
        AccessTools.Method(typeof(WorldGenVillage), "TryGenerate") ?? throw new MissingMethodException("WorldGenVillage.TryGenerate"),
        AccessTools.Method(typeof(BlockSchematicPartial), nameof(BlockSchematicPartial.PlacePartial)) ?? throw new MissingMethodException("BlockSchematicPartial.PlacePartial"),
    ];

    /// <summary>Only with all patches in place may anything be packed: without them it would never come back.</summary>
    static bool ready;
    static string owner = "";

    /// <summary>
    /// Whether nobody has removed one of the patches since. Then a packed structure would be placed empty, for good.
    /// </summary>
    static bool StillPatched() => ready
        // Without this one, a structure's blocks could be renumbered twice.
        && Harmony.GetPatchInfo(Remap)?.Prefixes.Any(p => p.owner == owner && p.PatchMethod.Name == nameof(BeforeRemap)) == true
        && Users().All(m => Harmony.GetPatchInfo(m)?.Prefixes.Any(p => p.owner == owner && p.PatchMethod.Name == nameof(Use)) == true)
        && Placers.All(m => Harmony.GetPatchInfo(m) is { } info && info.Prefixes.Any(p => p.owner == owner && p.PatchMethod.Name == nameof(BeginPlacing)) && info.Finalizers.Any(p => p.owner == owner));

    static MethodInfo Remap => AccessTools.Method(typeof(BlockSchematic), nameof(BlockSchematic.Remap));

    public static void Apply(Harmony harmony)
    {
        ready = false;
        owner = harmony.Id;
        harmony.Patch(Remap, prefix: new HarmonyMethod(typeof(StructurePacking), nameof(BeforeRemap)));
        foreach (var method in Users()) harmony.Patch(method, prefix: new HarmonyMethod(typeof(StructurePacking), nameof(Use)) { priority = Priority.First });
        foreach (var method in Placers)
        {
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(StructurePacking), nameof(BeginPlacing)) { priority = Priority.First + 1 },
                finalizer: new HarmonyMethod(typeof(StructurePacking), nameof(EndPlacing)));
        }
        ready = true;
    }

    internal static void BeginPlacing(out bool __state)
    {
        __state = MF.Config.PackUnusedStructures;
        if (__state) placing.EnterReadLock();
    }

    internal static void EndPlacing(bool __state)
    {
        if (__state) placing.ExitReadLock();
    }

    static void Use(BlockSchematic __instance)
    {
        if (!states.TryGetValue(__instance, out var state)) return;
        lock (state)
        {
            state.Idle = 0;
            state.Uses++;
            if (state.Packed != null) Restore((BlockSchematicStructure)__instance, state);
        }
    }

    /// <summary>The names are kept while a structure is packed, and have been brought up to date already. Doing so again could follow a second renaming.</summary>
    [ThreadStatic] static bool restoring;
    static bool BeforeRemap() => !restoring;

    static void Restore(BlockSchematicStructure structure, State state)
    {
        long start = Stopwatch.GetTimestamp();
        var buffer = ArrayPool<byte>.Shared.Rent(state.Length);
        try
        {
            if (!BrotliDecoder.TryDecompress(state.Packed, buffer, out int length) || length != state.Length) throw new InvalidDataException($"Could not unpack the structure {structure.FromFile}");
            StructureContents.Read(buffer.AsSpan(0, length)).PutInto(structure);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        state.Packed = null;
        var owner = state.Owner!;
        // The game's own way to fill the table of its blocks. It only does so if there is none.
        if (state.WasUnpacked)
        {
            bool before = restoring;
            restoring = true;
            try { structure.Init(owner.sapi.World.BlockAccessor); }
            finally { restoring = before; }
        }
        Interlocked.Increment(ref owner.restored);
        Interlocked.Add(ref owner.restoreTicks, Stopwatch.GetTimestamp() - start);
    }

    readonly MemoryStream contents = new();
    readonly Dictionary<string, byte[]> known = [];
    readonly HashSet<string> texts = new(ReferenceEqualityComparer.Instance);
    int restored, running;
    long restoreTicks;
    volatile bool stopped;

    public static StructurePacking? Start(ICoreServerAPI sapi, ILogger log)
    {
        if (!ready || !MF.Config.PackUnusedStructures) return null;
        // A ruin placed right after a mod has removed every patch would be empty, and stay so. The next round would notice too late.
        if (!ScopedUnpatchAll.IsOn)
        {
            log.Notification("Not packing unused structures: that is only safe with ScopeGlobalUnpatchAll");
            return null;
        }
        var packing = new StructurePacking(sapi, log);
        sapi.Event.RegisterGameTickListener(_ => packing.StartRound(), RoundMs);
        return packing;
    }

    public void Stop() => stopped = true;

    /// <summary>On the main thread, where commands may load the structures anew, so nobody changes them while they are listed.</summary>
    void StartRound()
    {
        if (stopped || Interlocked.Exchange(ref running, 1) == 1) return;
        HashSet<BlockSchematicStructure> structures;
        try { structures = All(); }
        catch (Exception e)
        {
            stopped = true;
            log.Warning("Stopped packing unused structures: {0}", e);
            return;
        }
        new Thread(() =>
        {
            try { Round(structures); }
            catch (Exception e)
            {
                stopped = true;
                log.Warning("Stopped packing unused structures: {0}", e);
            }
            finally { Volatile.Write(ref running, 0); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "mikefix-structures" }.Start();
    }

    internal void Round(IEnumerable<BlockSchematicStructure> structures)
    {
        if (!StillPatched())
        {
            stopped = true;
            int back = RestoreAll();
            log.Warning("Another mod removed patches that packed structures need. Unpacked all {0:N0} of them, and none are packed any more until the game is started again", back);
            return;
        }
        var sw = Stopwatch.StartNew();
        int packed = 0;
        long before = 0, after = 0;
        foreach (var structure in structures)
        {
            if (stopped) return;
            var state = states.GetValue(structure, _ => new State());
            lock (state)
            {
                state.Owner = this;
                if (state.Packed != null || state.Idle++ < IdleRounds) continue;
            }
            if (Pack(structure, IdleRounds) is not { } bytes) continue;
            packed++;
            before += bytes.Before;
            after += bytes.After;
        }
        contents.SetLength(0);
        contents.Capacity = 0;
        texts.Clear();
        texts.TrimExcess();
        if (packed == 0) return;
        log.Log(reported ? EnumLogType.VerboseDebug : EnumLogType.Notification, "Packed {0:N0} unused structures in {1} ms: {2} -> {3}. Brought back so far: {4:N0} in {5} ms",
            packed, sw.ElapsedMilliseconds, HeapCompactor.Mb(before), HeapCompactor.Mb(after), restored, (long)(Interlocked.Read(ref restoreTicks) * 1000.0 / Stopwatch.Frequency));
        reported = true;
    }

    int RestoreAll()
    {
        int back = 0;
        foreach (var (structure, state) in states)
        {
            lock (state)
            {
                if (state.Packed == null || state.Owner != this) continue;
                Restore((BlockSchematicStructure)structure, state);
                back++;
            }
        }
        return back;
    }

    bool reported;

    /// <summary>
    /// Returns its size before and after, or null if it was used in the meantime. The slow part holds nobody up: it only reads, and
    /// what it read counts only if nobody has used the structure since.
    /// </summary>
    internal (long Before, long After)? Pack(BlockSchematicStructure structure, int idleRounds = 0)
    {
        var state = states.GetValue(structure, _ => new State());
        StructureContents.Parts parts;
        int uses, count;
        lock (state)
        {
            state.Owner = this;
            // Looked at together with the uses: somebody may have begun to use it just now.
            if (state.Packed != null || state.Idle < idleRounds) return null;
            (parts, uses) = (StructureContents.Parts.Of(structure), state.Uses);
            count = parts.Count;
        }
        if (count == 0) return null;
        contents.SetLength(0);
        try { StructureContents.Write(parts, contents); }
        catch (Exception) when (Volatile.Read(ref state.Uses) != uses) { return null; } // changed while it was read
        var raw = contents.GetBuffer().AsSpan(0, (int)contents.Length);
        // Until they are used, the directions of a structure are copies of each other. This also finds what was packed before.
        var hash = Convert.ToHexString(SHA256.HashData(raw));
        bool isNew = !known.TryGetValue(hash, out var packed);
        if (isNew) known[hash] = packed = Compress(raw);

        if (!placing.TryEnterWriteLock(100)) return null;
        try
        {
            lock (state)
            {
                if (state.Uses != uses || !parts.IsSameAs(StructureContents.Parts.Of(structure)) || parts.Count != count) return null;
                var blocks = blocksByPos(structure);
                long before = parts.Bytes(texts) + 8L * (blocks?.Length ?? 0);
                (state.Packed, state.Length, state.WasUnpacked) = (packed, raw.Length, blocks != null);
                StructureContents.Parts.Empty().PutInto(structure);
                blocksByPos(structure) = null;
                fluidsByPos(structure) = null;
                return (before, isNew ? packed!.Length : 0);
            }
        }
        finally { placing.ExitWriteLock(); }
    }

    static byte[] Compress(ReadOnlySpan<byte> raw)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(raw.Length));
        try
        {
            if (!BrotliEncoder.TryCompress(raw, buffer, out int length, quality: 5, window: 22)) throw new InvalidDataException("Could not compress a structure");
            return buffer.AsSpan(0, length).ToArray();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    static readonly FieldInfo? structuresConfig = AccessTools.Field(typeof(GenStructures), "scfg"), storySchematic = AccessTools.Field(typeof(WorldGenStoryStructure), "schematicData");

    /// <summary>
    /// The structures the game itself generates from, looked up each time because a command can load them anew. Only its own
    /// kinds: what a mod loads for itself, or adds to them, is not touched.
    /// </summary>
    HashSet<BlockSchematicStructure> All()
    {
        var all = new HashSet<BlockSchematicStructure>(ReferenceEqualityComparer.Instance);
        void Add(IEnumerable<BlockSchematicStructure?>? some)
        {
            foreach (var one in some ?? [])
            {
                if (one != null && (one.GetType() == typeof(BlockSchematicStructure) || one.GetType() == typeof(BlockSchematicPartial))) all.Add(one);
            }
        }
        void AddDungeon(TiledDungeon? dungeon)
        {
            if (dungeon == null) return;
            Add(dungeon.Start);
            Add(dungeon.Surface);
            foreach (var turned in dungeon.EndSchematics ?? []) Add(turned);
            foreach (var tile in dungeon.TilesByCode?.Values.ToArray() ?? [])
            {
                foreach (var turned in tile.ResolvedSchematics ?? []) Add(turned);
            }
            AddDungeon(dungeon.StairCase);
        }
        var mods = sapi.ModLoader;
        if (mods.GetModSystem<GenStructures>() is { } structures && structuresConfig?.GetValue(structures) is WorldGenStructuresConfig { LoadedSchematicsCache: { } cache })
        {
            foreach (var turned in cache.Values.ToArray()) Add(turned);
        }
        foreach (var story in mods.GetModSystem<GenStoryStructures>()?.scfg?.Structures ?? []) Add([storySchematic?.GetValue(story) as BlockSchematicStructure]);
        foreach (var dungeon in mods.GetModSystem<ModSystemTiledDungeons>()?.Tcfg?.MaybeDungeons ?? []) AddDungeon(dungeon);
        return all;
    }
}
