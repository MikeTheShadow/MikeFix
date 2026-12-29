using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>Packed land that can't be right. The only thing that ever comes out of unpacking beside the right land.</summary>
internal sealed class PackedDataException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Reads numbers one after the other, and never past the end.</summary>
internal ref struct ByteReader(ReadOnlySpan<byte> bytes)
{
    ReadOnlySpan<byte> rest = bytes;

    public readonly bool AtEnd => rest.IsEmpty;
    public readonly ReadOnlySpan<byte> Rest => rest;

    public byte U8()
    {
        if (rest.IsEmpty) throw CutOff();
        byte value = rest[0];
        rest = rest[1..];
        return value;
    }

    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Raw(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Raw(4));

    /// <summary>As in protobuf: 7 bits in each byte, the lowest first. Only the shortest way to write a number is taken.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Varint()
    {
        if (rest.IsEmpty || rest[0] > 127) return Longer();
        ulong value = rest[0];
        rest = rest[1..];
        return value;
    }

    ulong Longer()
    {
        ulong value = 0;
        for (int i = 0; i < 10; i++)
        {
            if (i >= rest.Length) throw CutOff();
            byte next = rest[i];
            value |= (ulong)(next & 127) << 7 * i;
            if (next > 127) continue;
            if (next == 0 || i == 9 && next > 1) break;
            rest = rest[(i + 1)..];
            return value;
        }
        throw new PackedDataException("A number is written in a way it never is");
    }

    public ulong Varint(ulong most)
    {
        ulong value = Varint();
        return value <= most ? value : throw new PackedDataException($"A number is {value}, and may be {most} at most");
    }

    public ReadOnlySpan<byte> Raw(int length)
    {
        if ((uint)length > (uint)rest.Length) throw CutOff();
        var part = rest[..length];
        rest = rest[length..];
        return part;
    }

    static PackedDataException CutOff() => new("The data ends too early");
}

/// <summary>The other way round. The buffer is used again after <see cref="Clear"/>.</summary>
internal sealed class ByteWriter
{
    byte[] bytes = new byte[1 << 12];
    int length;

    public int Length => length;
    public ReadOnlySpan<byte> Span => bytes.AsSpan(0, length);
    public void Clear() => length = 0;
    public void Truncate(int to) => length = to;

    /// <summary>The next so many bytes, for writing. They can hold anything before that.</summary>
    public Span<byte> Next(int count)
    {
        if (count > bytes.Length - length) Array.Resize(ref bytes, checked((int)Math.Max(Math.Min(bytes.Length * 2L, Array.MaxLength), (long)length + count)));
        length += count;
        return bytes.AsSpan(length - count, count);
    }

    public void U8(int value) => Next(1)[0] = (byte)value;
    public void U16(ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(Next(2), value);
    public void U32(uint value) => BinaryPrimitives.WriteUInt32LittleEndian(Next(4), value);

    public void Varint(ulong value)
    {
        const int Longest = 10;
        var room = Next(Longest);
        int used = 0;
        for (; value > 127; value >>= 7) room[used++] = (byte)(value | 128);
        room[used++] = (byte)value;
        length -= Longest - used;
    }

    public void Raw(ReadOnlySpan<byte> value) => value.CopyTo(Next(value.Length));
}
