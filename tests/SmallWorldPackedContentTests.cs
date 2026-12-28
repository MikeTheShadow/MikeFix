using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using MikeFix.SmallWorlds.Packed;
using Xunit;
using static MikeFix.Tests.PackedSamples;

namespace MikeFix.Tests;

/// <summary>
/// What makes a piece of land the same: everything in it, but not how zstd has packed it, because that changes with its version. These decide in the end whether
/// a packed record may take the place of the original.
/// </summary>
public sealed class SmallWorldPackedContentTests
{
    static readonly byte[] head = [1, 1, 5, 6];

    static ulong Sum(params byte[][] chunks) => RecordContent.SumOpened(head, Field(4, 1), chunks) ?? throw new InvalidOperationException("not understood");

    static ulong First(byte[] bytes) => BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(bytes));

    [Theory]
    [InlineData(SampleKind.Ordinary)]
    [InlineData(SampleKind.Air)]
    [InlineData(SampleKind.Noise)]
    public void Another_way_to_compress_is_the_same_land(SampleKind kind)
    {
        var (maps, chunks) = Parts(1, kind);
        byte[][] before = chunks.Select(chunk => chunk.Record()).ToArray();
        foreach (var chunk in chunks) chunk.Level = 5;
        byte[][] after = chunks.Select(chunk => chunk.Record()).ToArray();
        if (kind != SampleKind.Air) Assert.Contains(before.Zip(after), pair => !pair.First.AsSpan().SequenceEqual(pair.Second));
        foreach (var (one, other) in before.Zip(after)) Assert.True(RecordContent.Same(one, other));
        Assert.Equal(RecordContent.SumOpened(head, maps.Record(), before), RecordContent.SumOpened(head, maps.Record(), after));
    }

    /// <summary>As the format is written down, so that a later version of the mod can't change it by accident.</summary>
    [Fact]
    public void The_sum_is_over_exactly_these_bytes()
    {
        byte[] list = List(0, 77), planes = SmallWorldFiles.Bytes(1, 4096), light = SmallWorldFiles.Bytes(2, 8192), lights = List(5, 6, 7), mapChunk = Field(4, 1, 2);
        byte[] fluids = Field(16, Blocks(List(9), null, true));
        byte[] first = Join([Number(5, 3), Field(1, Blocks(list, planes, false)), Field(2, Frame(light)), Field(3, Frame(lights)), fluids]);
        byte[] second = Join([Field(1, 0, 0, 0, 0), Field(2), Field(3)]);
        byte[] expected = Join([
            "MikeFix column"u8.ToArray(), [0], head, Int(mapChunk.Length), mapChunk,
            [0], Int(2), Number(5, 3),
            [1, 1, 0], Int(8), list, [1], Int(4096), planes,
            [2, 2], Int(8192), light,
            [2, 3], Int(12), lights,
            [1, 16, 1], Int(4), List(9), [0], Int(0),
            [3],
            [0], Int(6), Field(1, 0, 0, 0, 0), [0], Int(2), Field(2), [0], Int(2), Field(3), [3]]);
        Assert.Equal(First(expected), RecordContent.SumOpened(head, mapChunk, [first, second]));

        expected = Join(["MikeFix column"u8.ToArray(), [0], [1, 2, 0, 2], Int(mapChunk.Length), mapChunk, Int(first.Length), first, Int(second.Length), second]);
        Assert.Equal(First(expected), RecordContent.SumWhole([1, 2, 0, 2], mapChunk, [first, second]));

        Assert.Equal(First([.. "MikeFix region"u8, 0, 1, 2, 3]), RecordContent.SumRegion([1, 2, 3]));
    }

    static byte[] With(Action<Chunk> change)
    {
        var chunk = Parts(3, SampleKind.Ordinary).chunks[2];
        chunk.Compressed = true;
        change(chunk);
        return chunk.Record();
    }

    public static TheoryData<string> Changes => new(changes.Keys);

    static readonly Dictionary<string, Func<byte[]>> changes = new()
    {
        ["a block"] = () => With(chunk => chunk.Voxels![777] ^= 1),
        ["a fluid"] = () => With(chunk => chunk.Fluid = Enumerable.Range(0, Voxels).Select(i => (byte)(i == 5 ? 1 : 0)).ToArray()),
        ["a light"] = () => With(chunk => chunk.Light![32767] ^= 2),
        ["a kind of block"] = () => With(chunk => chunk.Ids = [0, 1001, 2000, 2001, 3000, 3001, 4004]),
        ["a kind of light"] = () => With(chunk => chunk.Lights[7]++),
        ["the list open"] = () => With(chunk => chunk.Compressed = false),
        ["an unknown field"] = () => With(chunk => chunk.Others[99] = Number(99, 1)),
        ["another number"] = () => With(chunk => chunk.Others[5] = Number(5, 1)),
        ["two fields in another order"] = () => With(chunk => (chunk.Others[5], chunk.Others[7]) = (chunk.Others[7], chunk.Others[5])),
        ["a byte at the end of a field"] = () => With(chunk => chunk.Others[12] = Field(12, "1.22.80"u8.ToArray())),
        ["no light"] = () => With(chunk => chunk.Light = null)
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void Every_change_is_noticed(string what)
    {
        byte[] before = With(_ => { }), after = changes[what]();
        Assert.NotEqual(before, after);
        Assert.True(RecordContent.Same(before, With(chunk => chunk.Level = 4)));
        Assert.False(RecordContent.Same(before, after));
        Assert.NotEqual(Sum(before), Sum(after));
    }

    [Fact]
    public void Another_way_to_write_a_number_is_another_record()
    {
        byte[] shorter = [40, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F], longer = [40, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01];
        Assert.False(RecordContent.Same(shorter, longer));
        Assert.NotEqual(Sum(shorter), Sum(longer));
    }

    [Fact]
    public void Something_behind_a_frame_is_not_understood_or_noticed()
    {
        byte[] frame = Frame(SmallWorldFiles.Bytes(1, 4096)), list = Blocks(List(1, 2), null, false);
        byte[] good = Field(1, [.. list, .. frame]);
        foreach (var bad in new[] { Field(1, [.. list, .. frame, 0]), Field(1, [.. list, .. frame, .. frame]), Field(2, [.. frame, 7]) })
        {
            Assert.False(RecordContent.Same(good, bad));
            Assert.Null(RecordContent.SumOpened(head, [], [bad]));
        }
    }

    /// <summary>The mistake of the trial: the height was not part of the sum, and a column came back too low.</summary>
    [Fact]
    public void A_missing_chunk_and_every_byte_of_the_head_count()
    {
        var (map, chunks) = Column(5, SampleKind.Air);
        ulong sum = RecordContent.SumOpened(head, map, chunks)!.Value, whole = RecordContent.SumWhole(head, map, chunks);
        Assert.NotEqual(sum, RecordContent.SumOpened(head, map, chunks[..^1]));
        Assert.NotEqual(whole, RecordContent.SumWhole(head, map, chunks[..^1]));
        for (int i = 0; i < head.Length; i++)
        {
            byte[] other = (byte[])head.Clone();
            other[i]++;
            Assert.NotEqual(sum, RecordContent.SumOpened(other, map, chunks));
            Assert.NotEqual(whole, RecordContent.SumWhole(other, map, chunks));
        }
        Assert.NotEqual(sum, RecordContent.SumOpened(head, [.. map, 0], chunks));
    }

    [Theory]
    [InlineData("0B0C")]
    [InlineData("0A05000000")]
    [InlineData("0A")]
    [InlineData("0D0102")]
    [InlineData("00")]
    [InlineData("0A0400000080")]
    [InlineData("0A04FFFFFFFF")]
    [InlineData("0A050000000001")]
    [InlineData("0A0401000000")]
    [InlineData("0A020000")]
    [InlineData("1A0100")]
    [InlineData("06")]
    public void What_is_cut_off_or_unknown_is_not_understood(string hex)
    {
        byte[] record = Convert.FromHexString(hex);
        Assert.Null(RecordContent.SumOpened(head, [], [record]));
        Assert.False(RecordContent.Same(record, Field(5, 1)));
        // Byte for byte the same needs no understanding.
        Assert.True(RecordContent.Same(record, (byte[])record.Clone()));
    }
}
