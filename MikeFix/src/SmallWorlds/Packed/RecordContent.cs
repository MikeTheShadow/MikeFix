using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>
/// The content of records of the game: everything that is in them, with zstd's frames opened, because another version of zstd makes other frames of the same land.
/// It decides whether something came back right, so it shares nothing with the code that packs. The order of the bytes is part of the format: never change it.
/// </summary>
internal static class RecordContent
{
    const int MostOpened = 128 << 20;

    [ThreadStatic] static Zstd? zstd;
    [ThreadStatic] static byte[]? listBuffer, planesBuffer;

    static readonly byte[] column = [.. "MikeFix column"u8, 0], region = [.. "MikeFix region"u8, 0];

    /// <summary>The sum of a column whose chunks are taken apart. Null if one of them is anything but understood completely.</summary>
    /// <param name="head">As it stands in the packed record</param>
    /// <param name="chunks">From below</param>
    public static ulong? SumOpened(ReadOnlySpan<byte> head, byte[] mapChunk, IReadOnlyList<byte[]> chunks)
    {
        using var hash = Begin(head, mapChunk);
        try
        {
            foreach (var chunk in chunks)
            {
                var fields = new Fields(chunk);
                while (fields.Next()) fields.AddTo(hash);
                hash.AppendData([3]);
            }
        }
        catch (PackedDataException)
        {
            return null;
        }
        return End(hash);
    }

    /// <summary>The sum of a column whose records are kept as they are.</summary>
    public static ulong SumWhole(ReadOnlySpan<byte> head, byte[] mapChunk, IReadOnlyList<byte[]> chunks)
    {
        using var hash = Begin(head, mapChunk);
        foreach (var chunk in chunks) AddWithLength(hash, chunk);
        return End(hash);
    }

    public static ulong SumRegion(ReadOnlySpan<byte> record)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(region);
        hash.AppendData(record);
        return End(hash);
    }

    /// <summary>If two chunks hold the same. The game can't tell them apart then.</summary>
    public static bool Same(byte[] chunk, byte[] other)
    {
        if (chunk.AsSpan().SequenceEqual(other)) return true;
        try
        {
            Fields one = new(chunk), two = new(other);
            while (one.Next())
            {
                // Both are opened into the same buffers.
                byte[] list = one.List.ToArray(), content = one.Content.ToArray();
                if (!two.Next() || one.Kind != two.Kind || one.Number != two.Number || one.Compressed != two.Compressed || one.HasPlanes != two.HasPlanes) return false;
                if (!two.List.SequenceEqual(list) || !two.Content.SequenceEqual(content)) return false;
            }
            return !two.Next();
        }
        catch (PackedDataException)
        {
            return false;
        }
    }

    static IncrementalHash Begin(ReadOnlySpan<byte> head, byte[] mapChunk)
    {
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(column);
        hash.AppendData(head);
        AddWithLength(hash, mapChunk);
        return hash;
    }

    static void AddWithLength(IncrementalHash hash, ReadOnlySpan<byte> content)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, content.Length);
        hash.AppendData(length);
        hash.AppendData(content);
    }

    static ulong End(IncrementalHash hash)
    {
        Span<byte> result = stackalloc byte[32];
        hash.GetHashAndReset(result);
        return BinaryPrimitives.ReadUInt64BigEndian(result);
    }

    enum FieldKind : byte { AsItIs, WithList, Light }

    /// <summary>The fields of one chunk, one after the other. What it shows is only there until the next one.</summary>
    ref struct Fields(ReadOnlySpan<byte> record)
    {
        const int Blocks = 1, Light = 2, LightList = 3, Fluids = 16;

        ByteReader reader = new(record);

        public FieldKind Kind;
        public byte Number;
        /// <summary>For blocks and fluids: if the list is compressed, and if there is a frame of planes.</summary>
        public bool Compressed, HasPlanes;
        public ReadOnlySpan<byte> List;
        /// <summary>The whole field with its tag, or what was in the frame.</summary>
        public ReadOnlySpan<byte> Content;

        /// <exception cref="PackedDataException">If it isn't understood</exception>
        public bool Next()
        {
            if (reader.AtEnd) return false;
            var from = reader.Rest;
            ulong tag = reader.Varint(uint.MaxValue), number = tag >> 3;
            if (number == 0) throw new PackedDataException("There is no field 0");
            (Kind, Number, Compressed, HasPlanes) = (FieldKind.AsItIs, 0, false, false);
            List = default;
            ReadOnlySpan<byte> value = default;
            switch (tag & 7)
            {
                case 0: reader.Varint(); break;
                case 1: reader.Raw(8); break;
                case 2: value = reader.Raw((int)reader.Varint(int.MaxValue)); break;
                case 5: reader.Raw(4); break;
                default: throw new PackedDataException("Groups are not known");
            }
            Content = from[..(from.Length - reader.Rest.Length)];
            if ((tag & 7) != 2) return true;
            if (number is Light or LightList && !value.IsEmpty)
            {
                (Kind, Number) = (FieldKind.Light, (byte)number);
                Content = Open(value, ref planesBuffer);
            }
            else if (number is Blocks or Fluids && !(value.Length == 4 && value.IndexOfAnyExcept((byte)0) < 0)) TakeApart((byte)number, value);
            return true;
        }

        void TakeApart(byte number, ReadOnlySpan<byte> value)
        {
            if (value.Length < 4) throw new PackedDataException("Blocks without a list");
            long length = BinaryPrimitives.ReadInt32LittleEndian(value);
            Compressed = length > 0;
            if (length == 0 || Math.Abs(length) > value.Length - 4) throw new PackedDataException("The list is longer than the field");
            var list = value.Slice(4, (int)Math.Abs(length));
            var planes = value[(4 + list.Length)..];
            (Kind, Number, HasPlanes) = (FieldKind.WithList, number, !planes.IsEmpty);
            List = Compressed ? Open(list, ref listBuffer) : list;
            Content = HasPlanes ? Open(planes, ref planesBuffer) : default;
        }

        static ReadOnlySpan<byte> Open(ReadOnlySpan<byte> frame, ref byte[]? buffer)
        {
            byte[] room = buffer ?? [];
            int length = (zstd ??= new()).Unpack(frame, MostOpened, ref room);
            // One huge chunk is no reason to keep that much for good.
            buffer = room.Length > 1 << 20 ? null : room;
            return room.AsSpan(0, length);
        }

        public readonly void AddTo(IncrementalHash hash)
        {
            switch (Kind)
            {
                case FieldKind.AsItIs:
                    hash.AppendData([0]);
                    break;
                case FieldKind.WithList:
                    hash.AppendData([1, Number, Compressed ? (byte)1 : (byte)0]);
                    AddWithLength(hash, List);
                    hash.AppendData([HasPlanes ? (byte)1 : (byte)0]);
                    break;
                case FieldKind.Light:
                    hash.AppendData([2, Number]);
                    break;
            }
            AddWithLength(hash, Content);
        }
    }
}
