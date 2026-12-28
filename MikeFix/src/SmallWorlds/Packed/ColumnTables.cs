using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>
/// What was learned about the land of one world: how likely each choice is, which numbers of blocks are the ground, and a dictionary for all that isn't land.
/// Packed columns can only be opened with exactly these tables, so they are never changed. New ones get a new number.
/// </summary>
internal sealed class ColumnTables : IDisposable
{
    /// <summary>All limits of a row lie between 0 and this.</summary>
    public const int Scale = 32768;
    /// <summary>How far one row is from the next. A few places more than limits, so that 8 or 16 can always be compared at once.</summary>
    public const int Step8 = 12, Step16 = 20;
    public const int VoxelRows = 256, GroupRows = 512, LayerRows = 16, MapRows = 128, Contexts = 1 << 17;
    public const int LayerSymbols = 2, MapSymbols = 15;

    const int Version = 1, SumLength = 8, MostOpened = 2 << 20, MostMarks = 65536, MostDictionary = 256 << 10, Level = 9;
    static readonly byte[] title = [.. "MikeFix tables"u8, 0];

    // Each pair: blocks, light. A row holds the limits 0, ..., 32768.
    public readonly ushort[][] Voxels = [Empty(VoxelRows, Step8), Empty(VoxelRows, Step8)], Groups = [Empty(GroupRows, Step16), Empty(GroupRows, Step16)],
        Layers = [Empty(LayerRows, Step16), Empty(LayerRows, Step16)];
    public readonly ushort[] Maps = Empty(MapRows, Step16);
    /// <summary>Which row of <see cref="Voxels"/> goes with which surroundings.</summary>
    public readonly byte[][] Classes = [new byte[Contexts], new byte[Contexts]];
    /// <summary>Blocks that are the highest of their kind: 1 stops the rain, 2 is ground, 4 is rock.</summary>
    public readonly Dictionary<uint, byte> Marks = [];

    public long Number { get; }
    public byte[] DictionaryContent { get; private set; } = [];
    public ZstdDictionary? Dictionary { get; private set; }

    internal ColumnTables(long number) => Number = number;

    static ushort[] Empty(int rows, int step)
    {
        var limits = new ushort[rows * step];
        // Behind the last limit, nothing is ever found.
        Array.Fill(limits, (ushort)Scale);
        for (int i = 0; i < rows; i++) limits[i * step] = 0;
        return limits;
    }

    /// <summary>Every kind of row, with how many symbols it has, in the order in which they are saved.</summary>
    IEnumerable<(ushort[] limits, int rows, int step, int symbols)> Rows()
    {
        foreach (var limits in Voxels) yield return (limits, VoxelRows, Step8, 8);
        foreach (var limits in Groups) yield return (limits, GroupRows, Step16, 16);
        foreach (var limits in Layers) yield return (limits, LayerRows, Step16, LayerSymbols);
        yield return (Maps, MapRows, Step16, MapSymbols);
    }

    /// <summary>Tables that know nothing. Everything can be packed with them, only not as small.</summary>
    public static ColumnTables Even(long number)
    {
        var tables = new ColumnTables(number);
        foreach (var (limits, rows, step, symbols) in tables.Rows())
        {
            for (int row = 0; row < rows; row++)
            for (int i = 1; i < symbols; i++) limits[row * step + i] = (ushort)(i * Scale / symbols);
        }
        return tables;
    }

    public void SetDictionary(byte[] content)
    {
        Dictionary?.Dispose();
        DictionaryContent = content;
        Dictionary = content.Length == 0 ? null : new(content);
    }

    byte[] Opened()
    {
        var writer = new ByteWriter();
        foreach (var (limits, rows, step, symbols) in Rows())
        {
            for (int row = 0; row < rows; row++)
            for (int i = 1; i < symbols; i++) writer.U16(limits[row * step + i]);
        }
        foreach (var classes in Classes) writer.Raw(classes);
        writer.Varint((ulong)Marks.Count);
        foreach (var (block, mark) in Marks.OrderBy(pair => pair.Key))
        {
            writer.U32(block);
            writer.U8(mark);
        }
        writer.Varint((ulong)DictionaryContent.Length);
        writer.Raw(DictionaryContent);
        return writer.Span.ToArray();
    }

    /// <summary>A checksum of what is in memory now.</summary>
    public ulong Sum() => Sum(Opened());

    static ulong Sum(ReadOnlySpan<byte> opened)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(title);
        hash.AppendData(opened);
        Span<byte> result = stackalloc byte[32];
        hash.GetHashAndReset(result);
        return BinaryPrimitives.ReadUInt64BigEndian(result);
    }

    public byte[] Save()
    {
        byte[] opened = Opened();
        using var zstd = new Zstd();
        var writer = new ByteWriter();
        writer.U8(Version);
        writer.Varint((ulong)opened.Length);
        writer.Raw(zstd.Pack(opened, Level));
        BinaryPrimitives.WriteUInt64BigEndian(writer.Next(SumLength), Sum(opened));
        return writer.Span.ToArray();
    }

    /// <exception cref="PackedDataException">If they are damaged</exception>
    public static ColumnTables Load(long number, ReadOnlySpan<byte> saved)
    {
        if (saved.Length < SumLength) throw new PackedDataException("The tables are cut off");
        var reader = new ByteReader(saved[..^SumLength]);
        if (reader.U8() != Version) throw new PackedDataException("The tables have an unknown form");
        int length = (int)reader.Varint(MostOpened);
        byte[] opened;
        using (var zstd = new Zstd()) opened = zstd.Unpack(reader.Rest, length);
        if (opened.Length != length) throw new PackedDataException("The tables have another length");
        if (Sum(opened) != BinaryPrimitives.ReadUInt64BigEndian(saved[^SumLength..])) throw new PackedDataException("The tables are damaged");

        var tables = new ColumnTables(number);
        reader = new(opened);
        foreach (var (limits, rows, step, symbols) in tables.Rows())
        {
            for (int row = 0; row < rows; row++)
            {
                int before = 0;
                for (int i = 1; i < symbols; i++)
                {
                    int limit = reader.U16();
                    // Two equal ones would be a choice that can't be made, and a division by zero.
                    if (limit <= before || limit >= Scale) throw new PackedDataException("The tables have impossible limits");
                    limits[row * step + i] = (ushort)(before = limit);
                }
            }
        }
        foreach (var classes in tables.Classes) reader.Raw(Contexts).CopyTo(classes);
        long last = -1;
        for (int left = (int)reader.Varint(MostMarks); left > 0; left--)
        {
            uint block = reader.U32();
            byte mark = reader.U8();
            if (block <= last || mark is < 1 or > 7) throw new PackedDataException("The tables have impossible marks");
            tables.Marks[block] = mark;
            last = block;
        }
        var dictionary = reader.Raw((int)reader.Varint(MostDictionary));
        if (!reader.AtEnd) throw new PackedDataException("Something is behind the tables");
        if (ZstdDictionary.IsMade(dictionary)) throw new PackedDataException("The tables have an impossible dictionary");
        tables.SetDictionary(dictionary.ToArray());
        return tables;
    }

    public void Dispose() => Dictionary?.Dispose();
}
