using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MikeFix.SmallWorlds.Packed;
using Xunit;
using static MikeFix.Tests.PackedSamples;

namespace MikeFix.Tests;

/// <summary>Tables for one world, from some of its columns. However few they are, everything has to be packable with them.</summary>
public sealed class SmallWorldPackedLearningTests
{
    static ColumnTables Learned(int samples, int threads = 2, SampleKind kind = SampleKind.Ordinary)
    {
        using var learning = new ColumnLearning();
        foreach (int seed in Enumerable.Range(0, samples))
        {
            var (map, chunks) = Column(seed, kind, 4);
            Assert.True(learning.Add(map, chunks));
        }
        return learning.Build(3, threads, CancellationToken.None);
    }

    static int Size(ColumnTables tables, IEnumerable<int> seeds)
    {
        using ColumnFormat format = new(), other = new();
        int size = 0;
        foreach (int seed in seeds)
        {
            var (map, chunks) = Column(seed, SampleKind.Ordinary, 4);
            byte[] packed = format.Pack(map, chunks, tables)!;
            Assert.Equal((ColumnFormat.TakenApart, 3L, 4), ColumnFormat.Look(packed));
            var back = other.Unpack(packed, tables);
            Assert.Equal(map, back.mapChunk);
            Assert.Equal(chunks, back.chunks);
            size += packed.Length;
        }
        return size;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(100)]
    public void Tables_from_few_or_many_columns_can_pack_everything(int samples)
    {
        using var tables = Learned(samples);
        using var loaded = ColumnTables.Load(3, tables.Save());
        Assert.Equal(tables.Sum(), loaded.Sum());
        Size(loaded, [500, 501]);
        // With blocks that weren't in any of them.
        using ColumnFormat format = new(), other = new();
        foreach (var kind in new[] { SampleKind.Noise, SampleKind.Air })
        {
            var (map, chunks) = Column(1, kind, 3);
            var back = other.Unpack(format.Pack(map, chunks, tables)!, loaded);
            Assert.Equal(chunks, back.chunks);
        }
    }

    [Fact]
    public void The_same_columns_give_the_same_tables()
    {
        using ColumnTables one = Learned(12, 1), other = Learned(12, 4), fewer = Learned(11, 4);
        Assert.Equal(one.Save(), other.Save());
        Assert.NotEqual(one.Sum(), fewer.Sum());
    }

    [Fact]
    public void Learning_makes_columns_smaller_that_were_not_in_it()
    {
        using ColumnTables learned = Learned(100), even = ColumnTables.Even(3);
        int with = Size(learned, Enumerable.Range(1000, 25)), without = Size(even, Enumerable.Range(1000, 25));
        Assert.True(with < without * 0.8, $"{with} bytes, and {without} without learning");
        Assert.NotEmpty(learned.DictionaryContent);
        // Soil and grass carry the ground, and stone is the rock.
        Assert.Equal(2, learned.Marks[2001] & 2);
        Assert.Equal(4, learned.Marks[1000] & 4);
        Assert.False(learned.Marks.ContainsKey(0));
    }

    [Fact]
    public void Large_worlds_do_not_make_the_numbers_wrap()
    {
        var counts = new ColumnCounts();
        counts.Layers[0][0] = 5_000_000_000;
        counts.Layers[0][1] = 15_000_000_000;
        for (int i = 0; i < 8; i++) counts.Voxels[1][8 * 777 + i] = i == 2 ? 70_000_000_000 : 10_000_000_000;
        counts.Maps[16 * 127 + 14] = 9_000_000_000;
        counts.Groups[1][16 * 511 + 15] = 9_000_000_000;
        using var tables = new ColumnTables(1);
        ColumnLearning.Finish(tables, counts, 1, CancellationToken.None);
        Assert.InRange(tables.Layers[0][1], 8150, 8250);
        int row = tables.Classes[1][777] * ColumnTables.Step8;
        Assert.InRange(tables.Voxels[1][row + 3] - tables.Voxels[1][row + 2], 15_500, 17_000);
        Assert.True(tables.Maps[20 * 127 + 14] < 100);
        ColumnTables.Load(1, tables.Save()).Dispose();

        Assert.Equal(7, ColumnLearning.MarkOf([3_000_000_000, 5_000_000_000, 1]));
        Assert.Equal(2, ColumnLearning.MarkOf([-3_000_000_000, 5_000_000_000, 0]));
    }

    [Fact]
    public void What_can_not_be_taken_apart_is_not_learned_from()
    {
        using var learning = new ColumnLearning();
        var (map, chunks) = Column(1, SampleKind.Ordinary, 2);
        Assert.False(learning.Add(map, [chunks[0], [0x0B, 0x0C]]));
        Assert.False(learning.Add(map, []));
        Assert.Equal(0, learning.Count);
        Assert.True(learning.Add(map, chunks));
        Assert.Equal(1, learning.Count);
    }

    [Fact]
    public void It_can_be_given_up()
    {
        using var learning = new ColumnLearning();
        var (map, chunks) = Column(1, SampleKind.Ordinary, 2);
        learning.Add(map, chunks);
        Assert.ThrowsAny<OperationCanceledException>(() => learning.Build(1, 1, new CancellationToken(true)));
    }

    [Fact]
    public void Columns_from_everywhere_are_chosen()
    {
        var random = new Random(1);
        var columns = Enumerable.Range(0, 20_000).Select(i => (x: 16000 + random.Next(300), z: 16000 + random.Next(300))).ToList();
        int[] chosen = ColumnLearning.Choose(columns);
        Assert.Equal(600, chosen.Length);
        Assert.Equal(600, chosen.Distinct().Count());
        Assert.Equal(chosen, ColumnLearning.Choose(columns));
        for (int quarter = 0; quarter < 16; quarter++) Assert.Contains(chosen, i => (columns[i].x - 16000) / 75 == quarter % 4 && (columns[i].z - 16000) / 75 == quarter / 4);
        Assert.Equal(Enumerable.Range(0, 50), ColumnLearning.Choose(columns.Take(50).ToList()));
        Assert.Empty(ColumnLearning.Choose([]));
        Assert.Equal(7, ColumnLearning.Choose(columns, 7).Length);
    }
}
