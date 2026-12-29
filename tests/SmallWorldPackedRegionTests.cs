using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using MikeFix.SmallWorlds.Packed;
using Xunit;
using static MikeFix.Tests.PackedSamples;

namespace MikeFix.Tests;

/// <summary>Map regions: square maps of numbers that change slowly. Each has to come back byte for byte, whatever is in it.</summary>
public sealed class SmallWorldPackedRegionTests
{
    static byte[] Signed(int value) => Varint(unchecked((ulong)(long)value));

    static byte[] Map(IEnumerable<int> values) => [.. Field(1, Join(values.Select(Signed))), .. Number(2, 5), .. Number(3, 1), .. Number(4, 1)];

    static IEnumerable<int> Smooth(int seed, int side = 40) =>
        Enumerable.Range(0, side * side).Select(i => (int)(1000 * Math.Sin((i % side + seed) / 9.0) + 700 * Math.Cos((i / side + seed) / 7.0)) * (seed % 3 == 0 ? 70_000 : 1));

    static byte[] Entry(string name, byte[] value) => [.. Field(1, System.Text.Encoding.UTF8.GetBytes(name)), .. Field(2, value)];

    static readonly int[] maps = [1, 2, 3, 4, 5, 6, 12, 13, 14, 15, 17, 18], dictionaries = [8, 10, 16];

    internal static byte[] Region(int seed) => Join(Enumerable.Range(1, 23).Select(field =>
        maps.Contains(field) ? Field(field, Map(Smooth(seed + field)))
        : dictionaries.Contains(field) ? Join([Field(field, Entry("copper", Map(Smooth(seed + field)))), Field(field, Entry("tin", Map(Smooth(seed + field + 50))))])
        : field is 19 ? Number(19, 3) : Field(field, SmallWorldFiles.Bytes(field, 60))));

    static byte[] Back(byte[] region, int kind)
    {
        byte[] packed = RegionFormat.Pack(region)!;
        Assert.Equal([1, (byte)kind], packed[..2]);
        Assert.Equal(region, RegionFormat.Unpack(packed));
        return packed;
    }

    [Fact]
    public void Every_map_and_every_dictionary_comes_back_and_gets_smaller()
    {
        byte[] region = Region(1);
        int packed = Back(region, 1).Length, simply;
        using (var zstd = new Zstd()) simply = zstd.Pack(region, 9).Length;
        Assert.True(packed * 2 < simply, $"{packed} bytes, and {simply} without the differences");
        foreach (int field in maps) Assert.True(UsesDifferences(Field(field, Map(Smooth(field)))), $"field {field}");
        foreach (int field in dictionaries) Assert.True(UsesDifferences(Field(field, Entry("x", Map(Smooth(field))))), $"field {field}");
        Assert.True(UsesDifferences(Field(21, Entry("hare", Map(Smooth(21))))), "field 21 (AnimalSpawnMaps)");
    }

    [Fact]
    public void An_unexpected_submessage_falls_back_per_field_without_losing_other_maps()
    {
        byte[] mixed = Join([Field(1, Map(Smooth(1))), Field(21, 0xFF, 0xFF, 0xFF), Field(8, Entry("copper", Map(Smooth(8))))]);
        Back(mixed, 1);
        Assert.True(UsesDifferences(mixed));
    }

    /// <summary>If a map is written as differences, and not simply kept.</summary>
    static bool UsesDifferences(byte[] region)
    {
        var reader = new ByteReader(Back(region, 1).AsSpan()[2..^8]);
        int length = (int)reader.Varint();
        using var zstd = new Zstd();
        var opened = new ByteReader(zstd.Unpack(reader.Rest, length));
        while (opened.U8() is var mark && mark != 0)
        {
            int number = (int)opened.Varint();
            if (mark == 2) return true;
            if (mark == 3) opened.Raw(number);
        }
        return false;
    }

    public static TheoryData<string, int, bool> Odd => new()
    {
        { "the smallest and the largest numbers", 1, true }, { "from 2^31 without a sign", 1, false }, { "64 bits", 1, false }, { "a longer number than needed", 1, false }, { "not square", 1, false },
        { "one number", 1, false }, { "no numbers", 1, false }, { "a map that isn't one", 1, false }, { "a longer tag than needed", 2, false }, { "a group", 2, false }, { "cut off", 2, false }, { "nothing", 1, false }, { "unknown fields", 1, false }, { "all zero", 1, true }
    };

    [Theory]
    [MemberData(nameof(Odd))]
    public void Odd_ones_come_back_as_well(string what, int kind, bool differences)
    {
        byte[] region = what switch
        {
            "the smallest and the largest numbers" => Field(1, Map([int.MinValue, int.MaxValue, 0, -1, int.MaxValue, int.MinValue, 1, int.MinValue, int.MaxValue])),
            "from 2^31 without a sign" => Field(1, Field(1, Join([Varint(1u << 31), Varint(1), Varint(2), Varint(uint.MaxValue)]))),
            "64 bits" => Field(1, Field(1, Join([Varint(1ul << 40), Varint(1), Varint(2), Varint(ulong.MaxValue >> 1)]))),
            "a longer number than needed" => Field(1, Field(1, 0x81, 0x00, 1, 1, 1)),
            "not square" => Field(1, Map(Smooth(1).Take(1599))),
            "one number" => Field(1, Map([5])),
            "no numbers" => Field(1, Field(1)),
            "a map that isn't one" => Field(1, 0xFF, 0xFF, 0xFF),
            "a longer tag than needed" => [0x8A, 0x00, 1, 7],
            "a group" => [0x0B, 0x08, 0x01, 0x0C],
            "cut off" => Region(2)[..^5],
            "nothing" => [],
            "unknown fields" => Join([Field(99, 1, 2, 3), Number(98, ulong.MaxValue), Varint(97 << 3 | 5), [1, 2, 3, 4], Varint(96 << 3 | 1), [1, 2, 3, 4, 5, 6, 7, 8]]),
            _ => Field(4, Map(new int[1600]))
        };
        Back(region, kind);
        if (kind == 1) Assert.Equal(differences, UsesDifferences(region));
    }

    [Fact]
    public void Too_much_is_left_as_it_is() => Assert.Null(RegionFormat.Pack(new byte[(16 << 20) + 1]));

    [Fact]
    public void No_flipped_bit_gives_a_wrong_region()
    {
        byte[] region = Field(1, Map(Smooth(4, 12))), packed = Back(region, 1);
        int noticed = 0;
        for (int bit = 0; bit < packed.Length * 8; bit++)
        {
            byte[] damaged = (byte[])packed.Clone();
            damaged[bit >> 3] ^= (byte)(1 << (bit & 7));
            // Some bits of a frame mean nothing.
            try { Assert.Equal(region, RegionFormat.Unpack(damaged)); }
            catch (PackedDataException) { noticed++; }
        }
        Assert.True(noticed > packed.Length * 8 * 0.95, $"{noticed} of {packed.Length * 8}");
        Assert.Throws<PackedDataException>(() => RegionFormat.Unpack([]));
        Assert.Throws<PackedDataException>(() => RegionFormat.Unpack([.. packed, 0]));
    }

    /// <summary>A record whose frame is fine, so that only our own checks are left.</summary>
    static byte[] Made(byte[] opened, byte[] original)
    {
        using var zstd = new Zstd();
        byte[] sum = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(sum, RecordContent.SumRegion(original));
        return [1, 1, .. Varint((ulong)opened.Length), .. zstd.Pack(opened, 3), .. sum];
    }

    /// <summary>Otherwise all regions behind this one would never be packed.</summary>
    [Fact]
    public void An_error_nobody_thought_of_leaves_only_this_region_as_it_is()
    {
        RegionFormat.Fault = () => throw new OutOfMemoryException();
        try { Assert.Null(RegionFormat.Pack(Region(1))); }
        finally { RegionFormat.Fault = null; }
        Assert.NotNull(RegionFormat.Pack(Region(1)));
    }

    [Fact]
    public void What_can_not_be_is_refused_at_once()
    {
        byte[] small = [2, 10, 2, 1, 2, 4, 6, 8, 0];
        Assert.Equal(10, RegionFormat.Unpack(Made(small, [10, 4, 1, 3, 4, 8]))[0]);
        var bad = new Dictionary<string, byte[]>
        {
            ["nested very deep"] = [.. Enumerable.Repeat(new byte[] { 1, 10 }, 100_000).SelectMany(x => x), .. new byte[100_001]],
            ["nested three deep"] = [1, 10, 1, 10, 1, 10, 0, 0, 0, 0],
            ["a huge side"] = [2, 10, .. Varint(50_000), 1, 0, 0],
            ["a side that isn't there"] = [2, 10, .. Varint(4096), 4, 0, 0],
            ["side 1"] = [2, 10, 1, 1, 0, 0],
            ["no bytes for each number"] = [2, 10, 2, 0, 0],
            ["5 bytes for each number"] = [2, 10, 2, 5, .. new byte[21]],
            ["an unknown mark"] = [4, 0],
            ["something behind the end"] = [0, 0],
            ["no end"] = [3, 2, 8, 1],
            ["nothing at all"] = [],
            // Three maps inside each other, each of 10 bytes for one.
            ["more in each of three"] = [1, 10, 1, 10, .. Big(1290), 0, .. Big(1290), 0, .. Big(1290), 0],
            // 16 million numbers of 10 bytes each.
            ["much more than it seems"] = [2, 10, .. Varint(4096), 1, 1, .. new byte[4096 * 4096 - 1], 0]
        };
        foreach (var (what, opened) in bad)
        {
            byte[] record = Made(opened, []);
            long before = GC.GetAllocatedBytesForCurrentThread();
            var time = Stopwatch.StartNew();
            Assert.Throws<PackedDataException>(() => RegionFormat.Unpack(record));
            Assert.True(time.ElapsedMilliseconds < 1000, $"{what}: {time.ElapsedMilliseconds} ms");
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 200 << 20, $"{what}: {GC.GetAllocatedBytesForCurrentThread() - before} bytes");
        }

        static byte[] Big(int side) => [2, 10, .. Varint((ulong)side), 1, 1, .. new byte[side * side - 1]];
    }
}
