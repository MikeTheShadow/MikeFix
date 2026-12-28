using System;
using System.Collections.Generic;
using System.Linq;
using MikeFix.SmallWorlds.Packed;
using Xunit;
using static MikeFix.Tests.PackedSamples;

namespace MikeFix.Tests;

/// <summary>Whole columns: what goes in comes out, or it is refused. Never the land of another column, and never a little less.</summary>
public sealed class SmallWorldPackedColumnTests : IDisposable
{
    readonly ColumnTables tables = SmallWorldPackedCoreTests.Uneven();
    readonly ColumnFormat format = new(), other = new();

    public void Dispose()
    {
        format.Dispose();
        other.Dispose();
        tables.Dispose();
    }

    const int Apart = 1, Whole = 2;

    /// <summary>Packed by one, unpacked by another.</summary>
    byte[] Back(int kind, byte[] mapChunk, byte[][] chunks, ColumnTables? with, bool exactly = true)
    {
        byte[]? packed = format.Pack(mapChunk, chunks, with);
        Assert.NotNull(packed);
        Assert.Equal((kind, kind == Apart ? with!.Number : 0, chunks.Length), ColumnFormat.Look(packed));
        var (map, back) = other.Unpack(packed, with);
        Assert.Equal(mapChunk, map);
        Assert.Equal(chunks.Length, back.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            if (exactly) Assert.True(chunks[i].AsSpan().SequenceEqual(back[i]), $"chunk {i}");
            else Assert.True(RecordContent.Same(chunks[i], back[i]), $"chunk {i}");
        }
        return packed;
    }

    byte[] Back(int kind, Action<Maps, Chunk[]> change, bool exactly = true)
    {
        var (maps, chunks) = Parts(3, SampleKind.Ordinary);
        change(maps, chunks);
        return Back(kind, maps.Record(), chunks.Select(chunk => chunk.Record()).ToArray(), tables, exactly);
    }

    /// <summary>The same, but the fields of one chunk are put together by hand.</summary>
    byte[] BackByHand(int kind, Func<SortedDictionary<int, byte[]>, IEnumerable<byte[]>> order, bool exactly = true)
    {
        var (maps, chunks) = Parts(3, SampleKind.Ordinary);
        byte[][] records = chunks.Select(chunk => chunk.Record()).ToArray();
        records[2] = Join(order(chunks[2].Fields()));
        return Back(kind, maps.Record(), records, tables, exactly);
    }

    byte[] BackWithMap(int kind, Func<SortedDictionary<int, byte[]>, IEnumerable<byte[]>> order)
    {
        var (maps, chunks) = Parts(3, SampleKind.Ordinary);
        return Back(kind, Join(order(maps.Fields())), chunks.Select(chunk => chunk.Record()).ToArray(), tables);
    }

    // ---- taken apart

    [Theory]
    [InlineData(SampleKind.Ordinary, 6)]
    [InlineData(SampleKind.Ordinary, 1)]
    [InlineData(SampleKind.Ordinary, 256)]
    [InlineData(SampleKind.Air, 8)]
    [InlineData(SampleKind.Noise, 4)]
    public void Ordinary_land_is_taken_apart_and_comes_back(SampleKind kind, int height)
    {
        var (map, chunks) = Column(1, kind, height);
        Back(Apart, map, chunks, tables);
        using var even = ColumnTables.Even(9);
        Back(Apart, map, chunks, even);
    }

    [Fact]
    public void The_longest_lists_come_back()
    {
        Back(Apart, (_, chunks) =>
        {
            chunks[1].Ids = Enumerable.Range(5, 255).Select(i => (uint)i).ToArray();
            chunks[1].Voxels = Enumerable.Range(0, Voxels).Select(i => (byte)(i % 255)).ToArray();
            // The same block twice, as after it was taken away and put back.
            chunks[2].Ids = [0, 7, 7, 8];
            chunks[2].Voxels = Enumerable.Range(0, Voxels).Select(i => (byte)(i % 4)).ToArray();
        });
    }

    static byte[] ManyKinds(int kinds, bool compressed, int field = 1)
    {
        int bits = BitsFor(kinds);
        return Field(field, Blocks(List(Enumerable.Range(0, kinds).Select(i => (uint)i * 3).ToArray()), SmallWorldFiles.Bytes(kinds, bits * 4096), compressed));
    }

    /// <summary>One building with many mods must not make its whole column large again.</summary>
    [Theory]
    [InlineData(256, true)]
    [InlineData(257, false)]
    [InlineData(3000, true)]
    public void More_blocks_than_a_byte_can_name_come_back(int kinds, bool compressed) => BackByHand(Apart, fields =>
    {
        fields[1] = ManyKinds(kinds, compressed);
        return fields.Values;
    });

    [Fact]
    public void More_lights_than_a_byte_can_name_come_back()
    {
        BackByHand(Apart, fields =>
        {
            fields[2] = Field(2, Frame(SmallWorldFiles.Bytes(1, 9 * 4096)));
            fields[3] = Field(3, Frame(SmallWorldFiles.Bytes(2, 300 * 4)));
            return fields.Values;
        });
        // Only one of them is like that.
        BackByHand(Apart, fields =>
        {
            fields[3] = Field(3, Frame(SmallWorldFiles.Bytes(2, 300 * 4)));
            return fields.Values;
        });
        BackByHand(Apart, fields =>
        {
            fields[2] = Field(2);
            fields[3] = Field(3, Frame(SmallWorldFiles.Bytes(2, 300 * 4)));
            return fields.Values;
        });
    }

    public static TheoryData<int, bool, int> Fluids => new() { { 1, true, 0 }, { 1, false, 0 }, { 2, true, 1 }, { 2, false, 1 }, { 5, true, 3 }, { 700, false, 10 }, { 1, false, 12 }, { 1, true, 32 } };

    [Theory]
    [MemberData(nameof(Fluids))]
    public void Fluids_of_every_kind_come_back(int kinds, bool compressed, int bits) => BackByHand(Apart, fields =>
    {
        byte[] list = List(Enumerable.Range(0, kinds).Select(i => (uint)i).ToArray());
        fields[16] = Field(16, Blocks(list, bits == 0 ? null : SmallWorldFiles.Bytes(1, bits * 4096), compressed));
        return fields.Values;
    });

    public static TheoryData<string> Forms => new(forms.Keys);

    static readonly Dictionary<string, Func<SortedDictionary<int, byte[]>, IEnumerable<byte[]>>> forms = new()
    {
        ["fields the other way round"] = fields => fields.Values.Reverse(),
        ["unknown fields"] = fields => [Field(77, 1, 2, 3), .. fields.Values, Number(78, ulong.MaxValue), Number(78, 5), [.. Varint(79 << 3 | 5), 1, 2, 3, 4], [.. Varint(80 << 3 | 1), 1, 2, 3, 4, 5, 6, 7, 8]],
        ["an unknown field twice"] = fields => [.. fields.Values, Field(77, 1), Field(77, 2)],
        ["without blocks"] = fields => fields.Where(field => field.Key != 1).Select(field => field.Value),
        ["without light"] = fields => fields.Where(field => field.Key is not (2 or 3)).Select(field => field.Value),
        ["without fluids"] = fields => fields.Where(field => field.Key != 16).Select(field => field.Value),
        ["nothing"] = _ => [],
        ["blocks of one kind, with a frame of nothing"] = fields => Replaced(fields, 1, Field(1, Blocks(List(5), [], true))),
        ["blocks of one kind, without a frame"] = fields => Replaced(fields, 1, Field(1, Blocks(List(5), null, false))),
        ["light of one kind, with a frame of nothing"] = fields => Replaced(Replaced(fields, 2, Field(2, Frame([]))), 3, Field(3, Frame(List(5)))),
        ["a list of lights without light"] = fields => Replaced(fields, 2, Field(2)),
        // The game does this to many chunks, up to one in ten columns has one.
        ["light and its list both with a frame of nothing"] = fields => Replaced(Replaced(fields, 2, Field(2, Frame([]))), 3, Field(3, Frame([]))),
        ["more bits than needed"] = fields => Replaced(fields, 1, Field(1, Blocks(List(5, 6), Planes(new byte[Voxels], 8), true)))
    };

    static IEnumerable<byte[]> Replaced(IEnumerable<byte[]> fields, int number, byte[] with) => fields.Select(field => field[0] == Field(number)[0] && (number < 16 || field[1] == 1) ? with : field);
    static IEnumerable<byte[]> Replaced(SortedDictionary<int, byte[]> fields, int number, byte[] with) => Replaced(fields.Values, number, with);

    [Theory]
    [MemberData(nameof(Forms))]
    public void Every_order_and_whatever_is_missing_or_new_stays(string what) => BackByHand(Apart, forms[what]);

    [Fact]
    public void Map_chunks_of_every_form_come_back()
    {
        BackWithMap(Apart, fields => fields.Values.Reverse());
        BackWithMap(Apart, fields => fields.Where(field => field.Key is not (7 or 12 or 11)).Select(field => field.Value));
        BackWithMap(Apart, _ => []);
        // Another length: as it was, beside everything else.
        fieldsWith(11, Field(11, 1, 2, 3));
        fieldsWith(18, Field(18));
        fieldsWith(3, Field(3, 1, 2, 3));
        BackWithMap(Apart, fields => [Field(99, 1), .. fields.Values, Number(98, 1), Field(18)]);

        void fieldsWith(int number, byte[] field) => BackWithMap(Apart, fields =>
        {
            fields[number] = field;
            return fields.Values;
        });
    }

    /// <summary>A later zstd makes other frames. The record isn't the same then, but what is in it is.</summary>
    [Fact]
    public void Frames_of_another_zstd_are_the_same_land()
    {
        byte[] packed = Back(Apart, (_, chunks) =>
        {
            foreach (var chunk in chunks) chunk.Level = 1;
        }, false);
        // And the other way round: packed today, unpacked after an update of the game.
        var (maps, chunks) = Parts(3, SampleKind.Ordinary);
        byte[][] records = chunks.Select(chunk => chunk.Record()).ToArray();
        packed = format.Pack(maps.Record(), records, tables)!;
        other.GameLevel = 1;
        var (map, back) = other.Unpack(packed, tables);
        Assert.Equal(maps.Record(), map);
        Assert.Contains(records.Zip(back), pair => !pair.First.AsSpan().SequenceEqual(pair.Second));
        Assert.All(records.Zip(back), pair => Assert.True(RecordContent.Same(pair.First, pair.Second)));
    }

    // ---- kept whole

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(16)]
    public void A_field_that_is_there_twice_keeps_all_whole(int number)
    {
        BackByHand(Whole, fields => [.. fields.Values, fields[number]]);
        BackByHand(Whole, fields => [number is 2 or 3 ? Field(number) : Field(number, 0, 0, 0, 0), .. fields.Values]);
    }

    [Fact]
    public void A_map_that_is_there_twice_keeps_all_whole()
    {
        foreach (int number in new[] { 3, 7, 11, 12, 13, 18 }) BackWithMap(Whole, fields => [.. fields.Values, fields[number]]);
    }

    public static TheoryData<string> NotUnderstood => new(odd.Keys);

    static readonly Dictionary<string, Func<SortedDictionary<int, byte[]>, IEnumerable<byte[]>>> odd = new()
    {
        ["a voxel outside its list"] = fields => Replaced(fields, 1, Field(1, Blocks(List(5, 6, 7), Planes(Enumerable.Repeat((byte)3, Voxels).ToArray(), 2), true))),
        ["light without its list"] = fields => fields.Where(field => field.Key != 3).Select(field => field.Value),
        ["light with an empty list"] = fields => Replaced(fields, 3, Field(3, Frame([]))),
        ["light outside its list"] = fields => Replaced(Replaced(fields, 2, Field(2, Frame(Planes(Enumerable.Repeat((byte)3, Voxels).ToArray(), 2)))), 3, Field(3, Frame(List(5, 6, 7)))),
        ["a list length of int.MinValue"] = fields => Replaced(fields, 1, Field(1, 0, 0, 0, 128, 1, 2, 3)),
        ["a list length beyond the end"] = fields => Replaced(fields, 1, Field(1, 200, 0, 0, 0, 1, 2, 3)),
        ["a list of 0 bytes and more behind it"] = fields => Replaced(fields, 1, Field(1, 0, 0, 0, 0, 1)),
        ["a list of 6 bytes"] = fields => Replaced(fields, 1, Field(1, Blocks([1, 2, 3, 4, 5, 6], null, false))),
        ["half a plane"] = fields => Replaced(fields, 1, Field(1, Blocks(List(1, 2), new byte[2048], false))),
        ["more blocks than bits"] = fields => Replaced(fields, 1, Field(1, Blocks(List(1, 2, 3), new byte[4096], false))),
        ["blocks that are a number"] = fields => Replaced(fields, 1, Number(1, 5)),
        ["a group"] = fields => [.. fields.Values, [0x9B, 0x05, 0x9C, 0x05]],
        ["a number longer than needed"] = fields => [.. fields.Values, [40, 0x85, 0x00]],
        ["cut off"] = fields => [Join(fields.Values)[..^1]],
        ["a damaged frame"] = fields => Replaced(fields, 2, Field(2, [.. Frame(new byte[4096]), 1]))
    };

    [Theory]
    [MemberData(nameof(NotUnderstood))]
    public void What_is_not_understood_is_kept_byte_for_byte(string what) => BackByHand(Whole, odd[what]);

    /// <summary>The comparison after packing would find these too. But nothing should depend on that alone.</summary>
    [Fact]
    public void What_would_be_lost_is_noticed_before_packing()
    {
        var (maps, chunks) = Parts(3, SampleKind.Ordinary, 1);
        byte[] map = maps.Record(), chunk = chunks[0].Record();
        Assert.True(format.Take(map, [chunk], out _, out _));
        foreach (int number in new[] { 1, 2, 3, 16 }) Assert.False(format.Take(map, [[.. chunk, .. chunks[0].Fields()[number]]], out _, out _));
        var fields = maps.Fields();
        fields[3] = [.. Join(Enumerable.Repeat(Number(3, 5), 1023)), .. Number(3, 1ul << 32 | 5)];
        Assert.False(format.Take(Join(fields.Values), [chunk], out _, out _));
    }

    [Fact]
    public void Odd_numbers_in_a_height_map_are_kept_byte_for_byte()
    {
        BackWithMap(Whole, fields => With(fields, 3, [.. Join(Enumerable.Repeat(Number(3, 5), 1023)), .. Number(3, ulong.MaxValue)]));
        BackWithMap(Whole, fields => With(fields, 7, [.. Join(Enumerable.Repeat(Number(7, 5), 1023)), 56, 0x85, 0x00]));
        BackWithMap(Whole, fields => With(fields, 12, Join(Enumerable.Repeat(Number(12, 5), 1023))));

        static IEnumerable<byte[]> With(SortedDictionary<int, byte[]> fields, int number, byte[] field)
        {
            fields[number] = field;
            return fields.Values;
        }
    }

    [Fact]
    public void Many_and_large_chunks_come_back()
    {
        var (map, chunks) = Column(1, SampleKind.Air, 300);
        Back(Whole, map, chunks, tables);
        // A storage hall.
        (map, chunks) = Column(1, SampleKind.Ordinary, 4);
        chunks[1] = [.. chunks[1], .. Field(8, SmallWorldFiles.Bytes(1, 5 << 20))];
        Back(Apart, map, chunks, tables);
        Back(Whole, map, chunks, null);
    }

    [Fact]
    public void What_can_not_be_packed_is_left_alone()
    {
        // There is nothing in it at all, but it comes back as well.
        Back(Whole, [], [], tables);
        Assert.Null(format.Pack([], Enumerable.Repeat(new byte[] { 8, 1 }, 1025).ToArray(), tables));
        Assert.Null(format.Pack([], [new byte[(128 << 20) + 1]], tables));
        Assert.Null(format.Pack([], [new byte[64 << 20], new byte[64 << 20]], null));
        Assert.NotNull(format.Pack([], [[]], tables));
    }

    /// <summary>At the edge of what was explored, the game has map chunks with nothing above them yet.</summary>
    [Fact]
    public void A_map_chunk_alone_comes_back_and_gets_smaller()
    {
        byte[] map = Column(1, SampleKind.Ordinary, 1).mapChunk;
        foreach (var with in new[] { tables, null }) Assert.True(Back(Whole, map, [], with).Length < map.Length / 2);
    }

    /// <summary>Frames of a few bytes can open to more than a record may hold. That is no reason to fail: the land stays as it is, or is kept whole.</summary>
    [Fact]
    public void Tiny_frames_that_open_to_very_much_are_kept_whole()
    {
        byte[] huge = Field(2, Frame(new byte[60 << 20]));
        var (map, _) = Column(1, SampleKind.Air, 1);
        Back(Whole, map, [.. Enumerable.Repeat(huge, 3)], tables);
        using var learning = new ColumnLearning();
        Assert.False(learning.Add(map, [.. Enumerable.Repeat(huge, 3)]));
        // And the next one is as ever.
        (map, var chunks) = Column(1, SampleKind.Ordinary);
        Back(Apart, map, chunks, tables);
    }

    /// <summary>Whatever nobody thought of: one column that isn't packed is no loss, but an error would stop all others.</summary>
    [Fact]
    public void An_error_nobody_thought_of_leaves_only_this_column_as_it_is()
    {
        var (map, chunks) = Column(1, SampleKind.Ordinary);
        format.Fault = _ => throw new IndexOutOfRangeException();
        Assert.Equal(2, ColumnFormat.Look(format.Pack(map, chunks, tables)).kind);
        format.FaultAfterProof = _ => throw new OverflowException();
        Assert.Null(format.Pack(map, chunks, tables));
        (format.Fault, format.FaultAfterProof) = (null, null);
        Back(Apart, map, chunks, tables);
    }

    /// <summary>A packed column whose frame and sums are fine, so that only our own checks are left.</summary>
    /// <param name="change">Gets the opened rest</param>
    byte[] WithRest(byte[] packed, Func<byte[], byte[]> change)
    {
        var reader = new ByteReader(packed.AsSpan(0, packed.Length - 8));
        reader.Raw(2);
        reader.Varint();
        reader.Varint();
        reader.Raw((int)reader.Varint());
        int start = packed.Length - 8 - reader.Rest.Length;
        reader.Varint();
        using var zstd = new Zstd(tables.Dictionary);
        byte[] rest = change(zstd.Unpack(reader.Rest, 64 << 20));
        return [.. packed[..start], .. Varint((ulong)rest.Length), .. zstd.Pack(rest, 9), .. packed[^8..]];
    }

    /// <summary>
    /// A field that is kept as it was is exactly one, and one that has no mark of its own. Otherwise two readers could see different land in the same bytes, and a
    /// few of them could open to terabytes.
    /// </summary>
    [Fact]
    public void What_is_kept_as_it_was_is_one_field_that_has_no_other_mark()
    {
        var (map, chunks) = Column(1, SampleKind.Air, 1);
        byte[] packed = format.Pack(map, chunks, tables)!;
        Assert.Equal(packed, WithRest(packed, rest => rest));
        byte[] Kept(byte[] field) => [1, .. Varint((ulong)field.Length), .. field];
        // At the very end stands the 0 of the only chunk, at the beginning the marks of the map chunk.
        string Of(byte[] field, bool inMap) => Record.Exception(() => other.Unpack(WithRest(packed, rest => inMap ? [.. Kept(field), .. rest] : [.. rest[..^1], .. Kept(field), 0]), tables)) switch
        {
            PackedDataException e => e.Message,
            null => "nothing",
            var e => e.ToString()
        };
        foreach (bool inMap in new[] { true, false })
        {
            // Only the sum doesn't fit: the form is fine.
            Assert.Equal("The column is damaged", Of(Number(9, 5), inMap));
            foreach (byte[] field in new byte[][] { [], [.. Number(9, 5), .. Number(9, 5)], [.. Number(9, 5), 1], [72, 133, 0], [3, 1], [0, 1] }) Assert.NotEqual("The column is damaged", Of(field, inMap));
        }
        foreach (int number in new[] { 1, 2, 3, 16 })
        {
            Assert.NotEqual("The column is damaged", Of(Field(number, 0, 0, 0, 0), false));
            Assert.Equal("The column is damaged", Of(Field(number, 0, 0, 0, 0), true));
        }
        foreach (int number in new[] { 3, 7, 12, 13 })
        {
            Assert.NotEqual("The column is damaged", Of(Number(number, 1), true));
            Assert.Equal("The column is damaged", Of(Field(number, 1), true));
        }
        foreach (var (number, length) in new[] { (11, 1024), (18, 4096) })
        {
            Assert.NotEqual("The column is damaged", Of(Field(number, new byte[length]), true));
            Assert.Equal("The column is damaged", Of(Field(number, new byte[length - 1]), true));
        }

        // The marks for more than a byte can name, for what a byte can: that would be a second way to say the same.
        byte[] few = [22, 4, 0, 0, 5, 0, 0, 0], manyBlocks = [22, .. Varint(1024), 0, 0, .. new byte[1024]];
        byte[] fewLights = [20, .. Varint(4096), .. new byte[4096], 21, 8, .. new byte[8]], manyLights = [20, .. Varint(4096), .. new byte[4096], 21, .. Varint(1024), .. new byte[1024]];
        string With(byte[] marks) => Record.Exception(() => other.Unpack(WithRest(packed, rest => [.. rest[..(Array.IndexOf(rest, (byte)0) + 1)], .. marks, 0]), tables))!.Message;
        Assert.Equal("The column is damaged", With(manyBlocks));
        Assert.Equal("The column is damaged", With(manyLights));
        Assert.Equal("The column has an impossible form", With(few));
        Assert.Equal("The column has an impossible form", With(fewLights));

        byte[] bomb = Kept(Field(2, Frame(new byte[60 << 20])));
        byte[] many = WithRest(packed, rest => [.. rest[..^1], .. Join(Enumerable.Repeat(bomb, 50)), 0]);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<PackedDataException>(() => other.Unpack(many, tables));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 100 << 20);
    }

    // ---- noticed

    [Fact]
    public void Other_tables_are_noticed()
    {
        var (map, chunks) = Column(1, SampleKind.Ordinary);
        byte[] packed = format.Pack(map, chunks, tables)!;
        Assert.Throws<PackedDataException>(() => other.Unpack(packed, null));
        using var others = SmallWorldPackedCoreTests.Uneven(2);
        Assert.Throws<PackedDataException>(() => other.Unpack(packed, others));
        // The right ones, under another number.
        using var same = ColumnTables.Load(6, tables.Save());
        Assert.Throws<PackedDataException>(() => other.Unpack(packed, same));
        using var right = ColumnTables.Load(5, tables.Save());
        Assert.Equal(map, other.Unpack(packed, right).mapChunk);

        // One flipped bit in any part of them. The surroundings that never occur here don't matter.
        int noticed = 0, tried = 0;
        foreach (var limits in tables.Voxels.Concat(tables.Groups).Concat(tables.Layers).Append(tables.Maps))
        {
            for (int i = 1; i < limits.Length; i += limits.Length / 40)
            {
                limits[i] ^= 1;
                Try();
                limits[i] ^= 1;
            }
        }
        foreach (var classes in tables.Classes)
        {
            for (int i = 0; i < classes.Length; i += 1311)
            {
                classes[i] ^= 1;
                Try();
                classes[i] ^= 1;
            }
        }
        tables.Marks[1001] ^= 4;
        Try();
        Assert.True(noticed > tried / 20, $"{noticed} of {tried}");

        void Try()
        {
            tried++;
            try
            {
                var (one, all) = other.Unpack(packed, tables);
                Assert.Equal(map, one);
                Assert.Equal(chunks, all);
            }
            catch (PackedDataException) { noticed++; }
        }
    }

    [Fact]
    public void Every_change_of_the_head_is_noticed()
    {
        var (map, chunks) = Column(1, SampleKind.Air, 5);
        foreach (var with in new[] { tables, null })
        {
            byte[] packed = format.Pack(map, chunks, with)!;
            for (int at = 0; at < 4; at++)
            for (int value = 0; value < 256; value++)
            {
                if (packed[at] == value) continue;
                byte[] changed = (byte[])packed.Clone();
                changed[at] = (byte)value;
                Assert.IsType<PackedDataException>(Record.Exception(() => other.Unpack(changed, tables)));
            }
        }
        Assert.Throws<PackedDataException>(() => ColumnFormat.Look([]));
        Assert.Throws<PackedDataException>(() => ColumnFormat.Look([1, 1, 0, 5]));
        Assert.Throws<PackedDataException>(() => ColumnFormat.Look([1, 2, 1, 5]));
        Assert.Throws<PackedDataException>(() => ColumnFormat.Look([1, 1, 1, 0]));
        Assert.Equal((2, 0, 0), ColumnFormat.Look([1, 2, 0, 0]));
        Assert.Throws<PackedDataException>(() => ColumnFormat.Look([1, 1, 1, .. Varint(257)]));
        Assert.Throws<PackedDataException>(() => ColumnFormat.Look([1, 2, 0, .. Varint(1025)]));
    }

    [Fact]
    public void No_flipped_bit_gives_other_land()
    {
        var (map, chunks) = Column(1, SampleKind.Ordinary, 2);
        byte[] packed = format.Pack(map, chunks, tables)!;
        int noticed = 0, tried = 0;
        for (int bit = 0; bit < packed.Length * 8; bit += 1 + packed.Length * 8 / 400)
        {
            tried++;
            byte[] damaged = (byte[])packed.Clone();
            damaged[bit >> 3] ^= (byte)(1 << (bit & 7));
            try
            {
                var (one, all) = other.Unpack(damaged, tables);
                Assert.Equal(map, one);
                Assert.Equal(chunks, all);
            }
            catch (PackedDataException) { noticed++; }
        }
        Assert.True(noticed > tried * 0.95, $"{noticed} of {tried}");
    }

    [Fact]
    public void One_after_the_other_with_rubbish_in_between()
    {
        var kinds = new[] { SampleKind.Ordinary, SampleKind.Noise, SampleKind.Air };
        var columns = Enumerable.Range(0, 50).Select(i => Column(i, kinds[i % 3], 1 + i * 7 % 9)).ToList();
        using var second = SmallWorldPackedCoreTests.Uneven(8, 6);
        var packed = columns.Select((column, i) => format.Pack(column.mapChunk, column.chunks, i % 4 == 0 ? second : i % 11 == 5 ? null : tables)!).ToList();
        foreach (int i in Enumerable.Range(0, 50).OrderBy(i => i * 17 % 50))
        {
            other.FillWithRubbish();
            var (map, chunks) = other.Unpack(packed[i], i % 4 == 0 ? second : tables);
            Assert.Equal(columns[i].mapChunk, map);
            Assert.Equal(columns[i].chunks, chunks);
            format.FillWithRubbish();
            Assert.Equal(packed[i], format.Pack(columns[i].mapChunk, columns[i].chunks, i % 4 == 0 ? second : i % 11 == 5 ? null : tables));
        }
    }

    // ---- proof

    [Fact]
    public void A_coder_that_is_wrong_never_gets_through()
    {
        var (map, chunks) = Column(1, SampleKind.Ordinary);
        format.Fault = parts => parts.VoxelsOf(0, 1)[1234] ^= 1;
        byte[] packed = format.Pack(map, chunks, tables)!;
        Assert.Equal(Whole, ColumnFormat.Look(packed).kind);
        Assert.Equal(chunks, other.Unpack(packed, null).chunks);
    }

    /// <summary>As if unpacking and its checksum were wrong in the same way. Only the comparison is left then.</summary>
    [Fact]
    public void A_result_that_differs_never_gets_through()
    {
        var (map, chunks) = Column(1, SampleKind.Ordinary);
        int calls = 0;
        format.FaultAfterProof = back =>
        {
            calls++;
            if (calls == 1) back.chunks[2][^1] ^= 1;
        };
        Assert.Equal(Whole, ColumnFormat.Look(format.Pack(map, chunks, tables)!).kind);
        calls = 0;
        format.FaultAfterProof = back =>
        {
            calls++;
            if (calls == 1) back.mapChunk[5] ^= 1;
        };
        Assert.Equal(Whole, ColumnFormat.Look(format.Pack(map, chunks, tables)!).kind);
        // Both ways wrong: it stays as it is.
        format.FaultAfterProof = back => back.chunks[0][0] ^= 1;
        Assert.Null(format.Pack(map, chunks, tables));
        format.FaultAfterProof = null;
        Assert.Equal(Apart, ColumnFormat.Look(format.Pack(map, chunks, tables)!).kind);
    }
}
