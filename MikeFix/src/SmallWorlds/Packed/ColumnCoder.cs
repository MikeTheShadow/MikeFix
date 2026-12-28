using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>How often each choice was made, for learning. Like <see cref="ColumnTables"/>, but one row for each surrounding.</summary>
internal sealed class ColumnCounts
{
    public readonly long[][] Voxels = [new long[ColumnTables.Contexts * 8], new long[ColumnTables.Contexts * 8]], Groups = [new long[ColumnTables.GroupRows * 16], new long[ColumnTables.GroupRows * 16]],
        Layers = [new long[ColumnTables.LayerRows * 16], new long[ColumnTables.LayerRows * 16]];
    public readonly long[] Maps = new long[ColumnTables.MapRows * 16];
}

/// <summary>
/// Blocks, light and maps as one row of small choices, each guessed from what is known already: the same as below, as beside, as behind, and so on. The better
/// the guess, the less room a choice takes. Packing, unpacking and counting go through the same code, so they can't disagree about the surroundings.
///
/// The bytes are the same on every processor: the vector commands used here exist everywhere, only slower. One instance for each thread.
/// </summary>
internal sealed class ColumnCoder(ColumnTables tables)
{
    const int MostSteps = 1 << 22, FirstSteps = 1 << 16, Head = 8;
    const uint Lowest = 1 << 16;
    const byte None = 255;

    uint[] steps = new uint[FirstSteps];
    readonly Dictionary<uint, byte> places = [];
    readonly uint[] derived = new uint[4 * ColumnParts.Layer];

    /// <summary>How many steps there is room for now.</summary>
    internal int Room => steps.Length;

    interface IWay
    {
        static abstract bool Packs { get; }
        static abstract bool Counts { get; }
    }

    struct Unpacking : IWay
    {
        public static bool Packs => false;
        public static bool Counts => false;
    }

    struct Packing : IWay
    {
        public static bool Packs => true;
        public static bool Counts => false;
    }

    struct Counting : IWay
    {
        public static bool Packs => true;
        public static bool Counts => true;
    }

    /// <summary>
    /// The choices, one after the other. Two states take turns, so that the processor can work on both. When packing, the choices are only collected: this kind of
    /// code has to be written from the end.
    /// </summary>
    ref struct Choices
    {
        public uint State, Other;
        public ReadOnlySpan<byte> Words;
        public int At;
        /// <summary>When packing: the lower limit, and the width less one.</summary>
        public uint[] Steps;
        public int Count;
        public bool Impossible;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Next(uint state)
        {
            State = Other;
            if (state < Lowest)
            {
                // Past the end there are zeros. That it went past it is noticed later.
                uint word = (uint)At + 2 <= (uint)Words.Length ? BinaryPrimitives.ReadUInt16LittleEndian(Words.Slice(At, 2)) : 0u;
                At += 2;
                state = state << 16 | word;
            }
            Other = state;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void Add(uint low, uint width)
        {
            if (Count == Steps.Length && !Grow()) return;
            Steps[Count++] = low << 16 | width - 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        bool Grow()
        {
            if (Steps.Length >= MostSteps) return !(Impossible = true);
            Array.Resize(ref Steps, Steps.Length * 2);
            return true;
        }

        /// <summary>One of up to 8.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Of8<TWay>(ReadOnlySpan<ushort> limits, Span<long> counts, int choice) where TWay : struct, IWay
        {
            if (TWay.Counts)
            {
                counts[choice]++;
                return choice;
            }
            if (TWay.Packs)
            {
                Add(limits[choice], (uint)(limits[choice + 1] - limits[choice]));
                return choice;
            }
            uint x = State & ColumnTables.Scale - 1;
            choice = BitOperations.TrailingZeroCount(Vector128.GreaterThan(Vector128.Create(limits.Slice(1, 8)), Vector128.Create((ushort)x)).ExtractMostSignificantBits() | 1u << 7);
            uint low = limits[choice];
            Next((limits[choice + 1] - low) * (State >> 15) + x - low);
            return choice;
        }

        /// <summary>One of up to 16.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Of16<TWay>(ReadOnlySpan<ushort> limits, Span<long> counts, int choice) where TWay : struct, IWay
        {
            if (TWay.Counts)
            {
                counts[choice]++;
                return choice;
            }
            if (TWay.Packs)
            {
                Add(limits[choice], (uint)(limits[choice + 1] - limits[choice]));
                return choice;
            }
            uint x = State & ColumnTables.Scale - 1;
            choice = BitOperations.TrailingZeroCount(Vector256.GreaterThan(Vector256.Create(limits.Slice(1, 16)), Vector256.Create((ushort)x)).ExtractMostSignificantBits() | 1u << 15);
            uint low = limits[choice];
            Next((limits[choice + 1] - low) * (State >> 15) + x - low);
            return choice;
        }

        /// <summary>A number below <paramref name="count"/>, where each is as likely.</summary>
        public uint Even<TWay>(uint value, int count) where TWay : struct, IWay
        {
            if (TWay.Counts) return value;
            if (count < 2) return 0;
            uint width = ColumnTables.Scale / (uint)count;
            if (TWay.Packs)
            {
                Add(value * width, width);
                return value;
            }
            uint x = State & ColumnTables.Scale - 1;
            value = x / width;
            if (value >= count)
            {
                Impossible = true;
                value = 0;
            }
            Next(width * (State >> 15) + x - value * width);
            return value;
        }

        /// <summary>So many bits, 12 at a time from the highest.</summary>
        public uint Bits<TWay>(uint value, int bits) where TWay : struct, IWay
        {
            uint result = 0;
            while (bits > 0)
            {
                int now = Math.Min(bits, 12);
                bits -= now;
                result = result << now | Even<TWay>(value >> bits & (1u << now) - 1, 1 << now);
            }
            return result;
        }
    }

    // ---- blocks and light

    static uint ClassOf(int kind, uint id) => unchecked(id * 0x9E3779B1u) >> (kind == 1 ? 27 : 24);

    /// <summary>A bit for each quarter of a row that differs.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Quarters(ReadOnlySpan<byte> row, ReadOnlySpan<byte> other)
    {
        var a = MemoryMarshal.Cast<byte, ulong>(row);
        var b = MemoryMarshal.Cast<byte, ulong>(other);
        return (a[0] != b[0] ? 1 : 0) | (a[1] != b[1] ? 2 : 0) | (a[2] != b[2] ? 4 : 0) | (a[3] != b[3] ? 8 : 0);
    }

    /// <summary>The numbers of one list as numbers of another. If a block is in there twice, the first counts.</summary>
    void Translate(ColumnParts.Palette from, ColumnParts.Palette to, Span<byte> translated)
    {
        places.Clear();
        for (int i = 0; i < to.Count; i++) places.TryAdd(to.Ids[i], (byte)i);
        translated.Fill(None);
        for (int i = 0; i < from.Count; i++)
        {
            if (places.TryGetValue(from.Ids[i], out byte place)) translated[i] = place;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static Vector256<byte> Flag(Vector256<byte> one, Vector256<byte> other, byte bit) => Vector256.Equals(one, other) & Vector256.Create(bit);

    /// <summary>The row to the right of each voxel, or to the left. At the edge, the voxel itself.</summary>
    static void Right(ReadOnlySpan<byte> row, Span<byte> to)
    {
        row[1..32].CopyTo(to);
        to[31] = row[31];
    }

    static void Left(ReadOnlySpan<byte> row, Span<byte> to)
    {
        row[..31].CopyTo(to[1..]);
        to[0] = row[0];
    }

    /// <summary>Blocks go upwards, and light downwards, because it comes from above. For light, the blocks are known already.</summary>
    void Volume<TWay>(ref Choices choices, ColumnCounts? counts, ColumnParts parts, int kind) where TWay : struct, IWay
    {
        const int Layer = ColumnParts.Layer;
        Span<byte> none = stackalloc byte[Layer], carried = stackalloc byte[Layer], aboveChunk = stackalloc byte[Layer], air = stackalloc byte[Layer], copy = stackalloc byte[Layer], translated = stackalloc byte[256];
        Span<byte> behindRight = stackalloc byte[32], behindBelowRight = stackalloc byte[32], belowRight = stackalloc byte[32], behindLeft = stackalloc byte[32];
        Span<ushort> flags = stackalloc ushort[32];
        Span<uint> classes = stackalloc uint[256];
        none.Fill(None);
        carried.Fill(None);
        aboveChunk.Fill(None);
        ReadOnlySpan<ushort> voxelLimits = tables.Voxels[kind], groupLimits = tables.Groups[kind], layerLimits = tables.Layers[kind];
        ReadOnlySpan<byte> classOf = tables.Classes[kind];
        Span<long> voxelCounts = TWay.Counts ? counts!.Voxels[kind] : default, groupCounts = TWay.Counts ? counts!.Groups[kind] : default, layerCounts = TWay.Counts ? counts!.Layers[kind] : default;
        ColumnParts.Palette? before = null, blocksBefore = null;
        // The layer that was done before, "below" from here on, in the numbers of the current list.
        ReadOnlySpan<byte> below = none;
        int layersChanged = 0;

        for (int n = 0; n < parts.Height; n++)
        {
            int chunk = kind == 1 ? parts.Height - 1 - n : n;
            ColumnParts.Palette list = parts.Palettes[kind][chunk], blockList = parts.Palettes[0][chunk];
            if (before != null)
            {
                Translate(before, list, translated);
                if (before.Bits == 0) carried.Fill(translated[0]);
                else
                {
                    for (int i = 0; i < Layer; i++) copy[i] = translated[below[i]];
                    copy.CopyTo(carried);
                }
                below = carried;
            }
            byte noBlock = None;
            ReadOnlySpan<byte> blocksAbove = none, blocks = parts.VoxelsOf(0, chunk);
            if (kind == 1)
            {
                for (int i = blockList.Count - 1; i >= 0; i--)
                {
                    if (blockList.Ids[i] == 0) noBlock = (byte)i;
                }
                air.Clear();
                if (list.Bits > 0 && blocksBefore != null)
                {
                    Translate(blocksBefore, blockList, translated);
                    if (blocksBefore.Bits == 0) aboveChunk.Fill(translated[0]);
                    else
                    {
                        var lowest = parts.VoxelsOf(0, chunk + 1)[..Layer];
                        for (int i = 0; i < Layer; i++) aboveChunk[i] = translated[lowest[i]];
                    }
                    blocksAbove = aboveChunk;
                }
                blocksBefore = blockList;
            }
            before = list;
            if (list.Bits == 0) continue;

            for (int i = 0; i < 256; i++) classes[i] = (i < list.Count ? ClassOf(kind, list.Ids[i]) : kind == 1 ? 31u : 255u) << (kind == 1 ? 12 : 9);
            var voxels = parts.VoxelsOf(kind, chunk);
            for (int step = 0; step < 32; step++)
            {
                int y = kind == 1 ? 31 - step : step;
                var layer = voxels.Slice(y * Layer, Layer);
                ReadOnlySpan<byte> blockLayer = none, blockLayerAbove = none;
                if (kind == 1)
                {
                    blockLayer = blockList.Bits > 0 ? blocks.Slice(y * Layer, Layer) : air;
                    blockLayerAbove = step == 0 ? blocksAbove : blockList.Bits > 0 ? blocks.Slice((y + 1) * Layer, Layer) : air;
                }
                int row = layersChanged & 15;
                int changed = choices.Of16<TWay>(layerLimits.Slice(row * ColumnTables.Step16, 17), TWay.Counts ? layerCounts.Slice(row * 16, 16) : default, TWay.Packs && !layer.SequenceEqual(below) ? 1 : 0);
                layersChanged = layersChanged << 1 | changed;
                if (changed == 0)
                {
                    if (!TWay.Packs) below.CopyTo(layer);
                    below = layer;
                    continue;
                }
                int rowBefore = 0;
                for (int z = 0; z < 32; z++)
                {
                    var here = layer.Slice(z * 32, 32);
                    ReadOnlySpan<byte> under = below.Slice(z * 32, 32), behind = z > 0 ? layer.Slice(z * 32 - 32, 32) : none[..32], behindUnder = z > 0 ? below.Slice(z * 32 - 32, 32) : none[..32];
                    row = Quarters(behind, behindUnder) | rowBefore << 5;
                    if (kind == 1 && blockLayer.Slice(z * 32, 32).SequenceEqual(blockLayerAbove.Slice(z * 32, 32))) row |= 16;
                    int differs = choices.Of16<TWay>(groupLimits.Slice(row * ColumnTables.Step16, 17), TWay.Counts ? groupCounts.Slice(row * 16, 16) : default, TWay.Packs ? Quarters(here, under) : 0);
                    rowBefore = differs;
                    if (!TWay.Packs) under.CopyTo(here);
                    if (differs == 0) continue;

                    Right(behind, behindRight);
                    Right(behindUnder, behindBelowRight);
                    Right(under, belowRight);
                    Left(behind, behindLeft);
                    {
                        Vector256<byte> b = Vector256.Create(under), h = Vector256.Create(behind), hb = Vector256.Create(behindUnder), hr = Vector256.Create((ReadOnlySpan<byte>)behindRight), hbr = Vector256.Create((ReadOnlySpan<byte>)behindBelowRight);
                        var (low, high) = Vector256.Widen(Flag(h, hb, 1) | Flag(hr, hbr, 2) | Flag(h, b, 4) | Flag(hr, h, 8) | Flag(hr, b, 16) | Flag(hb, b, 32));
                        low <<= 3;
                        high <<= 3;
                        if (kind == 1)
                        {
                            Vector256<byte> block = Vector256.Create(blockLayer.Slice(z * 32, 32)), above = Vector256.Create(blockLayerAbove.Slice(z * 32, 32)), open = Vector256.Create(noBlock);
                            var (blockLow, blockHigh) = Vector256.Widen(Flag(block, open, 1) | Flag(block, above, 2) | Flag(above, open, 4));
                            low |= blockLow << 9;
                            high |= blockHigh << 9;
                        }
                        low.CopyTo(flags);
                        high.CopyTo(flags[16..]);
                    }
                    for (int quarter = 0; quarter < 4; quarter++)
                    {
                        if ((differs >> quarter & 1) == 0) continue;
                        int first = quarter * 8;
                        uint left = first > 0 ? here[first - 1] : behind[0], leftUnder = first > 0 ? under[first - 1] : behindUnder[0];
                        for (int x = first; x < first + 8; x++)
                        {
                            uint b = under[x], h = behind[x];
                            int around = (int)(classes[(int)b] | flags[x]) | (left == leftUnder ? 1 : 0) | (left == b ? 2 : 0) | (left == h ? 4 : 0);
                            ulong likely = b | left << 8 | h << 16 | (uint)behindRight[x] << 24 | (ulong)(behindUnder[x] | (uint)belowRight[x] << 8 | (uint)behindLeft[x] << 16) << 32;
                            int choice = 0;
                            uint voxel = 0;
                            if (TWay.Packs)
                            {
                                voxel = here[x];
                                while (choice < 7 && (byte)(likely >> 8 * choice) != voxel) choice++;
                            }
                            choice = choices.Of8<TWay>(voxelLimits.Slice(classOf[around] * ColumnTables.Step8, 9), TWay.Counts ? voxelCounts.Slice(around * 8, 8) : default, choice);
                            voxel = choice == 7 ? choices.Even<TWay>(voxel, list.Count) : (byte)(likely >> 8 * choice);
                            if (!TWay.Packs) here[x] = (byte)voxel;
                            left = voxel;
                            leftUnder = b;
                        }
                    }
                }
                below = layer;
            }
            if (!TWay.Packs && (choices.Impossible || choices.At > choices.Words.Length)) throw new PackedDataException("The land is damaged");
        }
    }

    // ---- maps

    /// <summary>What can be read off the blocks: the height that stops rain, the height of the ground, the highest rock and its height.</summary>
    void Derive(ColumnParts parts)
    {
        const int Layer = ColumnParts.Layer, MostLayers = 60;
        Span<byte> missing = stackalloc byte[Layer], marks = stackalloc byte[256];
        missing.Fill(7);
        Array.Clear(derived);
        uint open = ~0u;
        // Not to the ground of the world for one place that has none of it.
        int left = MostLayers;
        for (int chunk = parts.Height - 1; chunk >= 0 && open != 0 && left > 0; chunk--)
        {
            var list = parts.Palettes[0][chunk];
            marks.Clear();
            int any = 0;
            for (int i = 0; i < list.Count; i++) any |= marks[i] = tables.Marks.GetValueOrDefault(list.Ids[i]);
            if (any == 0)
            {
                if (left < MostLayers) left = left > 32 ? left - 32 : 0;
                continue;
            }
            for (int y = 31; y >= 0 && open != 0 && left > 0; y--)
            {
                ReadOnlySpan<byte> layer = list.Bits > 0 ? parts.VoxelsOf(0, chunk).Slice(y * Layer, Layer) : default;
                uint height = (uint)(chunk * 32 + y);
                if (left == MostLayers && !layer.IsEmpty && !layer.ContainsAnyExcept(layer[0]) && marks[layer[0]] == 0) continue;
                left--;
                for (uint rows = open; rows != 0; rows &= rows - 1)
                {
                    int row = BitOperations.TrailingZeroCount(rows), more = 0;
                    for (int i = row * 32; i < row * 32 + 32; i++)
                    {
                        int voxel = layer.IsEmpty ? 0 : layer[i], found = marks[voxel] & missing[i];
                        if (found != 0)
                        {
                            if ((found & 1) != 0) derived[i] = height;
                            if ((found & 2) != 0) derived[Layer + i] = height;
                            if ((found & 4) != 0)
                            {
                                derived[2 * Layer + i] = list.Ids[voxel];
                                derived[3 * Layer + i] = height;
                            }
                            missing[i] &= (byte)~found;
                        }
                        more |= missing[i];
                    }
                    if (more == 0) open &= ~(1u << row);
                }
            }
        }
    }

    /// <summary>How many bits a difference has, for the choices from 9 on.</summary>
    static ReadOnlySpan<int> Wide => [3, 4, 6, 10, 16];

    void Maps<TWay>(ref Choices choices, ColumnCounts? counts, ColumnParts parts) where TWay : struct, IWay
    {
        const int Layer = ColumnParts.Layer;
        Derive(parts);
        for (int map = 0; map < ColumnParts.MapCount; map++)
        {
            var numbers = parts.Maps.AsSpan(map * Layer, Layer);
            int wrong = 0;
            for (int i = 0; i < Layer; i++)
            {
                bool hasLeft = (i & 31) > 0, hasBehind = i >= 32;
                uint w = hasLeft ? numbers[i - 1] : hasBehind ? numbers[i - 32] : 0, n = hasBehind ? numbers[i - 32] : w, nw = hasLeft && hasBehind ? numbers[i - 33] : n;
                uint value = TWay.Packs ? numbers[i] : 0;
                // The first guess: what the blocks say. The rock's height tells how far the sediment on it goes.
                uint guess = map < 3 ? derived[map * Layer + i] : map == 3 ? unchecked(parts.Maps[Layer + i] - derived[3 * Layer + i]) : w;
                uint least = (int)w < (int)n ? w : n, most = (int)w < (int)n ? n : w;
                uint middle = map is 2 or 5 ? w : (int)nw >= (int)most ? least : (int)nw <= (int)least ? most : unchecked(w + n - nw);
                int row = map < 4 ? map * 16 + (wrong & 7 | (w == n ? 8 : 0)) : 64 + (map - 4) * 32 + (int)Math.Min(31ul, (w > nw ? (ulong)w - nw : nw - w) + (n > nw ? n - nw : nw - n));

                int difference = unchecked((int)(value - middle));
                uint size = difference < 0 ? unchecked((uint)-difference) : (uint)difference;
                int choice = 0;
                if (TWay.Packs)
                {
                    choice = value == guess ? 0 : value == w ? 1 : value == n ? 2 : size is >= 1 and <= 3 ? difference < 0 ? 6 - (int)size : 5 + (int)size
                        : size < 8 ? 9 : size < 16 ? 10 : size < 64 ? 11 : size < 1024 ? 12 : size < 65536 ? 13 : 14;
                }
                choice = choices.Of16<TWay>(tables.Maps.AsSpan(row * ColumnTables.Step16, 17), TWay.Counts ? counts!.Maps.AsSpan(row * 16, 16) : default, choice);
                switch (choice)
                {
                    case 0: value = guess; break;
                    case 1: value = w; break;
                    case 2: value = n; break;
                    case < 9: value = unchecked(middle + (uint)(choice < 6 ? choice - 6 : choice - 5)); break;
                    case < 14:
                        size = choices.Bits<TWay>(size, Wide[choice - 9]);
                        bool down = choices.Even<TWay>(difference < 0 ? 1u : 0, 2) != 0;
                        if (!TWay.Packs) value = unchecked(down ? middle - size : middle + size);
                        break;
                    default: value = choices.Bits<TWay>(value, 32); break;
                }
                wrong = wrong << 1 | (choice != 0 ? 1 : 0);
                if (!TWay.Packs) numbers[i] = value;
            }
        }
    }

    // ---- all together

    void All<TWay>(ref Choices choices, ColumnCounts? counts, ColumnParts parts) where TWay : struct, IWay
    {
        Volume<TWay>(ref choices, counts, parts, 0);
        Volume<TWay>(ref choices, counts, parts, 1);
        Maps<TWay>(ref choices, counts, parts);
    }

    /// <summary>Null if it takes too many steps, which only noise does.</summary>
    /// <exception cref="ArgumentException">If a voxel isn't in the list of its chunk</exception>
    public byte[]? Pack(ColumnParts parts)
    {
        ThrowIfImpossible(parts);
        var choices = new Choices { Steps = steps };
        All<Packing>(ref choices, null, parts);
        steps = choices.Steps;
        if (choices.Impossible) return null;

        // Backwards, so that unpacking can go forwards.
        var packed = new byte[Head + choices.Count * 2];
        uint even = Lowest, odd = Lowest;
        int at = packed.Length;
        for (int i = choices.Count - 1; i >= 0; i--)
        {
            uint state = (i & 1) == 0 ? even : odd, width = (steps[i] & 0xFFFF) + 1;
            if (state >= (ulong)width << 17)
            {
                at -= 2;
                BinaryPrimitives.WriteUInt16LittleEndian(packed.AsSpan(at), (ushort)state);
                state >>= 16;
            }
            state = (state / width << 15) + state % width + (steps[i] >> 16);
            if ((i & 1) == 0) even = state;
            else odd = state;
        }
        at -= Head;
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(at), even);
        BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(at + 4), odd);
        return packed[at..];
    }

    static void ThrowIfImpossible(ColumnParts parts)
    {
        for (int kind = 0; kind < 2; kind++)
        for (int chunk = 0; chunk < parts.Height; chunk++)
        {
            if (parts.HasImpossible(kind, chunk)) throw new ArgumentException("A voxel isn't in the list of its chunk", nameof(parts));
        }
    }

    /// <summary>Fills in the voxels of all chunks that have more than 0 bits, and all maps. The height, the lists and the bits have to be there already.</summary>
    /// <exception cref="PackedDataException">If it is damaged</exception>
    public void Unpack(ReadOnlySpan<byte> packed, ColumnParts parts)
    {
        if (packed.Length < Head) throw new PackedDataException("The land is cut off");
        var choices = new Choices { State = BinaryPrimitives.ReadUInt32LittleEndian(packed), Other = BinaryPrimitives.ReadUInt32LittleEndian(packed[4..]), Words = packed, At = Head, Steps = steps };
        if (choices.State < Lowest || choices.Other < Lowest) throw new PackedDataException("The land has an impossible beginning");
        All<Unpacking>(ref choices, null, parts);
        if (choices.Impossible || choices.State != Lowest || choices.Other != Lowest || choices.At != packed.Length) throw new PackedDataException("The land is damaged");
        for (int kind = 0; kind < 2; kind++)
        for (int chunk = 0; chunk < parts.Height; chunk++)
        {
            if (parts.HasImpossible(kind, chunk)) throw new PackedDataException("The land has a block that isn't in its list");
        }
    }

    /// <summary>Only notes which choices it takes.</summary>
    public void Count(ColumnParts parts, ColumnCounts counts)
    {
        ThrowIfImpossible(parts);
        var choices = new Choices { Steps = steps };
        All<Counting>(ref choices, counts, parts);
    }
}
