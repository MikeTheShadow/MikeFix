using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using MikeFix.SmallWorlds.Packed;
using Xunit;
using static MikeFix.Tests.PackedSamples;

namespace MikeFix.Tests;

/// <summary>
/// Land that was packed on the day the format was fixed, as files in the folder packed. It has to come back with every later version, or the worlds of players are lost.
/// If one of these tests fails, the code is wrong and never the files. They were written once, with MIKEFIX_WRITE_PACKED=1.
/// </summary>
public sealed class SmallWorldPackedFixedTests : IDisposable
{
    static readonly string folder = Path.Combine(Path.GetDirectoryName(Here())!, "packed");
    static string Here([CallerFilePath] string path = "") => path;

    readonly ColumnFormat format = new();
    readonly ColumnTables tables;

    public SmallWorldPackedFixedTests()
    {
        if (Environment.GetEnvironmentVariable("MIKEFIX_WRITE_PACKED") == "1") Write();
        tables = ColumnTables.Load(7, Read("tables"));
    }

    public void Dispose()
    {
        format.Dispose();
        tables.Dispose();
    }

    static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(folder, name + ".bin"));

    /// <summary>One of everything the format can say.</summary>
    static Dictionary<string, (byte[] map, byte[][] chunks)> Columns()
    {
        var columns = new Dictionary<string, (byte[] map, byte[][] chunks)>
        {
            ["ordinary"] = Column(1, SampleKind.Ordinary, 5), ["air"] = Column(2, SampleKind.Air, 3), ["noise"] = Column(3, SampleKind.Noise, 1), ["low"] = Column(4, SampleKind.Ordinary, 1)
        };
        var (maps, chunks) = Parts(5, SampleKind.Ordinary, 5);
        var fields = chunks.Select(chunk => chunk.Fields()).ToArray();
        fields[0][1] = Field(1, Blocks(List(Enumerable.Range(0, 300).Select(i => (uint)i).ToArray()), SmallWorldFiles.Bytes(1, 9 * 4096), true));
        fields[1][2] = Field(2, Frame(SmallWorldFiles.Bytes(2, 9 * 4096)));
        fields[1][3] = Field(3, Frame(SmallWorldFiles.Bytes(3, 300 * 4)));
        fields[2][2] = Field(2, Frame([]));
        fields[2][3] = Field(3, Frame([]));
        fields[2][16] = Field(16, Blocks(List(1, 2), new byte[4096], false));
        fields[3][1] = Field(1, Blocks(List(5), [], false));
        fields[3][77] = Field(77, 1, 2, 3);
        fields[4][1] = Field(1, Blocks(List(Enumerable.Range(0, 257).Select(i => (uint)i).ToArray()), SmallWorldFiles.Bytes(4, 9 * 4096), false));
        columns["odd"] = (maps.Record(), fields.Select(one => Join(one.Values)).ToArray());
        return columns;
    }

    static Dictionary<string, byte[]> Regions() => new() { ["region"] = SmallWorldPackedRegionTests.Region(1), ["region-whole"] = [0x0B, 1, 2, 3, 0x0C] };

    static void Write()
    {
        Directory.CreateDirectory(folder);
        using var learning = new ColumnLearning();
        for (int seed = 0; seed < 20; seed++)
        {
            var (map, chunks) = Column(seed, SampleKind.Ordinary, 3);
            learning.Add(map, chunks);
        }
        using var made = learning.Build(7, 1, CancellationToken.None);
        using var format = new ColumnFormat();
        File.WriteAllBytes(Path.Combine(folder, "tables.bin"), made.Save());
        foreach (var (name, (map, chunks)) in Columns()) File.WriteAllBytes(Path.Combine(folder, name + ".bin"), format.Pack(map, chunks, made)!);
        var low = Columns()["low"];
        File.WriteAllBytes(Path.Combine(folder, "whole.bin"), format.Pack(low.map, low.chunks, null)!);
        foreach (var (name, region) in Regions()) File.WriteAllBytes(Path.Combine(folder, name + ".bin"), RegionFormat.Pack(region)!);
    }

    [Theory]
    [InlineData("ordinary", ColumnFormat.TakenApart)]
    [InlineData("air", ColumnFormat.TakenApart)]
    [InlineData("noise", ColumnFormat.TakenApart)]
    [InlineData("low", ColumnFormat.TakenApart)]
    [InlineData("odd", ColumnFormat.TakenApart)]
    [InlineData("whole", ColumnFormat.Whole)]
    public void Columns_from_the_first_day_can_be_opened(string name, int kind)
    {
        byte[] packed = Read(name);
        var (map, chunks) = Columns()[name == "whole" ? "low" : name];
        Assert.Equal((kind, kind == ColumnFormat.Whole ? 0L : 7L, chunks.Length), ColumnFormat.Look(packed));
        var back = format.Unpack(packed, tables);
        Assert.Equal(map, back.mapChunk);
        Assert.Equal(chunks.Length, back.chunks.Length);
        Assert.All(chunks.Zip(back.chunks), pair => Assert.True(RecordContent.Same(pair.First, pair.Second)));
        // Any change shows that these files are really looked at.
        packed[^1] ^= 1;
        Assert.Throws<PackedDataException>(() => format.Unpack(packed, tables));
    }

    [Theory]
    [InlineData("region", 1)]
    [InlineData("region-whole", 2)]
    public void Regions_from_the_first_day_can_be_opened(string name, int kind)
    {
        byte[] packed = Read(name);
        Assert.Equal(kind, packed[1]);
        Assert.Equal(Regions()[name], RegionFormat.Unpack(packed));
        packed[^1] ^= 1;
        Assert.Throws<PackedDataException>(() => RegionFormat.Unpack(packed));
    }

    /// <summary>All that a packed column needs besides itself.</summary>
    [Fact]
    public void Tables_from_the_first_day_can_be_opened()
    {
        Assert.NotEmpty(tables.DictionaryContent);
        Assert.NotEmpty(tables.Marks);
        byte[] saved = Read("tables");
        Assert.Equal(System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(saved.AsSpan(^8..)), tables.Sum());
        saved[^1] ^= 1;
        Assert.Throws<PackedDataException>(() => ColumnTables.Load(7, saved));
    }

    /// <summary>A few seconds here, always beginning with the same damage.</summary>
    [Fact]
    public void Damage_is_refused_and_never_gives_other_land()
    {
        using var damage = new PackedDamage(1);
        foreach (var (map, chunks) in Columns().Values) damage.AddColumn(map, chunks, tables, false);
        var low = Columns()["low"];
        damage.AddColumn(low.map, low.chunks, tables, true);
        foreach (var region in Regions().Values) damage.AddRegion(region);
        damage.AddTables(Read("tables"));
        damage.Go(TimeSpan.FromSeconds(4));
        Assert.True(damage.Wrong.Count == 0, string.Join("\n", damage.Wrong));
        Assert.True(damage.Tried > 200);
        Assert.True(damage.Harmless < damage.Tried / 10, $"{damage.Harmless} of {damage.Tried} without effect");
    }
}
