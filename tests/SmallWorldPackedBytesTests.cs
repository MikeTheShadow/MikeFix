using System;
using System.IO;
using System.Linq;
using MikeFix.SmallWorlds.Packed;
using Xunit;

namespace MikeFix.Tests;

/// <summary>Numbers and zstd frames. Whatever is wrong with them has to end in one kind of exception, never in a wrong answer or in the game's memory.</summary>
public sealed class SmallWorldPackedBytesTests
{
    static byte[] Bytes(int seed, int length) => SmallWorldFiles.Bytes(seed, length);

    static byte[] Text(int length) => Enumerable.Range(0, length).Select(i => (byte)(i % 97 * (i / 500 % 3))).ToArray();

    [Theory]
    [InlineData(0ul, 1)]
    [InlineData(127ul, 1)]
    [InlineData(128ul, 2)]
    [InlineData(uint.MaxValue, 5)]
    [InlineData(ulong.MaxValue, 10)]
    public void Numbers_come_back(ulong value, int length)
    {
        var writer = new ByteWriter();
        writer.Varint(value);
        Assert.Equal(length, writer.Span.Length);
        var reader = new ByteReader(writer.Span);
        Assert.Equal(value, reader.Varint());
        Assert.True(reader.AtEnd);
    }

    [Fact]
    public void Everything_that_is_written_is_read_in_the_same_order()
    {
        var writer = new ByteWriter();
        writer.U8(200);
        writer.Clear();
        writer.U8(7);
        writer.U16(0x1234);
        writer.U32(0xDEADBEEF);
        writer.Varint(300);
        writer.Raw(Bytes(1, 100_000));
        writer.U8(9);
        byte[] all = writer.Span.ToArray();
        // Little-endian, whatever the computer is.
        Assert.Equal([7, 0x34, 0x12, 0xEF, 0xBE, 0xAD, 0xDE, 0xAC, 0x02], all[..9]);
        var reader = new ByteReader(all);
        Assert.Equal(7, reader.U8());
        Assert.Equal(0x1234, reader.U16());
        Assert.Equal(0xDEADBEEF, reader.U32());
        Assert.Equal(300u, reader.Varint(300));
        Assert.Equal(Bytes(1, 100_000), reader.Raw(100_000).ToArray());
        Assert.Equal([9], reader.Rest.ToArray());
        Assert.False(reader.AtEnd);
    }

    [Theory]
    [InlineData("")]
    [InlineData("80")]
    [InlineData("8000")]
    [InlineData("FF00")]
    [InlineData("FFFFFFFFFFFFFFFFFF02")]
    [InlineData("FFFFFFFFFFFFFFFFFF7F")]
    [InlineData("FFFFFFFFFFFFFFFFFFFF01")]
    public void Wrong_numbers_are_refused(string hex) => Assert.Throws<PackedDataException>(() => new ByteReader(Convert.FromHexString(hex)).Varint());

    [Fact]
    public void Nothing_is_read_past_the_end_or_the_limit()
    {
        Assert.Throws<PackedDataException>(() => new ByteReader([]).U8());
        Assert.Throws<PackedDataException>(() => new ByteReader([1]).U16());
        Assert.Throws<PackedDataException>(() => new ByteReader([1, 2, 3]).U32());
        Assert.Throws<PackedDataException>(() => new ByteReader([1, 2, 3]).Raw(4));
        Assert.Throws<PackedDataException>(() => new ByteReader([1, 2, 3]).Raw(-1));
        Assert.Throws<PackedDataException>(() => new ByteReader([1, 2, 3]).Raw(int.MaxValue));
        Assert.Throws<PackedDataException>(() => new ByteReader([200, 1]).Varint(199));
    }

    static readonly ZstdDictionary dictionary = new(Text(60_000));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Frames_come_back(bool with)
    {
        using var one = new Zstd(with ? dictionary : null);
        using var other = new Zstd(with ? dictionary : null);
        foreach (var content in new[] { [], [5], Text(1 << 20), Bytes(3, 1 << 20) })
        {
            byte[] frame = one.Pack(content, 9);
            Assert.Equal(content, other.Unpack(frame, 1 << 20));
            // The buffer of the caller only grows, and what was in it doesn't matter.
            byte[] buffer = [1, 2, 3];
            Assert.Equal(content.Length, other.Unpack(frame, 1 << 20, ref buffer));
            Assert.Equal(content, buffer[..content.Length]);
        }
    }

    [Fact]
    public void A_dictionary_helps_and_is_needed()
    {
        using var with = new Zstd(dictionary);
        using var without = new Zstd();
        byte[] content = Text(5000), frame = with.Pack(content, 9);
        Assert.True(frame.Length < without.Pack(content, 9).Length);
        Assert.Throws<PackedDataException>(() => without.Unpack(frame, 5000));
    }

    /// <summary>It would be taken for one with tables of its own, and those may differ from version to version.</summary>
    [Fact]
    public void A_dictionary_in_the_format_of_zstd_is_refused() =>
        Assert.Throws<ArgumentException>(() => new ZstdDictionary([0x37, 0xA4, 0x30, 0xEC, .. Bytes(1, 1000)]));

    [Fact]
    public void Every_flipped_bit_of_a_frame_is_noticed()
    {
        using var zstd = new Zstd();
        byte[] frame = zstd.Pack(Text(700), 9);
        for (int bit = 0; bit < frame.Length * 8; bit++)
        {
            byte[] damaged = (byte[])frame.Clone();
            damaged[bit >> 3] ^= (byte)(1 << (bit & 7));
            Assert.Throws<PackedDataException>(() => zstd.Unpack(damaged, 1 << 20));
        }
        Assert.Equal(Text(700), zstd.Unpack(frame, 700));
    }

    [Fact]
    public void Only_one_whole_frame_that_names_its_size_is_taken()
    {
        using var zstd = new Zstd();
        byte[] frame = zstd.Pack(Text(700), 9);
        Assert.Throws<PackedDataException>(() => zstd.Unpack([], 700));
        for (int length = 1; length < frame.Length; length += 7) Assert.Throws<PackedDataException>(() => zstd.Unpack(frame.AsSpan(0, length), 700));
        Assert.Throws<PackedDataException>(() => zstd.Unpack(frame[..^1], 700));
        Assert.Throws<PackedDataException>(() => zstd.Unpack([.. frame, .. frame], 5000));
        Assert.Throws<PackedDataException>(() => zstd.Unpack([.. frame, 0], 5000));
        Assert.Throws<PackedDataException>(() => zstd.Unpack(frame, 699));
        // One byte, but the head doesn't say so.
        Assert.Throws<PackedDataException>(() => zstd.Unpack(Convert.FromHexString("28B52FFD000009000041"), 700));
        // To be skipped, by the rules of zstd.
        Assert.Throws<PackedDataException>(() => zstd.Unpack(Convert.FromHexString("502A4D1801000000AA"), 700));
    }

    [Fact]
    public void A_small_frame_can_not_ask_for_much_memory()
    {
        using var zstd = new Zstd();
        // Single segment, 100,000,000 bytes, and one block.
        byte[] frame = Convert.FromHexString("28B52FFDA000E1F505" + "0B0000410000000000000000"[..22]);
        Assert.Equal(20, frame.Length);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<PackedDataException>(() => zstd.Unpack(frame, 1 << 27));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
    }

    [Fact]
    public void PackForGame_is_what_the_game_makes()
    {
        using var zstd = new Zstd();
        for (int i = 0; i < 20; i++)
        {
            byte[] content = i % 2 == 0 ? Text(1 + i * 1777) : Bytes(i, 1 + i * 300);
            Assert.Equal(new Vintagestory.Common.CompressionZSTD().Compress(content), zstd.PackForGame(content));
        }
    }

    /// <summary>Many threads use one dictionary, and it may go while another thread still works with it.</summary>
    [Fact]
    public void A_dictionary_can_be_used_by_many_at_once()
    {
        var own = new ZstdDictionary(Text(60_000));
        System.Threading.Tasks.Parallel.For(0, 16, i =>
        {
            using var zstd = new Zstd(own);
            for (int n = 0; n < 50; n++)
            {
                byte[] content = Bytes(i * 100 + n, 3000);
                Assert.Equal(content, zstd.Unpack(zstd.Pack(content, 9), 3000));
            }
        });
        var last = new Zstd(own);
        own.Dispose();
        Assert.NotEmpty(last.Pack(Bytes(1, 3000), 9));
        last.Dispose();
        last.Dispose();
        Assert.Throws<ObjectDisposedException>(() => new Zstd(own));
    }
}
