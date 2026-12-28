using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using MikeFix.SmallWorlds.Packed;
using Xunit;
using static MikeFix.Tests.PackedSamples;

namespace MikeFix.Tests;

/// <summary>The heart of it: blocks, light and maps as one stream of choices, and the tables that say how likely each choice is.</summary>
public sealed class SmallWorldPackedCoreTests
{
    // ---- tables

    /// <summary>Tables with something in every part.</summary>
    internal static ColumnTables Uneven(int seed = 1, long number = 5)
    {
        var random = new Random(seed);
        var tables = ColumnTables.Even(number);
        foreach (var (limits, step, symbols) in new[] { (tables.Voxels[0], 12, 8), (tables.Voxels[1], 12, 8), (tables.Groups[0], 20, 16), (tables.Groups[1], 20, 16), (tables.Layers[0], 20, 2), (tables.Layers[1], 20, 2), (tables.Maps, 20, 15) })
        {
            for (int row = 0; row < limits.Length / step; row++)
            {
                var some = Enumerable.Range(0, symbols - 1).Select(_ => random.Next(2) == 0 ? random.Next(1, 40) : random.Next(1, 32768)).Distinct().Order().ToList();
                while (some.Count < symbols - 1) some = some.Append(random.Next(1, 32768)).Distinct().Order().ToList();
                for (int i = 1; i < symbols; i++) limits[row * step + i] = (ushort)some[i - 1];
            }
        }
        foreach (var classes in tables.Classes) random.NextBytes(classes);
        foreach (uint block in new uint[] { 1000, 1001, 1002, 2001, uint.MaxValue }) tables.Marks[block] = (byte)random.Next(1, 8);
        tables.SetDictionary(SmallWorldFiles.Bytes(seed, 3000));
        return tables;
    }

    [Fact]
    public void Tables_come_back()
    {
        foreach (var tables in new[] { Uneven(), ColumnTables.Even(5) })
        {
            byte[] saved = tables.Save();
            using var loaded = ColumnTables.Load(5, saved);
            Assert.Equal(5, loaded.Number);
            Assert.Equal(tables.Sum(), loaded.Sum());
            Assert.Equal(tables.Voxels, loaded.Voxels);
            Assert.Equal(tables.Groups, loaded.Groups);
            Assert.Equal(tables.Layers, loaded.Layers);
            Assert.Equal(tables.Maps, loaded.Maps);
            Assert.Equal(tables.Classes, loaded.Classes);
            Assert.Equal(tables.Marks.OrderBy(mark => mark.Key), loaded.Marks.OrderBy(mark => mark.Key));
            Assert.Equal(tables.DictionaryContent, loaded.DictionaryContent);
            Assert.Equal(tables.Dictionary == null, loaded.Dictionary == null);
            Assert.Equal(saved, loaded.Save());
            tables.Dispose();
        }
    }

    [Fact]
    public void A_change_in_memory_is_noticed()
    {
        using var tables = Uneven();
        ulong before = tables.Sum();
        tables.Classes[1][99_999] ^= 1;
        Assert.NotEqual(before, tables.Sum());
        tables.Classes[1][99_999] ^= 1;
        tables.Maps[20 * 127 + 14]++;
        Assert.NotEqual(before, tables.Sum());
    }

    /// <summary>The opened bytes of saved tables, and saved tables of opened bytes, so that only our own checks are left.</summary>
    internal static byte[] OpenedTables(byte[] saved)
    {
        var reader = new ByteReader(saved.AsSpan()[1..^8]);
        int length = (int)reader.Varint();
        using var zstd = new Zstd();
        return zstd.Unpack(reader.Rest, length);
    }

    internal static byte[] SavedTables(byte[] opened)
    {
        using var zstd = new Zstd();
        byte[] sum = SHA256.HashData([.. "MikeFix tables"u8, 0, .. opened]);
        return [1, .. Varint((ulong)opened.Length), .. zstd.Pack(opened, 3), .. sum[..8]];
    }

    [Fact]
    public void Impossible_tables_are_refused()
    {
        using var tables = Uneven();
        byte[] good = OpenedTables(tables.Save());
        ColumnTables.Load(1, SavedTables(good)).Dispose();
        int marks = good.Length - 3000 - 2 - 5 * 5, lastRow = 2 * 256 * 14 + 2 * 512 * 30 + 2 * 16 * 2 + 127 * 28;
        Assert.Equal(5, good[marks - 1]);
        var bad = new Dictionary<string, byte[]>
        {
            ["two equal limits"] = Changed(2, good[0], good[1]),
            ["a limit that falls"] = Changed(2, 0, 0),
            ["a first limit of 0"] = Changed(0, 0, 0),
            ["a last limit of 32768"] = Changed(12, 0, 128),
            ["a last limit of 32768 in the last row"] = Changed(lastRow + 26, 0, 128),
            ["cut off"] = good[..^1],
            ["something at the end"] = [.. good, 0],
            ["marks out of order"] = [.. good[..marks], .. good[(marks + 5)..(marks + 10)], .. good[marks..(marks + 5)], .. good[(marks + 10)..]],
            ["a mark twice"] = [.. good[..marks], .. good[marks..(marks + 5)], .. good[marks..(marks + 5)], .. good[(marks + 10)..]],
            ["mark 0"] = Changed(marks + 4, 0),
            ["mark 8"] = Changed(marks + 4, 8),
            ["too many marks"] = [.. good[..(marks - 1)], .. Varint(65537), .. Enumerable.Range(0, 65537).SelectMany(i => (byte[])[.. Int(i), 1]), 0],
            ["a dictionary that is too long"] = [.. good[..(marks + 25)], .. Varint((256 << 10) + 1), .. new byte[(256 << 10) + 1]],
            ["a dictionary of zstd's own form"] = [.. good[..(marks + 25)], 8, 0x37, 0xA4, 0x30, 0xEC, 1, 2, 3, 4]
        };
        foreach (var (what, opened) in bad)
        {
            byte[] saved = SavedTables(opened);
            Assert.True(Record.Exception(() => ColumnTables.Load(1, saved)) is PackedDataException, what);
        }
        byte[] all = tables.Save();
        for (int i = 0; i < 300; i++)
        {
            byte[] damaged = (byte[])all.Clone();
            damaged[i < 20 ? i : ^(i - 19)] ^= 16;
            Assert.Throws<PackedDataException>(() => ColumnTables.Load(1, damaged));
        }

        byte[] Changed(int at, params byte[] bytes)
        {
            byte[] changed = (byte[])good.Clone();
            bytes.CopyTo(changed, at);
            return changed;
        }
    }

    // ---- the core

    internal static ColumnParts PartsOf(int seed, SampleKind kind, int height)
    {
        var (maps, chunks) = Parts(seed, kind, height);
        var parts = new ColumnParts();
        parts.Reset(height);
        for (int i = 0; i < height; i++)
        {
            Set(parts, 0, i, chunks[i].Ids, chunks[i].Voxels);
            Set(parts, 1, i, chunks[i].Lights, chunks[i].Light);
        }
        foreach (var (map, n) in new[] { maps.Rain, maps.Land, maps.Rock, maps.Sediment, maps.Cave, maps.Snow }.Select((map, n) => (map, n))) map.CopyTo(parts.Maps, n * 1024);
        return parts;
    }

    static void Set(ColumnParts parts, int kind, int chunk, uint[] ids, byte[]? voxels, int? bits = null)
    {
        var palette = parts.Palettes[kind][chunk];
        palette.Count = ids.Length;
        palette.Bits = voxels == null ? 0 : bits ?? BitsFor(ids.Length);
        ids.CopyTo(palette.Ids, 0);
        voxels?.CopyTo(parts.VoxelsOf(kind, chunk));
    }

    /// <summary>What unpacking is told: lists and bits. All else is filled with rubbish.</summary>
    internal static ColumnParts Told(ColumnParts parts)
    {
        var told = new ColumnParts();
        told.Reset(parts.Height);
        for (int kind = 0; kind < 2; kind++)
        {
            told.Voxels[kind].AsSpan().Fill(0xAA);
            for (int i = 0; i < parts.Height; i++)
            {
                var (from, to) = (parts.Palettes[kind][i], told.Palettes[kind][i]);
                Array.Fill(to.Ids, 0xAAAAAAAA);
                from.Ids.AsSpan(0, from.Count).CopyTo(to.Ids);
                (to.Bits, to.Count) = (from.Bits, from.Count);
            }
        }
        Array.Fill(told.Maps, 0xAAAAAAAA);
        return told;
    }

    static byte[] ThereAndBack(ColumnParts parts, ColumnTables tables)
    {
        byte[] packed = new ColumnCoder(tables).Pack(parts)!;
        Assert.NotNull(packed);
        var back = Told(parts);
        var coder = new ColumnCoder(tables);
        // Whatever it has done before must not matter.
        coder.Pack(PartsOf(77, SampleKind.Noise, 1));
        coder.Unpack(packed, back);
        for (int kind = 0; kind < 2; kind++)
        for (int i = 0; i < parts.Height; i++)
        {
            if (parts.Palettes[kind][i].Bits > 0) Assert.True(parts.VoxelsOf(kind, i).SequenceEqual(back.VoxelsOf(kind, i)), $"kind {kind}, chunk {i}");
        }
        Assert.Equal(parts.Maps, back.Maps);
        return packed;
    }

    [Theory]
    [InlineData(SampleKind.Ordinary, 1)]
    [InlineData(SampleKind.Ordinary, 8)]
    [InlineData(SampleKind.Ordinary, 64)]
    [InlineData(SampleKind.Ordinary, 256)]
    [InlineData(SampleKind.Air, 1)]
    [InlineData(SampleKind.Air, 256)]
    [InlineData(SampleKind.Noise, 1)]
    [InlineData(SampleKind.Noise, 8)]
    public void Land_comes_back(SampleKind kind, int height)
    {
        using ColumnTables even = ColumnTables.Even(1), uneven = Uneven();
        var parts = PartsOf(height, kind, height);
        ThereAndBack(parts, even);
        ThereAndBack(parts, uneven);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(2, 8)]
    [InlineData(17, 5)]
    [InlineData(255, 8)]
    public void Lists_of_every_length_come_back(int count, int bits)
    {
        using var tables = Uneven();
        var random = new Random(count);
        var parts = new ColumnParts();
        parts.Reset(3);
        for (int kind = 0; kind < 2; kind++)
        for (int i = 0; i < 3; i++)
        {
            // Every third is there twice, as after a block was replaced.
            var ids = Enumerable.Range(0, count).Select(n => (uint)(n % 3 == 2 ? 7 : random.Next(50))).ToArray();
            Set(parts, kind, i, ids, Enumerable.Range(0, Voxels).Select(n => (byte)(n % 5 == 0 ? random.Next(count) : count - 1)).ToArray(), bits);
        }
        ThereAndBack(parts, tables);
    }

    [Fact]
    public void Chunks_of_one_kind_between_others_come_back()
    {
        using var tables = Uneven();
        var parts = PartsOf(3, SampleKind.Ordinary, 6);
        Set(parts, 0, 2, [1000], null);
        Set(parts, 1, 3, [9], null);
        Set(parts, 0, 5, [0, 4000], null);
        ThereAndBack(parts, tables);
    }

    [Fact]
    public void Maps_with_any_numbers_come_back()
    {
        using var tables = Uneven();
        var random = new Random(4);
        uint[] odd = [0, 1, uint.MaxValue, 1u << 31, int.MaxValue, 65535, 65536, 7, 8, 15, 16, 63, 64, 1023, 1024];
        var parts = PartsOf(3, SampleKind.Ordinary, 2);
        for (int i = 0; i < parts.Maps.Length; i++) parts.Maps[i] = odd[random.Next(odd.Length)] + (uint)random.Next(3);
        ThereAndBack(parts, tables);
        Array.Fill(parts.Maps, uint.MaxValue);
        ThereAndBack(parts, tables);
    }

    [Fact]
    public void Too_many_steps_are_given_up_and_room_is_only_taken_when_needed()
    {
        using var tables = ColumnTables.Even(1);
        var coder = new ColumnCoder(tables);
        Assert.NotNull(coder.Pack(PartsOf(1, SampleKind.Ordinary, 8)));
        Assert.True(coder.Room < 1 << 19, $"{coder.Room}");
        Assert.Null(coder.Pack(PartsOf(1, SampleKind.Noise, 256)));
        Assert.True(coder.Room <= 1 << 22, $"{coder.Room}");
        // And after that it still works.
        var parts = PartsOf(2, SampleKind.Ordinary, 8);
        var back = Told(parts);
        new ColumnCoder(tables).Unpack(coder.Pack(parts)!, back);
        Assert.Equal(parts.Maps, back.Maps);
    }

    [Fact]
    public void A_voxel_outside_its_list_is_never_packed()
    {
        using var tables = ColumnTables.Even(1);
        foreach (int kind in new[] { 0, 1 })
        {
            var parts = PartsOf(1, SampleKind.Ordinary, 3);
            parts.VoxelsOf(kind, 1)[500] = (byte)parts.Palettes[kind][1].Count;
            Assert.Throws<ArgumentException>(() => new ColumnCoder(tables).Pack(parts));
        }
    }

    [Fact]
    public void A_damaged_stream_is_refused_or_gives_possible_voxels()
    {
        using var tables = Uneven();
        var parts = PartsOf(1, SampleKind.Ordinary, 4);
        var coder = new ColumnCoder(tables);
        byte[] packed = coder.Pack(parts)!;
        foreach (var bad in new[] { [], packed[..7], packed[..^2], packed[..^1], [.. packed, 0, 0], [.. packed, 0], [0, 0, 0, 0, .. packed[4..]], [.. packed[..4], 255, 255, 0, 0, .. packed[8..]], packed[..8] })
        {
            Assert.IsType<PackedDataException>(Record.Exception(() => coder.Unpack(bad, Told(parts))));
        }
        var random = new Random(1);
        for (int i = 0; i < 200; i++)
        {
            byte[] damaged = (byte[])packed.Clone();
            damaged[random.Next(damaged.Length)] ^= (byte)(1 << random.Next(8));
            var back = Told(parts);
            // One flipped bit nearly always leads to another end.
            try { coder.Unpack(damaged, back); }
            catch (PackedDataException) { continue; }
            for (int chunk = 0; chunk < 4; chunk++) Assert.False(back.HasImpossible(0, chunk) || back.HasImpossible(1, chunk));
        }
    }

    // ---- other processors

    /// <summary>Run by <see cref="Program"/> with some commands of the processor switched off.</summary>
    internal static string ManySums()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int seed = 0; seed < 30; seed++)
        {
            using var tables = seed % 2 == 0 ? Uneven(seed) : ColumnTables.Even(1);
            var parts = PartsOf(seed, seed % 5 == 4 ? SampleKind.Noise : SampleKind.Ordinary, 1 + seed % 7);
            byte[] packed = new ColumnCoder(tables).Pack(parts)!;
            var back = Told(parts);
            new ColumnCoder(tables).Unpack(packed, back);
            hash.AppendData(packed);
            foreach (var voxels in back.Voxels) hash.AppendData(voxels);
            hash.AppendData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(back.Maps.AsSpan()));
            var planes = new byte[4096 * 8];
            for (int i = 0; i < back.Height; i++)
            {
                ColumnParts.ToPlanes(back.VoxelsOf(1, i), 8, planes);
                hash.AppendData(planes);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    [Theory]
    [InlineData("DOTNET_EnableHWIntrinsic", "Vector128 False")]
    [InlineData("DOTNET_EnableAVX2", "Avx2 False")]
    public void The_same_bytes_on_every_processor(string without, string proof)
    {
        string self = typeof(SmallWorldPackedCoreTests).Assembly.Location;
        var start = new ProcessStartInfo(Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path) == "dotnet" ? path : Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "../../../dotnet"), [self, "packed-sums"])
        {
            RedirectStandardOutput = true
        };
        start.Environment[without] = "0";
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Contains(proof, output);
        Assert.Contains(ManySums(), output);
    }

    internal static string Processor => $"Vector128 {Vector128.IsHardwareAccelerated}, Vector256 {Vector256.IsHardwareAccelerated}, Avx2 {Avx2.IsSupported}";

    [Fact]
    public void Planes_are_the_ones_of_the_game()
    {
        var random = new Random(1);
        for (int bits = 1; bits <= 8; bits++)
        {
            byte[] voxels = Enumerable.Range(0, Voxels).Select(_ => (byte)random.Next(1 << bits)).ToArray(), planes = new byte[bits * 4096], back = new byte[Voxels];
            Array.Fill(planes, (byte)0xAA);
            ColumnParts.ToPlanes(voxels, bits, planes);
            Assert.Equal(Planes(voxels, bits), planes);
            ColumnParts.FromPlanes(planes, bits, back);
            Assert.Equal(voxels, back);
        }
    }
}

public static class Program
{
    /// <summary>The tests are started by their runner. Only one of them starts this, to see what another processor would do.</summary>
    public static int Main(string[] arguments)
    {
        if (arguments is not ["packed-sums"]) return 1;
        Console.WriteLine(SmallWorldPackedCoreTests.Processor);
        Console.WriteLine(SmallWorldPackedCoreTests.ManySums());
        return 0;
    }
}
