using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// The light of newly generated land. The game looks up each block, fluid and light value by itself, with a lock around each,
/// dozens of times per block. Here a column is read into plain arrays once, lit there with the same rules, and written back once.
/// The light is the same. Where blocks decide for themselves how much light they let through, the game's own code is used.
/// </summary>
internal static class NewLandLightPatch
{
    static readonly Type api = AccessTools.TypeByName("Vintagestory.Server.WorldAPI");
    static readonly AccessTools.FieldRef<object, ServerMain> serverOf = AccessTools.FieldRefAccess<ServerMain>(api, "server");
    static readonly AccessTools.FieldRef<BlockAccessorWorldGen, ServerMain> serverOfBlocks = AccessTools.FieldRefAccess<BlockAccessorWorldGen, ServerMain>("server");
    static readonly AccessTools.FieldRef<ServerMain, ChunkServerThread> threadOf = AccessTools.FieldRefAccess<ServerMain, ChunkServerThread>("chunkThread");
    static readonly AccessTools.FieldRef<ServerThread, ServerMain> serverOfThread = AccessTools.FieldRefAccess<ServerThread, ServerMain>("server");
    static readonly AccessTools.FieldRef<ChunkServerThread, int> moreThreadsOf = AccessTools.FieldRefAccess<ChunkServerThread, int>("additionalWorldGenThreadsCount");

    static readonly GameCode code = new("New land is lit", () =>
    [
        .. new[] { "SunFloodChunkColumnForWorldGen", "SunFloodChunkColumnNeighboursForWorldGen" }.Select(n => AccessTools.Method(api, n)),
        .. new[] { "Sunlight", "SunlightFlood", "SunLightFloodNeighbourChunks", "SpreadSunLightInColumn", "PlaceBlockLight", "UpdateLightAt",
            "LoadNearbyLightSources", "CollectLightValuesForLightSource", "RecalcBlockLightAtPos" }.Select(n => AccessTools.Method(typeof(ChunkIlluminator), n)),
        AccessTools.Method(typeof(BlockAccessorWorldGen), nameof(BlockAccessorWorldGen.RunScheduledBlockLightUpdates)),
        AccessTools.Method(typeof(WorldChunk), nameof(WorldChunk.GetLightAbsorptionAt)),
        .. AccessTools.GetDeclaredMethods(typeof(ChunkData)).Where(m => m.Name is "GetSunlight" or "SetSunlight" or "GetBlocklight" or "SetBlocklight" or "GetSolidBlock" or "GetFluid"),
        .. AccessTools.GetDeclaredMethods(typeof(ColorUtil)).Where(m => m.Name is nameof(ColorUtil.HsvToRgb) or nameof(ColorUtil.Rgb2Hsv)),
    ]);

    [ThreadStatic] static ColumnSunlight? sunlight;
    [ThreadStatic] static LampLight? lamps;
    [ThreadStatic] static BorderLight? border;

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(api, "SunFloodChunkColumnForWorldGen"), prefix: new HarmonyMethod(typeof(NewLandLightPatch), nameof(BeforeSunlight)));
        harmony.Patch(AccessTools.Method(typeof(ChunkIlluminator), nameof(ChunkIlluminator.SunLightFloodNeighbourChunks)), prefix: new HarmonyMethod(typeof(NewLandLightPatch), nameof(BeforeBorders)));
        harmony.Patch(AccessTools.Method(typeof(BlockAccessorWorldGen), nameof(BlockAccessorWorldGen.RunScheduledBlockLightUpdates)), prefix: new HarmonyMethod(typeof(NewLandLightPatch), nameof(BeforeLamps)));
    }

    /// <summary>With several generation threads, the columns around one may be worked on at the same time.</summary>
    static bool Usable(ServerMain server) =>
        MF.Config.SpeedUpNewLandLight && moreThreadsOf(threadOf(server)) == 0 && code.IsUnchanged(server.Api);

    /// <summary>
    /// Whether a column this near is finished. The main thread has it then, and may pack it or change it at any time. Newly made
    /// columns are never finished this close to one that is still being lit, but saved ones may be, where land beside them is missing.
    /// </summary>
    static bool FinishedNear(ServerMain server, int chunkX, int chunkZ, int far)
    {
        var thread = threadOf(server);
        for (int x = chunkX - far; x <= chunkX + far; x++)
        {
            for (int z = chunkZ - far; z <= chunkZ + far; z++)
            {
                if (x >= 0 && z >= 0 && thread.GetChunkRequestAtPos(x * 32, z * 32)?.CurrentIncompletePass >= EnumWorldGenPass.Done) return true;
            }
        }
        return false;
    }

    static bool BeforeSunlight(object __instance, IWorldChunk[] chunks)
    {
        var server = serverOf(__instance);
        // A mod may also ask for loaded land to be lit.
        return !Usable(server) || chunks[0].MapChunk is not ServerMapChunk { CurrentIncompletePass: < EnumWorldGenPass.Done } || !(sunlight ??= new()).Light(chunks, (IList<Block>)server.Blocks, server.SunBrightness);
    }

    static bool BeforeBorders(ChunkIlluminator __instance, IWorldChunk[] curChunks, int chunkX, int chunkY, int chunkZ, int dimension, IChunkProvider ___chunkProvider, ref byte __result)
    {
        // The same class also serves loaded land and the client.
        if (___chunkProvider is not ChunkServerThread thread || dimension != 0 || curChunks[0].MapChunk is not ServerMapChunk { CurrentIncompletePass: < EnumWorldGenPass.Done } || !Usable(serverOfThread(thread)) || FinishedNear(serverOfThread(thread), chunkX, chunkZ, 1)) return true;
        __result = (border ??= new()).Flood(__instance, thread, curChunks, (IList<Block>)serverOfThread(thread).Blocks, chunkX, chunkY, chunkZ);
        return false;
    }

    static bool BeforeLamps(BlockAccessorWorldGen __instance, int chunkx, int chunkz)
    {
        var server = serverOfBlocks(__instance);
        if (!Usable(server) || __instance.GetMapChunk(chunkx, chunkz) is not ServerMapChunk map) return true;
        if (map.ScheduledBlockLightUpdates is not { Count: > 0 } updates || FinishedNear(server, chunkx, chunkz, LampLight.Far)) return true;
        (lamps ??= new()).Light(server, __instance, updates);
        map.ScheduledBlockLightUpdates = null;
        return false;
    }
}

/// <summary>How much light blocks let through, for whole chunks at a time.</summary>
internal static class Absorption
{
    /// <summary>More than the brightest light, so what it stops is the same as with any higher number.</summary>
    public const byte Opaque = 32;
    /// <summary>Marks a block that has to be asked, at its place.</summary>
    public const byte Ask = 255;

    /// <summary>For each world by itself, as the next one may have other mods.</summary>
    static readonly ConditionalWeakTable<IList<Block>, ConcurrentDictionary<Type, bool>> plain = new();

    static bool IsPlain(ConcurrentDictionary<Type, bool> plain, Type type, Type[] parameters, params Type[] known) => plain.GetOrAdd(type, t =>
    {
        // An override may call the method it replaces, and a mod may have patched either. Seen from a class that only inherits it,
        // the same method counts as a different one, for which no patches are known.
        for (var method = AccessTools.Method(t, "GetLightAbsorption", parameters); method != null; method = AccessTools.Method(method.DeclaringType!.BaseType, "GetLightAbsorption", parameters))
        {
            if (Array.IndexOf(known, method.DeclaringType) < 0) return false;
            if (Harmony.GetPatchInfo(method.GetDeclaredMember()) != null)
            {
                StepAside.NotePatched(nameof(MikeFixConfig.SpeedUpNewLandLight), method.GetDeclaredMember());
                return false;
            }
            if (method.GetBaseDefinition().DeclaringType == method.DeclaringType) return true;
        }
        return false;
    });

    /// <summary>Whether the block has code of its own for this, or a mod has changed the game's.</summary>
    static bool Decides(ConcurrentDictionary<Type, bool> plain, Block block)
    {
        if (!IsPlain(plain, block.GetType(), [typeof(IWorldChunk), typeof(BlockPos)], typeof(Block), typeof(BlockGeneric))) return true;
        if (block is not BlockGeneric) return false; // others don't ask their behaviors
        foreach (var behavior in block.BlockBehaviors)
        {
            if (behavior is StrongBlockBehavior && !IsPlain(plain, behavior.GetType(), [typeof(IWorldChunk), typeof(BlockPos), typeof(EnumHandling).MakeByRefType()], typeof(StrongBlockBehavior))) return true;
        }
        return false;
    }

    static byte Of(Block block) => block.LightAbsorption < 0 ? Ask : (byte)Math.Min(block.LightAbsorption, Opaque);

    /// <summary>
    /// As WorldChunk.GetLightAbsorptionAt, for all blocks of a chunk. Returns whether there are any that have to be asked.
    /// </summary>
    public static bool Read(ChunkData data, IList<Block> blocks, Span<byte> target, ref byte[] spare)
    {
        var plain = Absorption.plain.GetValue(blocks, _ => new());
        bool ask = Layer(data.blocksLayer, target, solid: true);
        if (data.fluidsLayer is not { palette: not null } fluids) return ask;
        if (spare.Length < target.Length) spare = new byte[target.Length];
        var other = spare.AsSpan(0, target.Length);
        ask |= Layer(fluids, other, solid: false);
        var a = MemoryMarshal.Cast<byte, Vector<byte>>(target);
        var b = MemoryMarshal.Cast<byte, Vector<byte>>(other);
        for (int i = 0; i < a.Length; i++) a[i] = Vector.Max(a[i], b[i]);
        return ask;

        bool Layer(ChunkDataLayer? layer, Span<byte> to, bool solid)
        {
            if (layer == null) { to.Clear(); return false; }
            ref var guard = ref layer.readWriteLock; // a struct: a copy would lock nothing
            guard.AcquireReadLock();
            try
            {
                if (layer.palette is not { } palette || PackedLayer.Bits(layer) is not (> 0 and var bits)) { to.Clear(); return false; }
                Span<byte> table = bits <= 8 ? stackalloc byte[256] : new byte[1 << bits];
                bool any = false;
                int count = Math.Min(layer.paletteCount, palette.Length);
                for (int i = 0; i < count; i++)
                {
                    if (solid && palette[i] == 0) continue; // then only the fluid counts
                    var block = blocks[palette[i]];
                    table[i] = solid && Decides(plain, block) ? Ask : Of(block);
                    any |= table[i] == Ask;
                }
                PackedLayer.Read(layer, bits, table, to);
                return any;
            }
            finally { guard.ReleaseReadLock(); }
        }
    }
}

/// <summary>
/// The game stores a number for each block of a chunk, spread over planes: one bit per block, 32 blocks along x per int. The
/// number is a position in a list of values, the palette. This reads and writes all of them at once.
/// </summary>
internal static class PackedLayer
{
    public const int Cells = 32 * 32 * 32, Words = 32 * 32;

    static readonly AccessTools.FieldRef<ChunkDataLayer, int[][]?> planesOf = AccessTools.FieldRefAccess<ChunkDataLayer, int[][]?>("dataBits");
    static readonly AccessTools.FieldRef<ChunkDataLayer, int> bitsOf = AccessTools.FieldRefAccess<ChunkDataLayer, int>("bitsize");
    static readonly AccessTools.FieldRef<ChunkDataLayer, ChunkDataPool> poolOf = AccessTools.FieldRefAccess<ChunkDataLayer, ChunkDataPool>("pool");
    static readonly System.Func<ChunkDataLayer, int, System.Func<int, int>> reader =
        AccessTools.MethodDelegate<System.Func<ChunkDataLayer, int, System.Func<int, int>>>(AccessTools.Method(typeof(ChunkDataLayer), "selectDelegate"));
    static readonly System.Func<ChunkDataPool, int[]> newPlane =
        AccessTools.MethodDelegate<System.Func<ChunkDataPool, int[]>>(AccessTools.Method(typeof(ChunkDataPool), "NewData_NoClear"));

    public static int Bits(ChunkDataLayer layer) => bitsOf(layer);

    public static int[][] Planes(ChunkDataLayer layer) => planesOf(layer)!;

    /// <summary>Writes table[number] of each block.</summary>
    public static void Read(ChunkDataLayer layer, int bits, ReadOnlySpan<byte> table, Span<byte> target)
    {
        var planes = planesOf(layer)!;
        Span<int> row = stackalloc int[bits];
        for (int word = 0; word < Words; word++)
        {
            int all = 0;
            bool same = true;
            for (int b = 0; b < bits; b++)
            {
                int w = row[b] = planes[b][word];
                if (w == -1) all |= 1 << b;
                else if (w != 0) same = false;
            }
            var cells = target.Slice(word * 32, 32);
            if (same) cells.Fill(table[all]);
            else if (bits <= 8)
            {
                for (int x = 0; x < 32; x += 8)
                {
                    ulong numbers = 0;
                    for (int b = 0; b < row.Length; b++) numbers |= Spread((byte)(row[b] >> x)) << b;
                    for (int i = 0; i < 8; i++, numbers >>= 8) cells[x + i] = table[(byte)numbers];
                }
            }
            else
            {
                for (int x = 0; x < 32; x++)
                {
                    int number = 0;
                    for (int b = row.Length - 1; b >= 0; b--) number = number << 1 | ((row[b] >> x) & 1);
                    cells[x] = table[number];
                }
            }
        }
    }

    /// <summary>A new layer with these numbers, each below palette.Count, which begins with 0 as all of the game's do.</summary>
    public static ChunkDataLayer Write(ChunkDataPool pool, ReadOnlySpan<byte> numbers, List<int> palette)
    {
        int bits = 32 - BitOperations.LeadingZeroCount((uint)(palette.Count - 1));
        var planes = Pack(pool, numbers, bits);
        var layer = new ChunkDataLayer(pool);
        var values = new int[1 << bits];
        palette.CopyTo(values);
        Fill(layer, planes, bits, values, palette.Count);
        return layer;
    }

    /// <summary>The same for blocks.</summary>
    /// <param name="minBits">The game never goes back to fewer bits, so a layer that takes the place of another has to have at least as many.</param>
    internal static BlockChunkDataLayer WriteBlocks(ChunkDataPool pool, ReadOnlySpan<byte> numbers, ReadOnlySpan<int> palette, int minBits = 1)
    {
        int bits = Math.Max(minBits, 32 - BitOperations.LeadingZeroCount((uint)Math.Max(1, palette.Length - 1)));
        var planes = Pack(pool, numbers, bits);
        var layer = new BlockChunkDataLayer(pool);
        var values = new int[1 << bits];
        palette.CopyTo(values);
        Fill(layer, planes, bits, values, palette.Length);
        return layer;
    }

    /// <summary>Room for 15 planes, as the game expects, with the numbers in the first ones.</summary>
    static int[][] Pack(ChunkDataPool pool, ReadOnlySpan<byte> numbers, int bits)
    {
        var planes = new int[15][];
        for (int b = 0; b < bits; b++) planes[b] = newPlane(pool);
        for (int word = 0; word < Words; word++)
        {
            var cells = MemoryMarshal.Cast<byte, ulong>(numbers.Slice(word * 32, 32));
            ulong first = (cells[0] & 0xFF) * 0x0101010101010101UL;
            if (cells[0] == first && cells[1] == first && cells[2] == first && cells[3] == first)
            {
                for (int b = 0; b < bits; b++) planes[b][word] = -(int)(first >> b & 1);
                continue;
            }
            for (int b = 0; b < bits; b++)
            {
                planes[b][word] = (int)(Gather(cells[0] >> b) | Gather(cells[1] >> b) << 8 | Gather(cells[2] >> b) << 16 | Gather(cells[3] >> b) << 24);
            }
        }
        return planes;
    }

    /// <summary>Gives a new layer its contents.</summary>
    /// <param name="planes">Room for 15, as the game expects, of which the first ones are used.</param>
    /// <param name="palette">As long as there are numbers with so many bits.</param>
    public static void Fill(ChunkDataLayer layer, int[][] planes, int bits, int[] palette, int count)
    {
        planesOf(layer) = planes;
        layer.palette = palette;
        layer.paletteCount = count;
        layer.Get = reader(layer, bits); // also sets the short cuts to the first planes
        bitsOf(layer) = bits;
    }

    /// <summary>Room for one bit of each block. Whatever was in it before is still there.</summary>
    public static int[] NewPlane(ChunkDataPool pool) => newPlane(pool);

    public static ChunkDataPool Pool(ChunkDataLayer layer) => poolOf(layer);

    /// <summary>Makes a byte of 0 or 1 out of each bit.</summary>
    static ulong Spread(byte bits) =>
        ((bits * 0x0101010101010101UL & 0x8040201008040201UL) + 0x7F7F7F7F7F7F7F7FUL) >> 7 & 0x0101010101010101UL;

    /// <summary>The lowest bit of each byte.</summary>
    static uint Gather(ulong bytes) => (uint)((bytes & 0x0101010101010101UL) * 0x0102040810204080UL >> 56);
}

/// <summary>WorldAPI.SunFloodChunkColumnForWorldGen, with ChunkIlluminator.Sunlight and SunlightFlood.</summary>
internal sealed class ColumnSunlight
{
    const int Plane = 32 * 32;

    static readonly AccessTools.FieldRef<WorldChunk, ChunkData?> dataOf = AccessTools.FieldRefAccess<WorldChunk, ChunkData?>("chunkdata");
    static readonly AccessTools.FieldRef<ChunkData, ChunkDataPool> poolOf = AccessTools.FieldRefAccess<ChunkData, ChunkDataPool>("pool");

    byte[] absorb = [], sun = [], spare = [];
    readonly byte[] falling = new byte[Plane], numbers = new byte[PackedLayer.Cells];
    int[] queue = new int[1 << 14];
    readonly List<int> palette = [];

    /// <summary>False if the column has something this can't do. Nothing has been changed then.</summary>
    public bool Light(IWorldChunk[] chunks, IList<Block> blocks, int sunBrightness)
    {
        int top = chunks[0].MapChunk.YMax / 32;
        if (top >= chunks.Length - 1 || sunBrightness is < 1 or > 31) return false;
        int height = (top + 1) * 32, cells = height * Plane;
        if (absorb.Length < cells) (absorb, sun) = (new byte[chunks.Length * PackedLayer.Cells], new byte[chunks.Length * PackedLayer.Cells]);
        for (int y = 0; y <= top; y++)
        {
            if (chunks[y] is not WorldChunk chunk) return false;
            chunk.Unpack();
            if (dataOf(chunk) is not { } data) return false;
            // The game would leave sunlight from before in places it doesn't reach. There shouldn't be any yet.
            if (data.lightLayer is { palette: { } old } layer)
            {
                if (layer.paletteCount > 256) return false;
                for (int i = 0; i < layer.paletteCount; i++) if ((old[i] & 31) != 0) return false;
            }
            // The game asks blocks with code of their own at a wrong position in some places, so only it gets the same answers.
            if (Absorption.Read(data, blocks, absorb.AsSpan(y * PackedLayer.Cells, PackedLayer.Cells), ref spare)) return false;
        }

        for (int y = top + 1; y < chunks.Length; y++)
        {
            chunks[y].Unpack();
            chunks[y].Lighting.FillWithSunlight((ushort)sunBrightness);
        }
        int dark = Fall(height, (byte)sunBrightness);
        Spread(height, dark);
        for (int y = 0; y <= top; y++) Store(dataOf((WorldChunk)chunks[y])!, sun.AsSpan(y * PackedLayer.Cells, PackedLayer.Cells));
        return true;
    }

    /// <summary>Straight down, until everything is dark. Returns the height up to which it is.</summary>
    int Fall(int height, byte sunBrightness)
    {
        sun.AsSpan(0, height * Plane).Clear();
        Array.Fill(falling, sunBrightness);
        var now = MemoryMarshal.Cast<byte, Vector<byte>>(falling.AsSpan());
        for (int y = height - 1; y >= 0; y--)
        {
            falling.CopyTo(sun.AsSpan(y * Plane));
            var stops = MemoryMarshal.Cast<byte, Vector<byte>>(absorb.AsSpan(y * Plane, Plane));
            var any = Vector<byte>.Zero;
            for (int i = 0; i < now.Length; i++) any |= now[i] = Vector.Max(now[i], stops[i]) - stops[i];
            if (any == Vector<byte>.Zero) return y;
        }
        return 0;
    }

    /// <summary>
    /// Sideways and around corners. Each block gets the brightest light that any way leads to it, so the order doesn't matter.
    /// </summary>
    void Spread(int height, int dark)
    {
        int head = 0, tail = 0, mask = queue.Length - 1;
        var sun = this.sun;
        var absorb = this.absorb;
        for (int y = height - 1; y >= dark; y--)
        {
            var plane = sun.AsSpan(y * Plane, Plane);
            if (!plane.ContainsAnyExcept(plane[0])) continue; // nothing here is darker than what is next to it
            for (int i = 0; i < Plane; i++)
            {
                int next = plane[i] - absorb[y * Plane + i] - 1;
                if (next <= 0) continue;
                int x = i & 31, z = i >> 5;
                if (x < 31 && plane[i + 1] < next || x > 0 && plane[i - 1] < next || z < 31 && plane[i + 32] < next || z > 0 && plane[i - 32] < next) Add(y * Plane + i);
            }
        }
        int end = height * Plane;
        while (head != tail)
        {
            int at = queue[head];
            head = head + 1 & mask;
            int next = sun[at] - absorb[at] - 1;
            if (next <= 0) continue;
            int x = at & 31, z = at >> 5 & 31;
            if (x > 0) Reach(at - 1, next);
            if (x < 31) Reach(at + 1, next);
            if (z > 0) Reach(at - 32, next);
            if (z < 31) Reach(at + 32, next);
            if (at >= Plane) Reach(at - Plane, next);
            if (at + Plane < end) Reach(at + Plane, next);
        }

        void Reach(int at, int light)
        {
            if (sun[at] >= light) return;
            sun[at] = (byte)light;
            Add(at);
        }

        void Add(int at)
        {
            queue[tail] = at;
            tail = tail + 1 & mask;
            if (tail != head) return;
            var bigger = new int[queue.Length * 2];
            queue.AsSpan(head).CopyTo(bigger);
            queue.AsSpan(0, head).CopyTo(bigger.AsSpan(queue.Length - head));
            (head, tail, queue) = (0, queue.Length, bigger);
            mask = queue.Length - 1;
        }
    }

    /// <summary>Adds the sunlight to the light of lamps that is there already, if any.</summary>
    void Store(ChunkData data, ReadOnlySpan<byte> sun)
    {
        if (!sun.ContainsAnyExcept((byte)0)) return;
        var old = data.lightLayer;
        bool lamps = old is { palette: not null } && PackedLayer.Bits(old) > 0;
        palette.Clear();
        palette.Add(0);
        if (!lamps)
        {
            Span<byte> number = stackalloc byte[32];
            uint seen = 0;
            foreach (var value in sun) seen |= 1u << value;
            for (int value = 1; value < 32; value++)
            {
                if ((seen >> value & 1) == 0) continue;
                number[value] = (byte)palette.Count;
                palette.Add(value);
            }
            for (int i = 0; i < sun.Length; i++) numbers[i] = number[sun[i]];
        }
        else
        {
            Span<byte> same = stackalloc byte[256];
            for (int i = 0; i < same.Length; i++) same[i] = (byte)i;
            PackedLayer.Read(old!, PackedLayer.Bits(old!), same, numbers);
            var number = new short[256 * 32];
            number.AsSpan().Fill(-1);
            number[0] = 0;
            for (int i = 0; i < sun.Length; i++)
            {
                ref var to = ref number[numbers[i] * 32 + sun[i]];
                if (to < 0)
                {
                    if (palette.Count == 256)
                    {
                        // Hardly possible. The game's own way takes any number of different values.
                        for (int k = 0; k < sun.Length; k++) data.SetSunlight(k, sun[k]);
                        return;
                    }
                    to = (short)palette.Count;
                    palette.Add(old!.palette[numbers[i]] | sun[i]);
                }
                numbers[i] = (byte)to;
            }
        }
        var pool = poolOf(data);
        data.lightLayer = PackedLayer.Write(pool, numbers, palette);
        if (old != null) pool.FreeArrays(old);
    }
}

/// <summary>
/// ChunkIlluminator.SunLightFloodNeighbourChunks. Light only crosses the border of two columns where one side is brighter, so
/// first the light on both sides is compared as a whole. Everything else is as in the game: neighbours may be in use elsewhere.
/// </summary>
internal sealed class BorderLight
{
    readonly byte[] here = new byte[1024], there = new byte[1024];
    readonly BlockPos pos = new(0);

    public byte Flood(ChunkIlluminator illuminator, IChunkProvider provider, IWorldChunk[] chunks, IList<Block> blocks, int chunkX, int chunkY, int chunkZ)
    {
        byte touched = 0;
        var toHere = new Stack<FastBlockPos>();
        var toThere = new Stack<FastBlockPos>();
        var others = new IWorldChunk[chunks.Length];
        int baseX = chunkX * 32, baseZ = chunkZ * 32;
        foreach (var side in BlockFacing.HORIZONTALS)
        {
            int dx = side.Normali.X, dz = side.Normali.Z;
            if (!Load(provider, chunks, others, chunkX, chunkZ, dx, dz)) continue;
            int otherX = (chunkX + dx) * 32;
            for (int cy = chunkY; cy >= 0; cy--)
            {
                var chunk = chunks[cy];
                var other = others[cy];
                var light = chunk.Lighting;
                var otherLight = other.Lighting;
                bool any = Face(light, here, dx, dz) | Face(otherLight, there, -dx, -dz);
                if (!any || here.AsSpan().SequenceEqual(there)) continue;
                // The game goes through the lower of the two axes along the border first, from the top: for x, that is x and then y.
                for (int a = 31; a >= 0; a--)
                {
                    for (int b = 31; b >= 0; b--)
                    {
                        var (y, along) = dx != 0 ? (a, b) : (b, a);
                        int sun = here[y * 32 + along], otherSun = there[y * 32 + along];
                        if (sun == otherSun) continue;
                        int x = dx != 0 ? (dx > 0 ? 31 : 0) : along, z = dx != 0 ? along : (dz > 0 ? 31 : 0);
                        int toX = dx != 0 ? 31 - x : x, toZ = dx != 0 ? z : 31 - z;
                        int at = (y * 32 + z) * 32 + x, to = (y * 32 + toZ) * 32 + toX;
                        if (sun > otherSun)
                        {
                            int arrives = sun - 1 - chunk.GetLightAbsorptionAt(at, pos.Set(baseX + x, cy * 32 + y, baseZ + z), blocks);
                            if (arrives <= otherSun - 1) continue;
                            otherLight.SetSunlight(to, arrives);
                            toThere.Push(new FastBlockPos(baseX + toX, cy * 32 + y, baseZ + toZ, 0));
                            touched |= side.Flag;
                        }
                        else
                        {
                            // The position is wrong along z, as in the game. It matters to chiselled blocks.
                            int arrives = otherSun - 1 - other.GetLightAbsorptionAt(to, pos.Set(otherX + toX, cy * 32 + y, otherX + toZ), blocks);
                            if (arrives <= sun - 1) continue;
                            light.SetSunlight(at, arrives);
                            toHere.Push(new FastBlockPos(baseX + x, cy * 32 + y, baseZ + z, 0));
                        }
                    }
                }
            }
            if (toThere.Count > 0)
            {
                illuminator.SpreadSunLightInColumn(toThere, others);
                foreach (var other in others) other.MarkModified();
            }
            if (toHere.Count > 0) illuminator.SpreadSunLightInColumn(toHere, chunks);
        }
        return touched;
    }

    static bool Load(IChunkProvider provider, IWorldChunk[] chunks, IWorldChunk[] others, int chunkX, int chunkZ, int dx, int dz)
    {
        for (int y = 0; y < chunks.Length; y++)
        {
            others[y] = provider.GetChunk(chunkX + dx, y, chunkZ + dz);
            if (others[y] == null)
            {
                if (y != 0) provider.Logger.Error("not full column loaded @{0} {1} {2}, lighting error will probably happen", chunkX, y, chunkZ);
                return false;
            }
            others[y].Unpack();
            chunks[y].Unpack();
        }
        return true;
    }

    /// <summary>The sunlight on one side of a chunk. Returns whether there is any.</summary>
    static bool Face(IChunkLight light, byte[] target, int dx, int dz)
    {
        if (light is not ChunkData { lightLayer: { } layer })
        {
            if (light is ChunkData) { Array.Clear(target); return false; }
            for (int i = 0; i < 1024; i++) target[i] = (byte)light.GetSunlight(Index(i, dx, dz));
            return true;
        }
        ref var guard = ref layer.readWriteLock;
        guard.AcquireReadLock();
        try
        {
            if (layer.palette is not { } palette || PackedLayer.Bits(layer) is not (> 0 and var bits)) { Array.Clear(target); return false; }
            var planes = PackedLayer.Planes(layer);
            for (int i = 0; i < 1024; i++)
            {
                int at = Index(i, dx, dz), word = at >> 5, number = 0;
                for (int b = bits - 1; b >= 0; b--) number = number << 1 | ((planes[b][word] >> at) & 1);
                target[i] = (byte)(palette[number] & 31);
            }
            return true;
        }
        finally { guard.ReleaseReadLock(); }
    }

    static int Index(int i, int dx, int dz) => dx != 0 ? i * 32 + (dx > 0 ? 31 : 0) : ((i >> 5) * 32 + (dz > 0 ? 31 : 0)) * 32 + (i & 31);
}

/// <summary>
/// BlockAccessorWorldGen.RunScheduledBlockLightUpdates, with ChunkIlluminator.PlaceBlockLight: one lamp or block of lava after
/// the other, as in the game, because a place only takes the first 15 lights that reach it. What blocks let through is read once
/// for all of them, and the places a light reaches are kept in plain arrays.
/// </summary>
internal sealed class LampLight
{
    /// <summary>A light and the light of its neighbours may reach two columns far.</summary>
    internal const int Far = 2;
    const int Wide = 2 * Far + 1;
    /// <summary>The game's own limits: how far a light may shine, and how many lights a place takes.</summary>
    const int Brightest = 31, Side = 2 * Brightest + 1, Most = 15;

    static readonly AccessTools.FieldRef<ServerWorldMap, ChunkIlluminator> illuminatorOf = AccessTools.FieldRefAccess<ServerWorldMap, ChunkIlluminator>("chunkIlluminatorWorldGen");
    static readonly AccessTools.FieldRef<ChunkIlluminator, IChunkProvider> providerOf = AccessTools.FieldRefAccess<ChunkIlluminator, IChunkProvider>("chunkProvider");
    static readonly AccessTools.FieldRef<ChunkIlluminator, IBlockAccessor> accessOf = AccessTools.FieldRefAccess<ChunkIlluminator, IBlockAccessor>("readBlockAccess");
    static readonly AccessTools.FieldRef<ChunkIlluminator, IList<Block>> blocksOf = AccessTools.FieldRefAccess<ChunkIlluminator, IList<Block>>("blockTypes");
    static readonly AccessTools.FieldRef<ChunkIlluminator, int> mapXOf = AccessTools.FieldRefAccess<ChunkIlluminator, int>("mapsizex");
    static readonly AccessTools.FieldRef<ChunkIlluminator, int> mapYOf = AccessTools.FieldRefAccess<ChunkIlluminator, int>("mapsizey");
    static readonly AccessTools.FieldRef<ChunkIlluminator, int> mapZOf = AccessTools.FieldRefAccess<ChunkIlluminator, int>("mapsizez");
    // Its marks for places it has been to, so that they needn't be kept twice.
    static readonly AccessTools.FieldRef<ChunkIlluminator, int[]> visitedOf = AccessTools.FieldRefAccess<ChunkIlluminator, int[]>("currentVisited");
    static readonly AccessTools.FieldRef<ChunkIlluminator, int> iterationOf = AccessTools.FieldRefAccess<ChunkIlluminator, int>("iteration");
    static readonly AccessTools.FieldRef<WorldChunk, ChunkData?> dataOf = AccessTools.FieldRefAccess<WorldChunk, ChunkData?>("chunkdata");

    struct Near
    {
        public bool Known, Asks;
        public IWorldChunk? Chunk;
        /// <summary>What the blocks let through, or null as long as no light has come here.</summary>
        public byte[]? Absorb;
    }

    readonly record struct Source(int X, int Y, int Z, byte H, byte S, byte V);

    ChunkIlluminator illuminator = null!;
    IChunkProvider provider = null!;
    IBlockAccessor access = null!;
    IList<Block> blocks = null!;
    int mapX, mapY, mapZ, height, firstX, firstZ;
    Near[] near = [];
    readonly Stack<byte[]> spareAbsorb = new();
    byte[] spare = [];
    readonly List<Source> sources = [];
    readonly BlockPos pos = new(0);
    int[] queue = new int[1 << 12];
    /// <summary>Number of the place within the lists below, plus one, by where it is around the light.</summary>
    int[] slots = [];
    /// <summary>Enough for two blocks of lava. The space for brighter lights isn't kept.</summary>
    const int KeptSlots = 400_000;
    int reach, slotSide, count;
    int[] places = new int[1 << 10];
    byte[] lightCounts = new byte[1 << 10], lights = new byte[(1 << 10) * Most * 3];
    readonly int[] colors = new int[64 * 8 * 32], alone = new int[64 * 8 * 32];

    public LampLight()
    {
        for (int i = 0; i < colors.Length; i++) colors[i] = ColorUtil.HsvToRgb((i >> 8) * 4, (i >> 5 & 7) * 32, (i & 31) * 8);
        Array.Fill(alone, -1);
    }

    public void Light(ServerMain server, IBlockAccessor accessor, List<Vec4i> updates) =>
        Light(illuminatorOf(server.WorldMap), (IList<Block>)server.Blocks, accessor, updates);

    internal void Light(ChunkIlluminator illuminator, IList<Block> placed, IBlockAccessor accessor, List<Vec4i> updates)
    {
        this.illuminator = illuminator;
        (provider, access, blocks) = (providerOf(illuminator), accessOf(illuminator), blocksOf(illuminator));
        (mapX, mapY, mapZ) = (mapXOf(illuminator), mapYOf(illuminator), mapZOf(illuminator));
        height = mapY / 32;
        if (near.Length < Wide * Wide * height) near = new Near[Wide * Wide * height];
        firstX = int.MinValue;
        var at = new BlockPos(0);
        try
        {
            // The same lamp may be noted several times, and each place only takes so many lights.
            foreach (var item in new HashSet<Vec4i>(updates))
            {
                at.SetAndCorrectDimension(item.X, item.Y, item.Z);
                var hsv = placed[item.W].GetLightHsv(accessor, at);
                if (hsv[2] > 0) Place(hsv, at.X, at.InternalY, at.Z);
            }
        }
        finally
        {
            Forget();
            if (slots.Length > KeptSlots) slots = [];
            (this.illuminator, provider, access, blocks) = (null!, null!, null!, null!);
        }
    }

    void Forget()
    {
        foreach (ref var n in near.AsSpan())
        {
            if (n.Absorb != null && spareAbsorb.Count < 32) spareAbsorb.Push(n.Absorb);
            n = default;
        }
    }

    ref Near At(int chunkX, int chunkY, int chunkZ)
    {
        ref var n = ref near[((chunkX - firstX) * Wide + chunkZ - firstZ) * height + chunkY];
        if (!n.Known)
        {
            n.Known = true;
            n.Chunk = provider.GetChunk(chunkX, chunkY, chunkZ);
        }
        return ref n;
    }

    void Place(byte[] hsv, int x, int y, int z)
    {
        if (y < 0)
        {
            illuminator.PlaceBlockLight(hsv, x, y, z);
            return;
        }
        int chunkX = x / 32, chunkY = y / 32, chunkZ = z / 32;
        if (chunkY >= height) return; // the game finds no chunk there either
        if (firstX != chunkX - Far || firstZ != chunkZ - Far)
        {
            if (firstX != int.MinValue) Forget();
            (firstX, firstZ) = (chunkX - Far, chunkZ - Far);
        }
        if (At(chunkX, chunkY, chunkZ).Chunk is not { } chunk) return;
        chunk.Unpack();
        int range = hsv[2];
        chunk.LightPositions.Add((y % 32 * 32 + z % 32) * 32 + x % 32);
        if (!FindSources(x, y, z, range, out int brightest))
        {
            illuminator.PlaceBlockLight(hsv, x, y, z);
            return;
        }
        reach = range + brightest;
        slotSide = 2 * reach + 1;
        if (slots.Length < slotSide * slotSide * slotSide) slots = new int[slotSide * slotSide * slotSide];
        count = 0;
        try
        {
            foreach (var source in sources) Collect(source, x, y, z, range);
            for (int i = 0; i < count; i++) Mix(i, x, y, z);
        }
        finally
        {
            for (int i = 0; i < count; i++) slots[places[i]] = 0;
        }
    }

    /// <summary>LoadNearbyLightSources. False if one is brighter than the game's own code is made for.</summary>
    bool FindSources(int x, int y, int z, int range, out int brightest)
    {
        sources.Clear();
        brightest = 0;
        if (range > Brightest) return false;
        int chunkX = x / 32, chunkY = y / 32, chunkZ = z / 32;
        for (int i = -1; i <= 1; i++)
        {
            for (int j = -1; j <= 1; j++)
            {
                if (chunkY + j < 0 || chunkY + j >= height) continue;
                for (int k = -1; k <= 1; k++)
                {
                    if (At(chunkX + i, chunkY + j, chunkZ + k).Chunk is not { } chunk) continue;
                    chunk.Unpack_ReadOnly();
                    foreach (int light in chunk.LightPositions)
                    {
                        int atX = (chunkX + i) * 32 + light % 32, atY = (chunkY + j) * 32 + light / 1024, atZ = (chunkZ + k) * 32 + light / 32 % 32;
                        var hsv = blocks[chunk.Data[light]].GetLightHsv(access, pos.Set(atX, atY, atZ));
                        if (hsv[2] + range <= Math.Abs(x - atX) + Math.Abs(y - atY) + Math.Abs(z - atZ)) continue;
                        if (hsv[2] > Brightest) return false;
                        brightest = Math.Max(brightest, hsv[2]);
                        sources.Add(new Source(atX, atY, atZ, hsv[0], hsv[1], hsv[2]));
                    }
                }
            }
        }
        return true;
    }

    /// <summary>CollectLightValuesForLightSource: how much of a light arrives at each place around the one being lit.</summary>
    void Collect(Source source, int forX, int forY, int forZ, int range)
    {
        var visited = visitedOf(illuminator);
        int mark = ++iterationOf(illuminator);
        int v = source.V;
        bool nearEdge = source.X < v - 1 || source.Z < v - 1 || source.X >= mapX - v + 1 || source.Z >= mapZ - v + 1;
        int baseX = source.X - Brightest, baseY = source.Y - Brightest, baseZ = source.Z - Brightest;
        int head = 0, tail = 0;
        Add(source.X - forX, source.Y - forY, source.Z - forZ, source.H, source.S, source.V);
        visited[(Brightest * Side + Brightest) * Side + Brightest] = mark;
        queue[tail++] = Brightest | Brightest << 8 | Brightest << 16 | v << 24;
        ReadOnlySpan<sbyte> steps = Steps;
        while (head < tail)
        {
            int packed = queue[head++];
            int inX = packed & 0xFF, inY = packed >> 8 & 0xFF, inZ = packed >> 16 & 0xFF;
            int x = inX + baseX, y = inY + baseY, z = inZ + baseZ;
            int light = (packed >> 24) - Absorbed(x, y, z) - 1;
            if (light <= 0) continue;
            for (int i = 0; i < steps.Length; i += 3)
            {
                int toX = inX + steps[i], toY = inY + steps[i + 1], toZ = inZ + steps[i + 2];
                ref int seen = ref visited[(toY * Side + toZ) * Side + toX];
                if (seen == mark) continue;
                seen = mark;
                x = toX + baseX;
                y = toY + baseY;
                z = toZ + baseZ;
                if (y < 0 || y >= mapY || nearEdge && (x < 0 || z < 0 || x >= mapX || z >= mapZ)) continue;
                if (Math.Abs(x - forX) + Math.Abs(y - forY) + Math.Abs(z - forZ) >= range + light) continue;
                if (tail == queue.Length) Array.Resize(ref queue, queue.Length * 2);
                queue[tail++] = toX | toY << 8 | toZ << 16 | light << 24;
                Add(x - forX, y - forY, z - forZ, source.H, source.S, (byte)light);
            }
        }
    }

    /// <summary>BlockFacing.ALLNORMALI. The order matters: a place keeps the light it is first reached with.</summary>
    static readonly sbyte[] Steps = MakeSteps();

    static sbyte[] MakeSteps()
    {
        var steps = new List<sbyte>();
        foreach (var normal in BlockFacing.ALLNORMALI) steps.AddRange([(sbyte)normal.X, (sbyte)normal.Y, (sbyte)normal.Z]);
        return [.. steps];
    }

    /// <summary>What the block at this place takes from the light. Nothing gets past one that isn't there.</summary>
    int Absorbed(int x, int y, int z)
    {
        ref var n = ref At(x >> 5, y >> 5, z >> 5);
        if (n.Chunk is not { } chunk) return Absorption.Opaque;
        if (n.Absorb == null)
        {
            chunk.Unpack();
            n.Absorb = spareAbsorb.TryPop(out var used) ? used : new byte[PackedLayer.Cells];
            if (chunk is WorldChunk world && dataOf(world) is { } data) n.Asks = Absorption.Read(data, blocks, n.Absorb, ref spare);
            else Array.Fill(n.Absorb, Absorption.Ask);
        }
        int index = ((y & 31) * 32 + (z & 31)) * 32 + (x & 31);
        int absorb = n.Absorb[index];
        return absorb == Absorption.Ask ? chunk.GetLightAbsorptionAt(index, pos.Set(x, y, z), blocks) : absorb;
    }

    void Add(int x, int y, int z, byte h, byte s, byte v)
    {
        int place = ((y + reach) * slotSide + z + reach) * slotSide + x + reach;
        ref int slot = ref slots[place];
        if (slot == 0)
        {
            if (count == places.Length)
            {
                Array.Resize(ref places, count * 2);
                Array.Resize(ref lightCounts, count * 2);
                Array.Resize(ref lights, lights.Length * 2);
            }
            places[count] = place;
            lightCounts[count] = 0;
            slot = ++count;
        }
        ref byte number = ref lightCounts[slot - 1];
        if (number >= Most) return;
        int at = ((slot - 1) * Most + number++) * 3;
        lights[at] = h;
        lights[at + 1] = s;
        lights[at + 2] = v;
    }

    /// <summary>RecalcBlockLightAtPos.</summary>
    void Mix(int number, int forX, int forY, int forZ)
    {
        int place = places[number];
        int x = place % slotSide - reach + forX, z = place / slotSide % slotSide - reach + forZ, y = place / (slotSide * slotSide) - reach + forY;
        if (At(x >> 5, y >> 5, z >> 5).Chunk is not { } chunk) return;
        int index = ((y & 31) * 32 + (z & 31)) * 32 + (x & 31);
        int light = Mixed(lights.AsSpan(number * Most * 3, lightCounts[number] * 3));
        var lighting = chunk.Lighting;
        // Most places keep the light they have.
        if (lighting is ChunkData { lightLayer: { } layer } && layer.Get(index) is var now && now == (now & 0x1F | light)) return;
        lighting.SetBlocklight(index, light);
    }

    int Mixed(ReadOnlySpan<byte> lights)
    {
        int brightest = 0, only = -1;
        float sum = 0f;
        for (int i = 2; i < lights.Length; i += 3)
        {
            brightest = Math.Max(brightest, lights[i]);
            sum += (float)(int)lights[i];
        }
        if (brightest == 0) return 0;
        if (lights.Length == 3 && lights[0] < 64 && lights[1] < 8)
        {
            only = lights[0] << 8 | lights[1] << 5 | lights[2];
            if (alone[only] >= 0) return alone[only];
        }
        float r = 0.5f, g = 0.5f, b = 0.5f;
        for (int i = 0; i < lights.Length; i += 3)
        {
            int h = lights[i], s = lights[i + 1], v = lights[i + 2];
            int color = h < 64 && s < 8 ? colors[h << 8 | s << 5 | v] : ColorUtil.HsvToRgb(h * 4, s * 32, v * 8);
            float part = (float)v / sum;
            r += (float)(color >> 16) * part;
            g += (float)((color >> 8) & 0xFF) * part;
            b += (float)(color & 0xFF) * part;
        }
        int hsv = ColorUtil.Rgb2Hsv(r, g, b);
        int hue = Math.Min((int)((float)(hsv & 0xFF) / 4f + 0.5f), ColorUtil.HueQuantities - 1);
        int saturation = Math.Min((int)((float)((hsv >> 8) & 0xFF) / 32f + 0.5f), ColorUtil.SatQuantities - 1);
        int light = brightest << 5 | hue << 10 | saturation << 16;
        if (only >= 0) alone[only] = light;
        return light;
    }
}
