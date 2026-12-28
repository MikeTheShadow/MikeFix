using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Linq;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.Tests;

/// <summary>What the made-up land looks like.</summary>
public enum SampleKind
{
    /// <summary>Hills, ores, water, sunlight that fades below the ground.</summary>
    Ordinary,
    /// <summary>Nothing at all in it.</summary>
    Air,
    /// <summary>Every block by chance. The hardest there is.</summary>
    Noise
}

/// <summary>Made-up records in the format of the game, put together by hand and not with the code that is tested.</summary>
internal static class PackedSamples
{
    public const int Voxels = 32768;

    public static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        for (; value > 127; value >>= 7) bytes.Add((byte)(value & 127 | 128));
        bytes.Add((byte)value);
        return [.. bytes];
    }

    public static byte[] Number(int field, ulong value) => [.. Varint((ulong)field << 3), .. Varint(value)];
    public static byte[] Field(int field, params byte[] content) => [.. Varint((ulong)field << 3 | 2), .. Varint((ulong)content.Length), .. content];
    public static byte[] Join(IEnumerable<byte[]> parts) => parts.SelectMany(part => part).ToArray();

    public static byte[] Int(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        return bytes;
    }

    public static byte[] List(params uint[] ids) => Join(ids.Select(id => Int(unchecked((int)id))));

    /// <summary>A frame as the game makes it, or as a later version of zstd might.</summary>
    public static byte[] Frame(byte[] content, int level = -3)
    {
        lock (zstd) return zstd.PackForGame(content, level);
    }

    static readonly Zstd zstd = new();

    /// <summary>A map chunk without the six fields that are maps.</summary>
    public static byte[] WithoutMaps(byte[] record)
    {
        var left = new List<byte>();
        var reader = new ByteReader(record);
        while (!reader.AtEnd)
        {
            var from = reader.Rest;
            ulong tag = reader.Varint();
            if ((tag & 7) == 2) reader.Raw((int)reader.Varint());
            else reader.Varint();
            if ((tag >> 3) is not (3 or 7 or 11 or 12 or 13 or 18)) left.AddRange(from[..(from.Length - reader.Rest.Length)]);
        }
        return [.. left];
    }

    /// <summary>Voxels as the game keeps them: a plane of 32768 bits for each bit of the number.</summary>
    public static byte[] Planes(byte[] voxels, int bits)
    {
        var planes = new byte[bits * Voxels / 8];
        for (int bit = 0; bit < bits; bit++)
        for (int i = 0; i < Voxels; i++)
        {
            if ((voxels[i] >> bit & 1) != 0) planes[bit * Voxels / 8 + i / 8] |= (byte)(1 << i % 8);
        }
        return planes;
    }

    /// <summary>The content of field 1 (blocks) or 16 (fluids): the list, open or compressed, and then the planes.</summary>
    /// <param name="planes">Null: there is no frame at all</param>
    public static byte[] Blocks(byte[] list, byte[]? planes, bool compressed, int level = -3)
    {
        byte[] first = compressed ? Frame(list, level) : list;
        return [.. Int(compressed ? first.Length : -first.Length), .. first, .. planes == null ? [] : Frame(planes, level)];
    }

    public static int BitsFor(int kinds)
    {
        int bits = 0;
        while (1 << bits < kinds) bits++;
        return bits;
    }

    /// <summary>The parts of one chunk, so that a test can change some of them.</summary>
    public sealed class Chunk
    {
        public uint[] Ids = [0], Lights = [0], Fluids = [0];
        public byte[]? Voxels, Light, Fluid;
        public bool Compressed;
        public int Level = -3;
        /// <summary>Everything but 1, 2, 3 and 16, by number.</summary>
        public SortedDictionary<int, byte[]> Others = [];

        public SortedDictionary<int, byte[]> Fields()
        {
            var fields = new SortedDictionary<int, byte[]>(Others);
            int bits = BitsFor(Ids.Length), lights = BitsFor(Lights.Length), fluids = BitsFor(Fluids.Length);
            fields[1] = Voxels == null && Ids is [0] ? Field(1, 0, 0, 0, 0) : Field(1, Blocks(List(Ids), Voxels == null ? null : Planes(Voxels, bits), Compressed, Level));
            fields[2] = Light == null ? Field(2) : Field(2, Frame(Planes(Light, lights), Level));
            fields[3] = Light == null ? Field(3) : Field(3, Frame(List(Lights), Level));
            fields[16] = Fluid == null ? Field(16, 0, 0, 0, 0) : Field(16, Blocks(List(Fluids), Planes(Fluid, fluids), Compressed, Level));
            return fields;
        }

        public byte[] Record() => Join(Fields().Values);
    }

    /// <summary>The numbers of the map chunk, in the order of the fields 3, 7, 13, 12, 11 and 18.</summary>
    public sealed class Maps
    {
        public uint[] Rain = new uint[1024], Land = new uint[1024], Rock = new uint[1024], Sediment = new uint[1024], Cave = new uint[1024], Snow = new uint[1024];
        public SortedDictionary<int, byte[]> Others = new() { [1] = Field(1, 10, 1, 65), [4] = Number(4, 7), [10] = Number(10, 180), [16] = Number(16, 3) };

        public static byte[] Numbers(int field, uint[] values) => Join(values.Select(value => Number(field, value)));

        public SortedDictionary<int, byte[]> Fields() => new(Others)
        {
            [3] = Numbers(3, Rain), [7] = Numbers(7, Land), [13] = Numbers(13, Rock), [12] = Numbers(12, Sediment),
            [11] = Field(11, Cave.Select(value => (byte)value).ToArray()), [18] = Field(18, List(Snow))
        };

        public byte[] Record() => Join(Fields().Values);
    }

    public static (Maps maps, Chunk[] chunks) Parts(int seed, SampleKind kind, int height = 6)
    {
        var random = new Random(seed);
        var maps = new Maps();
        var chunks = Enumerable.Range(0, height).Select(_ => new Chunk()).ToArray();
        foreach (var (chunk, y) in chunks.Select((chunk, y) => (chunk, y)))
        {
            chunk.Compressed = random.Next(2) == 0;
            chunk.Others = new() { [5] = Number(5, 0), [7] = Number(7, (ulong)random.Next(3)), [12] = Field(12, "1.22.8"u8.ToArray()), [15] = Number(15, 2) };
            if (random.Next(3) == 0) chunk.Others[8] = Field(8, SmallWorldFiles.Bytes(seed * 100 + y, 200));
        }
        if (kind == SampleKind.Air) return (maps, chunks);
        if (kind == SampleKind.Noise)
        {
            foreach (var chunk in chunks)
            {
                chunk.Ids = Enumerable.Range(0, 200).Select(_ => (uint)random.Next(100_000)).ToArray();
                chunk.Voxels = Enumerable.Range(0, Voxels).Select(_ => (byte)random.Next(200)).ToArray();
                chunk.Lights = Enumerable.Range(0, 60).Select(_ => (uint)random.Next(1 << 20)).ToArray();
                chunk.Light = Enumerable.Range(0, Voxels).Select(_ => (byte)random.Next(60)).ToArray();
            }
            for (int i = 0; i < 1024; i++)
            {
                maps.Rain[i] = (uint)random.NextInt64(1L << 32);
                maps.Land[i] = (uint)random.Next(65536);
                maps.Cave[i] = (uint)random.Next(256);
                maps.Snow[i] = (uint)random.NextInt64(1L << 32);
            }
            return (maps, chunks);
        }

        // Blocks: air, ground, soil, grass, two ores, plants. Fluids: none, water.
        uint[] ids = [0, (uint)(1000 + seed % 3), 2000, 2001, 3000, 3001, 4000 + (uint)(seed % 5)];
        double a = random.NextDouble() * 6, b = random.NextDouble() * 6;
        int sea = height * 14;
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
        {
            int i = z * 32 + x, ground = Math.Clamp((int)(height * 15 + 6 * Math.Sin(a + x / 9.0) + 5 * Math.Cos(b + z / 7.0)), 2, height * 32 - 3);
            maps.Land[i] = (uint)ground;
            maps.Rock[i] = ids[1];
            maps.Sediment[i] = 3;
            maps.Cave[i] = (uint)(128 + 20 * Math.Sin((x + z) / 10.0));
            maps.Rain[i] = (uint)Math.Max(ground, sea);
            for (int y = 0; y < height * 32; y++)
            {
                var chunk = chunks[y >> 5];
                byte block = 0;
                if (y < ground - 3) block = (byte)(random.Next(300) == 0 ? 4 + random.Next(2) : 1);
                else if (y < ground) block = 2;
                else if (y == ground) block = 3;
                else if (y == ground + 1 && random.Next(6) == 0) block = 6;
                int at = (y & 31) * 1024 + i;
                (chunk.Voxels ??= new byte[Voxels])[at] = block;
                (chunk.Light ??= new byte[Voxels])[at] = (byte)(y >= ground ? 0 : Math.Min(7, ground - y));
                if (y > ground && y <= sea) (chunk.Fluid ??= new byte[Voxels])[at] = 1;
            }
        }
        foreach (var chunk in chunks)
        {
            chunk.Ids = ids;
            chunk.Lights = Enumerable.Range(0, 8).Select(i => (uint)(31 - i * 4)).ToArray();
            chunk.Fluids = [0, 9000];
            // As the game does it for a chunk of one kind.
            if (chunk.Voxels!.AsSpan().ContainsAnyExcept((byte)0)) continue;
            chunk.Ids = [0];
            chunk.Voxels = null;
        }
        return (maps, chunks);
    }

    /// <summary>A map chunk and its chunks from below, as they would lie in a world.</summary>
    public static (byte[] mapChunk, byte[][] chunks) Column(int seed, SampleKind kind, int height = 6)
    {
        var (maps, chunks) = Parts(seed, kind, height);
        return (maps.Record(), chunks.Select(chunk => chunk.Record()).ToArray());
    }
}
