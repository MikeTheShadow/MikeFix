using System;
using System.Buffers.Binary;
using System.Numerics;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>
/// Map regions hold square maps of numbers that change slowly, for climate, ores and so on. Each number is written as the difference from what its
/// neighbours suggest, and bytes of the same weight stand together. Everything else in the record stays as it is.
/// </summary>
internal static class RegionFormat
{
    const int Version = 1, Differences = 1, Whole = 2, SumLength = 8, MostOpened = 16 << 20, MostSide = 4096, Deepest = 2, Level = 9;
    // What follows in the opened frame.
    const byte End = 0, Inside = 1, Numbers = 2, AsItWas = 3;

    [ThreadStatic] static Zstd? zstd, second;
    /// <summary>For tests: called while packing.</summary>
    [ThreadStatic] internal static Action? Fault;

    /// <summary>Null if it has to stay as it is, and also after any error: it would keep all other regions from being packed.</summary>
    public static byte[]? Pack(byte[] region)
    {
        if (region.Length > MostOpened) return null;
        try
        {
            Fault?.Invoke();
            return Proven(Differences, Take(region)) ?? Proven(Whole, region);
        }
        catch (Exception e) when (e is not (AccessViolationException or DllNotFoundException)) { return null; }

        byte[]? Proven(byte kind, ReadOnlySpan<byte> opened)
        {
            if (opened.IsEmpty && kind == Differences || opened.Length > MostOpened) return null;
            var packed = new ByteWriter();
            packed.U8(Version);
            packed.U8(kind);
            packed.Varint((ulong)opened.Length);
            packed.Raw((zstd ??= new()).Pack(opened, Level));
            BinaryPrimitives.WriteUInt64BigEndian(packed.Next(SumLength), RecordContent.SumRegion(region));
            byte[] all = packed.Span.ToArray();
            try { return Unpack(all, second ??= new()).AsSpan().SequenceEqual(region) ? all : null; }
            catch (PackedDataException) { return null; }
        }
    }

    /// <exception cref="PackedDataException">If it is damaged</exception>
    public static byte[] Unpack(ReadOnlySpan<byte> packed) => Unpack(packed, zstd ??= new());

    static byte[] Unpack(ReadOnlySpan<byte> packed, Zstd zstd)
    {
        if (packed.Length < SumLength) throw new PackedDataException("The region is cut off");
        var reader = new ByteReader(packed[..^SumLength]);
        if (reader.U8() != Version) throw new PackedDataException("The region is packed in an unknown way");
        byte kind = reader.U8();
        if (kind is not (Differences or Whole)) throw new PackedDataException("The region is packed in an unknown way");
        int length = (int)reader.Varint(MostOpened);
        byte[] region = zstd.Unpack(reader.Rest, length);
        if (region.Length != length) throw new PackedDataException("The region has another length");
        if (kind == Differences)
        {
            var opened = new ByteReader(region);
            var back = new ByteWriter();
            // Each byte is written once more for each level it is in.
            long left = MostOpened * (Deepest + 1L);
            Restore(ref opened, back, 0, ref left);
            if (!opened.AtEnd) throw new PackedDataException("Something is behind the region");
            region = back.Span.ToArray();
        }
        if (RecordContent.SumRegion(region) != BinaryPrimitives.ReadUInt64BigEndian(packed[^SumLength..])) throw new PackedDataException("The region is damaged");
        return region;
    }

    // ---- packing

    enum Place { Region, Entry, Map, Other }

    /// <summary>What a field holds, by its number. All other fields stay as they are.</summary>
    static Place Below(Place place, ulong field) => place switch
    {
        Place.Region when field is 1 or 2 or 3 or 4 or 5 or 6 or 12 or 13 or 14 or 15 or 17 or 18 => Place.Map,
        Place.Region when field is 8 or 10 or 16 or 21 => Place.Entry,
        Place.Entry when field == 2 => Place.Map,
        _ => Place.Other
    };

    /// <summary>Empty if the record has a form that isn't known.</summary>
    static ReadOnlySpan<byte> Take(byte[] region)
    {
        var writer = new ByteWriter();
        try { Take(region, writer, Place.Region); }
        catch (PackedDataException) { return default; }
        return writer.Span;
    }

    static void Take(ReadOnlySpan<byte> record, ByteWriter writer, Place place)
    {
        var reader = new ByteReader(record);
        while (!reader.AtEnd)
        {
            var from = reader.Rest;
            ulong tag = reader.Varint(uint.MaxValue);
            switch (tag & 7)
            {
                case 0: reader.Varint(); break;
                case 1: reader.Raw(8); break;
                case 2:
                    var value = reader.Raw((int)reader.Varint(int.MaxValue));
                    if (Below(place, tag >> 3) is var below and not Place.Other)
                    {
                        int start = writer.Length;
                        try
                        {
                            writer.U8(Inside);
                            writer.Varint(tag);
                            Take(value, writer, below);
                            continue;
                        }
                        catch (PackedDataException)
                        {
                            writer.Truncate(start);
                        }
                    }
                    if (place == Place.Map && tag >> 3 == 1 && TakeNumbers(value, writer, tag)) continue;
                    break;
                case 5: reader.Raw(4); break;
                default: throw new PackedDataException("Groups are not known");
            }
            var field = from[..(from.Length - reader.Rest.Length)];
            writer.U8(AsItWas);
            writer.Varint((ulong)field.Length);
            writer.Raw(field);
        }
        writer.U8(End);
    }

    static bool TakeNumbers(ReadOnlySpan<byte> value, ByteWriter writer, ulong tag)
    {
        // Each number ends with a byte below 128.
        int count = 0;
        foreach (byte next in value) count += next < 128 ? 1 : 0;
        int side = (int)Math.Sqrt(count);
        if (side is < 2 or > MostSide || side * side != count) return false;
        var numbers = new int[count];
        var differences = new uint[count];
        var reader = new ByteReader(value);
        uint all = 0;
        for (int i = 0; i < count; i++)
        {
            ulong number;
            // Kept as it is then.
            try { number = reader.Varint(); }
            catch (PackedDataException) { return false; }
            numbers[i] = unchecked((int)number);
            if (unchecked((ulong)(long)numbers[i]) != number) return false;
            int difference = unchecked(numbers[i] - Expected(numbers, i, side));
            all |= differences[i] = unchecked((uint)(difference << 1 ^ difference >> 31));
        }
        // Something without an end is behind the last one.
        if (!reader.AtEnd) return false;
        int bytes = Math.Max(1, 4 - BitOperations.LeadingZeroCount(all) / 8);
        writer.U8(Numbers);
        writer.Varint(tag);
        writer.Varint((ulong)side);
        writer.U8(bytes);
        for (int weight = 0; weight < bytes; weight++)
        {
            var part = writer.Next(count);
            for (int i = 0; i < count; i++) part[i] = (byte)(differences[i] >> 8 * weight);
        }
        return true;
    }

    /// <summary>What the numbers to the left and above suggest: the middle one of left, above, and left + above - the one between them.</summary>
    static int Expected(int[] numbers, int at, int side)
    {
        bool left = at % side > 0, above = at >= side;
        int w = left ? numbers[at - 1] : above ? numbers[at - side] : 0;
        int n = above ? numbers[at - side] : w;
        int nw = left && above ? numbers[at - side - 1] : n;
        int least = Math.Min(w, n), most = Math.Max(w, n);
        return nw >= most ? least : nw <= least ? most : unchecked(w + n - nw);
    }

    // ---- unpacking

    /// <param name="left">What all levels together may still write</param>
    static void Restore(ref ByteReader reader, ByteWriter writer, int depth, ref long left)
    {
        while (true)
        {
            byte mark = reader.U8();
            if (mark == End) return;
            if (mark == AsItWas)
            {
                var field = reader.Raw((int)reader.Varint(MostOpened));
                Take(ref left, field.Length);
                writer.Raw(field);
                Limit(writer);
                continue;
            }
            if (mark is not (Inside or Numbers) || mark == Inside && depth == Deepest) throw new PackedDataException("The region has an unknown form");
            ulong tag = reader.Varint(uint.MaxValue);
            var inner = new ByteWriter();
            if (mark == Inside) Restore(ref reader, inner, depth + 1, ref left);
            else RestoreNumbers(ref reader, inner, ref left);
            Take(ref left, inner.Span.Length);
            writer.Varint(tag);
            writer.Varint((ulong)inner.Span.Length);
            writer.Raw(inner.Span);
            Limit(writer);
        }
    }

    static void Take(ref long left, int length)
    {
        left -= length;
        if (left < 0) throw new PackedDataException("The region is larger than any can be");
    }

    static void RestoreNumbers(ref ByteReader reader, ByteWriter writer, ref long left)
    {
        int side = (int)reader.Varint(MostSide), bytes = reader.U8(), count = side * side;
        if (side < 2 || bytes is < 1 or > 4) throw new PackedDataException("The region has an impossible map");
        var parts = reader.Raw(count * bytes);
        var numbers = new int[count];
        for (int i = 0; i < count; i++)
        {
            uint difference = 0;
            for (int weight = 0; weight < bytes; weight++) difference |= (uint)parts[weight * count + i] << 8 * weight;
            numbers[i] = unchecked((int)(difference >> 1 ^ (uint)-(int)(difference & 1)) + Expected(numbers, i, side));
            writer.Varint(unchecked((ulong)(long)numbers[i]));
            if ((i & 0xFFFF) != 0) continue;
            Limit(writer);
            if (writer.Span.Length > left) Take(ref left, writer.Span.Length);
        }
    }

    static void Limit(ByteWriter writer)
    {
        if (writer.Span.Length > MostOpened) throw new PackedDataException("The region is larger than any can be");
    }
}
