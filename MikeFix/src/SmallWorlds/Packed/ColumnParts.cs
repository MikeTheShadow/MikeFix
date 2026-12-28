using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>The blocks and lights of a column and the maps of its map chunk, taken apart. Used again and again, so everything in it has to be set each time.</summary>
internal sealed class ColumnParts
{
    public const int MostHeight = 256, Volume = 32 * 32 * 32, Layer = 32 * 32, MapCount = 6, MostKinds = 255;

    /// <summary>What a chunk has of blocks or of lights.</summary>
    public sealed class Palette
    {
        /// <summary>0: all of the chunk is the first kind.</summary>
        public int Bits;
        public int Count = 1;
        public readonly uint[] Ids = new uint[256];
    }

    public int Height { get; private set; }
    /// <summary>First the blocks, then the light, of each chunk from below.</summary>
    public readonly Palette[][] Palettes = [[], []];
    /// <summary>For each place its number in the list of its chunk: chunk, height, z, x. Chunks with 0 bits have none here.</summary>
    public readonly byte[][] Voxels = [[], []];
    /// <summary>Rain, land, rock, sediment, caves, snow: 32 × 32 numbers each.</summary>
    public readonly uint[] Maps = new uint[MapCount * Layer];

    /// <summary>A column of air, without any map. The voxels can hold anything.</summary>
    public void Reset(int height)
    {
        if (height is < 1 or > MostHeight) throw new ArgumentOutOfRangeException(nameof(height));
        Height = height;
        for (int kind = 0; kind < 2; kind++)
        {
            if (Palettes[kind].Length < height) Palettes[kind] = [.. Palettes[kind], .. Enumerable.Range(Palettes[kind].Length, height - Palettes[kind].Length).Select(_ => new Palette())];
            if (Voxels[kind].Length < height * Volume) Voxels[kind] = new byte[height * Volume];
            for (int i = 0; i < height; i++)
            {
                var palette = Palettes[kind][i];
                (palette.Bits, palette.Count, palette.Ids[0]) = (0, 1, 0);
            }
        }
        Array.Clear(Maps);
    }

    public Span<byte> VoxelsOf(int kind, int chunk) => Voxels[kind].AsSpan(chunk * Volume, Volume);

    /// <summary>If a chunk has a voxel that isn't in its list.</summary>
    public bool HasImpossible(int kind, int chunk) =>
        Palettes[kind][chunk] is { Bits: > 0, Count: < 256 } palette && VoxelsOf(kind, chunk).ContainsAnyInRange((byte)palette.Count, byte.MaxValue);

    // ---- the game keeps voxels as planes: 32768 bits for the lowest bit of all numbers, then for the next one

    static readonly ulong[] spread = Enumerable.Range(0, 256).Select(bits => Enumerable.Range(0, 8).Aggregate(0ul, (all, i) => all | (ulong)(bits >> i & 1) << 8 * i)).ToArray();

    public static void FromPlanes(ReadOnlySpan<byte> planes, int bits, Span<byte> voxels)
    {
        var words = MemoryMarshal.Cast<byte, uint>(planes);
        var eights = MemoryMarshal.Cast<byte, ulong>(voxels);
        const int Words = Volume / 32;
        for (int i = 0; i < Words; i++)
        {
            ulong a = 0, b = 0, c = 0, d = 0;
            for (int bit = 0; bit < bits; bit++)
            {
                uint word = words[bit * Words + i];
                a |= spread[word & 255] << bit;
                b |= spread[word >> 8 & 255] << bit;
                c |= spread[word >> 16 & 255] << bit;
                d |= spread[word >> 24] << bit;
            }
            eights[i * 4] = a;
            eights[i * 4 + 1] = b;
            eights[i * 4 + 2] = c;
            eights[i * 4 + 3] = d;
        }
    }

    public static void ToPlanes(ReadOnlySpan<byte> voxels, int bits, Span<byte> planes)
    {
        var words = MemoryMarshal.Cast<byte, uint>(planes);
        const int Words = Volume / 32;
        for (int i = 0; i < Words; i++)
        {
            var row = Vector256.Create(voxels.Slice(i * 32, 32)).AsUInt16();
            for (int bit = 0; bit < bits; bit++) words[bit * Words + i] = (row << 7 - bit).AsByte().ExtractMostSignificantBits();
        }
    }
}
