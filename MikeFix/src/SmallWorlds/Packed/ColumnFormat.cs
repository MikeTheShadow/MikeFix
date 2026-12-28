using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>
/// A column: a map chunk and all chunks above it, packed into one record. Either taken apart, with the tables of the world, or kept whole and only compressed.
/// Nobody gets a packed column that hasn't been unpacked again and compared, and nobody gets land out of one whose checksum doesn't fit.
///
/// One instance for each thread. What the bytes mean is fixed for good, because worlds are made of them.
/// </summary>
internal sealed class ColumnFormat : IDisposable
{
    public const int TakenApart = 1, Whole = 2;
    /// <summary>More chunks than that stay as they are.</summary>
    public const int MostChunks = 1024;

    const int Version = 1, SumLength = 8, MostCore = 16 << 20, MostRest = 64 << 20, MostColumn = 128 << 20, Level = 9, PlaneBytes = 4096, MostBits = 8, MostOtherBits = 32;

    // What the rest is made of. From 200 on: maps, in the order of the core.
    const byte End = 0, AsItWas = 1, NoBlocks = 10, NoFluids = 11, FluidsOpen = 12, FluidsCompressed = 13, BlocksOpen = 14, BlocksCompressed = 15, LightEmpty = 16, Light = 17, LightListEmpty = 18, LightList = 19,
        ManyLight = 20, ManyLightList = 21, ManyBlocksOpen = 22, ManyBlocksCompressed = 23, FirstMap = 200;

    /// <summary>The numbers of the fields that are maps, in the order of the core. The last two are bytes, the others single numbers.</summary>
    static ReadOnlySpan<int> MapFields => [3, 7, 13, 12, 11, 18];
    const int NumberMaps = 4, CaveMap = 4, SnowMap = 5;

    /// <summary>What is needed for one direction, so that packing and proving share nothing.</summary>
    sealed class Side : IDisposable
    {
        public readonly ColumnParts Parts = new();
        public readonly ByteWriter Rest = new(), Record = new(), Value = new();
        public byte[] Opened = [], List = [];
        public readonly byte[] Planes = new byte[MostBits * PlaneBytes];
        public readonly Zstd Plain = new();
        // Few: a world has new tables only every now and then.
        readonly Dictionary<ColumnTables, (ColumnCoder, Zstd)> with = [];

        public (ColumnCoder coder, Zstd zstd) With(ColumnTables tables)
        {
            if (!with.TryGetValue(tables, out var pair)) with[tables] = pair = (new(tables), new(tables.Dictionary));
            return pair;
        }

        public void Dispose()
        {
            Plain.Dispose();
            foreach (var (_, zstd) in with.Values) zstd.Dispose();
        }
    }

    readonly Side side = new();
    Side? proving;

    /// <summary>For tests: how zstd packs what the game gets.</summary>
    internal int GameLevel = Zstd.GameLevel;
    /// <summary>For tests: changes what goes into the core, and what comes out of the proof.</summary>
    internal Action<ColumnParts>? Fault;
    internal Action<(byte[] mapChunk, byte[][] chunks)>? FaultAfterProof;

    /// <summary>For tests: nothing may depend on what was in the buffers.</summary>
    internal void FillWithRubbish()
    {
        foreach (var one in new[] { side, proving })
        {
            if (one == null) continue;
            foreach (var bytes in new[] { one.Opened, one.List, one.Planes, one.Parts.Voxels[0], one.Parts.Voxels[1] }) Array.Fill(bytes, (byte)0xAA);
            Array.Fill(one.Parts.Maps, 0xAAAAAAAA);
            foreach (var list in one.Parts.Palettes.SelectMany(lists => lists))
            {
                (list.Bits, list.Count) = (7, 77);
                Array.Fill(list.Ids, 0xAAAAAAAA);
            }
        }
    }

    public void Dispose()
    {
        side.Dispose();
        proving?.Dispose();
    }

    // ---- the head

    /// <summary>What a packed column says about itself.</summary>
    /// <returns>The number of the tables it needs, or 0</returns>
    /// <exception cref="PackedDataException">If it isn't one</exception>
    public static (int kind, long tables, int chunks) Look(ReadOnlySpan<byte> packed)
    {
        var reader = new ByteReader(packed);
        return ReadHead(ref reader);
    }

    static (int kind, long tables, int chunks) ReadHead(ref ByteReader reader)
    {
        if (reader.U8() != Version) throw new PackedDataException("The column is packed in an unknown way");
        int kind = reader.U8();
        if (kind is not (TakenApart or Whole)) throw new PackedDataException("The column is packed in an unknown way");
        long tables = (long)reader.Varint(long.MaxValue);
        if (tables == 0 != (kind == Whole)) throw new PackedDataException("The column names impossible tables");
        int chunks = (int)reader.Varint((ulong)(kind == Whole ? MostChunks : ColumnParts.MostHeight));
        // Where nothing is above the map chunk yet, it is kept whole.
        return chunks > 0 || kind == Whole ? (kind, tables, chunks) : throw new PackedDataException("The column has no chunks");
    }

    static ByteWriter Head(int kind, long tables, int chunks)
    {
        var packed = new ByteWriter();
        packed.U8(Version);
        packed.U8(kind);
        packed.Varint((ulong)tables);
        packed.Varint((ulong)chunks);
        return packed;
    }

    // ---- packing

    /// <summary>Null if the records have to stay as they are.</summary>
    /// <param name="chunks">All of the column, from below. There can be none yet</param>
    /// <param name="tables">Null: only kept whole</param>
    public byte[]? Pack(byte[] mapChunk, IReadOnlyList<byte[]> chunks, ColumnTables? tables)
    {
        if (chunks.Count > MostChunks || mapChunk.LongLength + chunks.Sum(chunk => chunk.LongLength) > MostColumn) return null;
        return (tables == null || chunks.Count is 0 or > ColumnParts.MostHeight ? null : Proven(() => PackApart(mapChunk, chunks, tables), mapChunk, chunks, tables))
            ?? Proven(() => PackWhole(mapChunk, chunks), mapChunk, chunks, null);
    }

    /// <summary>Null if it doesn't come back, and also after any error: what isn't packed is only larger, but an error would keep all other columns from being packed as well.</summary>
    byte[]? Proven(Func<byte[]?> pack, byte[] mapChunk, IReadOnlyList<byte[]> chunks, ColumnTables? tables)
    {
        try { return pack() is { } packed && Comes(packed, mapChunk, chunks, tables) ? packed : null; }
        catch (Exception e) when (e is not (AccessViolationException or DllNotFoundException)) { return null; }
    }

    /// <summary>If all of it comes back, unpacked by the other side.</summary>
    bool Comes(byte[] packed, byte[] mapChunk, IReadOnlyList<byte[]> chunks, ColumnTables? tables)
    {
        try
        {
            var back = Unpack(packed, tables, proving ??= new());
            FaultAfterProof?.Invoke(back);
            if (!back.mapChunk.AsSpan().SequenceEqual(mapChunk) || back.chunks.Length != chunks.Count) return false;
            for (int i = 0; i < chunks.Count; i++)
            {
                if (!RecordContent.Same(chunks[i], back.chunks[i])) return false;
            }
            return true;
        }
        catch (PackedDataException)
        {
            return false;
        }
    }

    byte[]? PackWhole(byte[] mapChunk, IReadOnlyList<byte[]> chunks)
    {
        var packed = Head(Whole, 0, chunks.Count);
        ulong sum = RecordContent.SumWhole(packed.Span, mapChunk, chunks);
        var rest = side.Rest;
        rest.Clear();
        foreach (var record in chunks.Prepend(mapChunk))
        {
            rest.Varint((ulong)record.Length);
            rest.Raw(record);
        }
        if (rest.Span.Length > MostColumn) return null;
        packed.Varint((ulong)rest.Span.Length);
        packed.Raw(side.Plain.Pack(rest.Span, Level));
        BinaryPrimitives.WriteUInt64BigEndian(packed.Next(SumLength), sum);
        return packed.Span.ToArray();
    }

    byte[]? PackApart(byte[] mapChunk, IReadOnlyList<byte[]> chunks, ColumnTables tables)
    {
        var packed = Head(TakenApart, tables.Number, chunks.Count);
        // First of all, from the originals: whatever goes wrong after this can't be in it.
        if (RecordContent.SumOpened(packed.Span, mapChunk, chunks) is not { } sum || !Take(mapChunk, chunks)) return null;
        Fault?.Invoke(side.Parts);
        var (coder, zstd) = side.With(tables);
        byte[]? core = coder.Pack(side.Parts);
        var rest = side.Rest.Span;
        if (core == null || core.Length > MostCore || rest.Length > MostRest) return null;
        packed.Varint((ulong)core.Length);
        packed.Raw(core);
        packed.Varint((ulong)rest.Length);
        packed.Raw(zstd.Pack(rest, Level));
        BinaryPrimitives.WriteUInt64BigEndian(packed.Next(SumLength), sum);
        return packed.Span.ToArray();
    }

    /// <summary>Splits a column into what the core packs, and the rest. False if anything in it has a form that isn't known.</summary>
    internal bool Take(byte[] mapChunk, IReadOnlyList<byte[]> chunks, out ColumnParts parts, out ReadOnlySpan<byte> rest)
    {
        bool taken = chunks.Count is > 0 and <= ColumnParts.MostHeight && Take(mapChunk, chunks);
        parts = side.Parts;
        rest = side.Rest.Span;
        return taken;
    }

    bool Take(byte[] mapChunk, IReadOnlyList<byte[]> chunks)
    {
        side.Rest.Clear();
        side.Parts.Reset(chunks.Count);
        try
        {
            if (!TakeMaps(mapChunk)) return false;
            for (int i = 0; i < chunks.Count; i++)
            {
                if (!TakeChunk(chunks[i], i)) return false;
                // Each of the game's frames may open to that much, and all of them together to more than fits into any buffer.
                if (side.Rest.Span.Length > MostRest) return false;
            }
            return true;
        }
        catch (PackedDataException)
        {
            return false;
        }
    }

    /// <summary>One field of a record of the game.</summary>
    ref struct Field
    {
        public int Number, Type;
        /// <summary>For numbers.</summary>
        public ulong Single;
        /// <summary>For everything that has a length.</summary>
        public ReadOnlySpan<byte> Value;
        /// <summary>With its tag, as it stands there.</summary>
        public ReadOnlySpan<byte> All;

        public static Field Read(ref ByteReader reader)
        {
            var from = reader.Rest;
            ulong tag = reader.Varint(uint.MaxValue);
            var field = new Field { Number = (int)(tag >> 3), Type = (int)(tag & 7) };
            switch (field.Type)
            {
                case 0: field.Single = reader.Varint(); break;
                case 1: reader.Raw(8); break;
                case 2: field.Value = reader.Raw((int)reader.Varint(int.MaxValue)); break;
                case 5: reader.Raw(4); break;
                default: throw new PackedDataException("Groups are not known");
            }
            if (field.Number == 0) throw new PackedDataException("There is no field 0");
            field.All = from[..(from.Length - reader.Rest.Length)];
            return field;
        }
    }

    void Keep(ReadOnlySpan<byte> field)
    {
        side.Rest.U8(AsItWas);
        side.Rest.Varint((ulong)field.Length);
        side.Rest.Raw(field);
    }

    /// <summary>The other way round: only what <see cref="Keep"/> was given can stand there.</summary>
    static void CheckKept(ref ByteReader rest, bool inMapChunk)
    {
        var reader = new ByteReader(rest.Raw((int)rest.Varint(MostRest)));
        var field = Field.Read(ref reader);
        if (!reader.AtEnd || (inMapChunk ? MapOf(field) >= 0 : IsTaken(field.Number))) throw Impossible;
    }

    /// <summary>Fields of a chunk that have marks of their own.</summary>
    static bool IsTaken(int number) => number is 1 or 2 or 3 or 16;

    /// <summary>Which map of the core this field of a map chunk belongs to, or less than 0.</summary>
    static int MapOf(in Field field)
    {
        int map = MapFields.IndexOf(field.Number);
        bool isMap = map >= 0 && (map < NumberMaps ? field.Type == 0 : field.Type == 2 && field.Value.Length == (map == CaveMap ? ColumnParts.Layer : ColumnParts.Layer * 4));
        return isMap ? map : -1;
    }

    bool TakeMaps(byte[] mapChunk)
    {
        var reader = new ByteReader(mapChunk);
        int taken = 0;
        while (!reader.AtEnd)
        {
            var field = Field.Read(ref reader);
            int map = MapOf(field);
            if (map < 0)
            {
                Keep(field.All);
                continue;
            }
            var numbers = side.Parts.Maps.AsSpan(map * ColumnParts.Layer, ColumnParts.Layer);
            if ((taken & 1 << map) != 0) return false;
            taken |= 1 << map;
            side.Rest.U8(FirstMap + map);
            for (int i = 0; i < ColumnParts.Layer; i++)
            {
                if (map == CaveMap) numbers[i] = field.Value[i];
                else if (map == SnowMap) numbers[i] = BinaryPrimitives.ReadUInt32LittleEndian(field.Value[(i * 4)..]);
                else
                {
                    if (i > 0) field = Field.Read(ref reader);
                    if (field.Number != MapFields[map] || field.Type != 0 || field.Single > uint.MaxValue) return false;
                    numbers[i] = (uint)field.Single;
                }
            }
        }
        side.Rest.U8(End);
        return true;
    }

    bool TakeChunk(byte[] chunk, int at)
    {
        var parts = side.Parts;
        var rest = side.Rest;
        var light = parts.Palettes[1][at];
        bool many = HasManyLights(chunk);
        int taken = 0;
        bool hasList = false;
        var reader = new ByteReader(chunk);
        while (!reader.AtEnd)
        {
            var field = Field.Read(ref reader);
            if (!IsTaken(field.Number))
            {
                Keep(field.All);
                continue;
            }
            if (field.Type != 2 || (taken & 1 << field.Number) != 0) return false;
            taken |= 1 << field.Number;
            if (field.Number is 1 or 16)
            {
                if (!TakeBlocks(field.Value, at, field.Number == 16)) return false;
                continue;
            }
            bool isList = field.Number == 3;
            if (field.Value.IsEmpty)
            {
                rest.U8(isList ? LightListEmpty : LightEmpty);
                continue;
            }
            var opened = Open(field.Value, ref side.Opened);
            if (many)
            {
                rest.U8(isList ? ManyLightList : ManyLight);
                rest.Varint((ulong)opened.Length);
                rest.Raw(opened);
            }
            else if (isList)
            {
                hasList = !opened.IsEmpty;
                if (hasList && !ReadList(opened, light)) return false;
                rest.U8(LightList);
                rest.Varint((ulong)opened.Length);
                rest.Raw(opened);
            }
            else
            {
                if (opened.Length % PlaneBytes != 0) return false;
                light.Bits = opened.Length / PlaneBytes;
                if (light.Bits > 0) ColumnParts.FromPlanes(opened, light.Bits, parts.VoxelsOf(1, at));
                rest.U8(Light);
                rest.U8(light.Bits);
            }
        }
        rest.U8(End);
        return FitsLight(light, hasList) && !parts.HasImpossible(1, at);
    }

    /// <summary>Light with bits needs a list for them. Without bits, all is the first of the list, or 0 if that is empty or not there: the game has both.</summary>
    static bool FitsLight(ColumnParts.Palette light, bool hasList)
    {
        if (light.Bits == 0) light.Count = 1;
        return light.Bits == 0 || hasList && light.Count <= 1 << light.Bits;
    }

    static bool ReadList(ReadOnlySpan<byte> list, ColumnParts.Palette palette)
    {
        if (list.IsEmpty || list.Length % 4 != 0 || list.Length / 4 > ColumnParts.MostKinds) return false;
        palette.Count = list.Length / 4;
        for (int i = 0; i < palette.Count; i++) palette.Ids[i] = BinaryPrimitives.ReadUInt32LittleEndian(list[(i * 4)..]);
        return true;
    }

    ReadOnlySpan<byte> Open(ReadOnlySpan<byte> frame, ref byte[] buffer)
    {
        int length = side.Plain.Unpack(frame, MostRest, ref buffer);
        return buffer.AsSpan(0, length);
    }

    /// <summary>More than a byte can name. Then the light goes with the rest.</summary>
    bool HasManyLights(byte[] chunk)
    {
        var reader = new ByteReader(chunk);
        while (!reader.AtEnd)
        {
            var field = Field.Read(ref reader);
            if (field.Number is not (2 or 3) || field.Value.IsEmpty) continue;
            if (Open(field.Value, ref side.Opened).Length > (field.Number == 2 ? MostBits * PlaneBytes : ColumnParts.MostKinds * 4)) return true;
        }
        return false;
    }

    bool TakeBlocks(ReadOnlySpan<byte> value, int at, bool fluids)
    {
        if (value.Length < 4) return false;
        long length = BinaryPrimitives.ReadInt32LittleEndian(value);
        if (length == 0)
        {
            if (value.Length != 4) return false;
            side.Rest.U8(fluids ? NoFluids : NoBlocks);
            return true;
        }
        if (Math.Abs(length) > value.Length - 4) return false;
        bool compressed = length > 0;
        var list = value.Slice(4, (int)Math.Abs(length));
        var frame = value[(4 + list.Length)..];
        if (compressed) list = Open(list, ref side.List);
        var planes = frame.IsEmpty ? default : Open(frame, ref side.Opened);
        int bits = planes.Length / PlaneBytes;
        if (list.IsEmpty || list.Length % 4 != 0 || planes.Length % PlaneBytes != 0 || bits > MostOtherBits) return false;
        bool many = !fluids && (list.Length / 4 > ColumnParts.MostKinds || bits > MostBits);
        if (!fluids && !many)
        {
            var palette = side.Parts.Palettes[0][at];
            ReadList(list, palette);
            palette.Bits = bits;
            if (palette.Count > 1 << bits) return false;
            if (bits > 0) ColumnParts.FromPlanes(planes, bits, side.Parts.VoxelsOf(0, at));
            if (side.Parts.HasImpossible(0, at)) return false;
        }
        side.Rest.U8((fluids ? FluidsOpen : many ? ManyBlocksOpen : BlocksOpen) + (compressed ? 1 : 0));
        side.Rest.Varint((ulong)list.Length);
        side.Rest.Varint((ulong)bits);
        side.Rest.U8(frame.IsEmpty ? 0 : 1);
        side.Rest.Raw(list);
        if (fluids || many) side.Rest.Raw(planes);
        return true;
    }

    // ---- unpacking

    /// <summary>The records of the game, with everything that was in them.</summary>
    /// <param name="tables">The ones that <see cref="Look"/> names</param>
    /// <exception cref="PackedDataException">If it is damaged, or needs other tables</exception>
    public (byte[] mapChunk, byte[][] chunks) Unpack(ReadOnlySpan<byte> packed, ColumnTables? tables) => Unpack(packed, tables, side);

    (byte[] mapChunk, byte[][] chunks) Unpack(ReadOnlySpan<byte> packed, ColumnTables? tables, Side side)
    {
        if (packed.Length < SumLength) throw new PackedDataException("The column is cut off");
        var reader = new ByteReader(packed[..^SumLength]);
        var (kind, number, chunks) = ReadHead(ref reader);
        var head = packed[..(packed.Length - SumLength - reader.Rest.Length)];
        ulong sum = BinaryPrimitives.ReadUInt64BigEndian(packed[^SumLength..]);
        if (kind == Whole)
        {
            var whole = Unpack(ref reader, side.Plain, MostColumn, side);
            var records = new byte[chunks + 1][];
            for (int i = 0; i < records.Length; i++) records[i] = whole.Raw((int)whole.Varint(MostColumn)).ToArray();
            if (!whole.AtEnd) throw new PackedDataException("Something is behind the column");
            byte[][] above = records[1..];
            return RecordContent.SumWhole(head, records[0], above) == sum ? (records[0], above) : throw new PackedDataException("The column is damaged");
        }

        if (tables == null || tables.Number != number) throw new PackedDataException($"The column needs the tables {number}");
        var (coder, zstd) = side.With(tables);
        var core = reader.Raw((int)reader.Varint(MostCore));
        var rest = Unpack(ref reader, zstd, MostRest, side);
        side.Parts.Reset(chunks);
        var lists = rest;
        int maps = ReadLists(ref lists, side.Parts);
        coder.Unpack(core, side.Parts);
        byte[] mapChunk = WriteMapChunk(ref rest, side, maps);
        var all = new byte[chunks][];
        for (int i = 0; i < chunks; i++) all[i] = WriteChunk(ref rest, side, i);
        // From the finished records, so that nothing is between the check and whoever gets them.
        return RecordContent.SumOpened(head, mapChunk, all) == sum ? (mapChunk, all) : throw new PackedDataException("The column is damaged");
    }

    /// <summary>Length and frame, up to the end.</summary>
    static ByteReader Unpack(ref ByteReader reader, Zstd zstd, int most, Side side)
    {
        int length = (int)reader.Varint((ulong)most);
        if (zstd.Unpack(reader.Rest, length, ref side.Opened) != length) throw new PackedDataException("The column has another length");
        return new(side.Opened.AsSpan(0, length));
    }

    /// <summary>
    /// The map chunk without its maps, for whoever only wants to know something small about it: a tenth of the work. The checksum of the content can't be compared here, so this must
    /// never be saved.
    /// </summary>
    /// <exception cref="PackedDataException">If it is damaged, or needs other tables</exception>
    public byte[] Outline(ReadOnlySpan<byte> packed, ColumnTables? tables)
    {
        if (packed.Length < SumLength) throw new PackedDataException("The column is cut off");
        var reader = new ByteReader(packed[..^SumLength]);
        var (kind, number, _) = ReadHead(ref reader);
        if (kind == Whole)
        {
            var whole = Unpack(ref reader, side.Plain, MostColumn, side);
            return whole.Raw((int)whole.Varint(MostColumn)).ToArray();
        }
        if (tables == null || tables.Number != number) throw new PackedDataException($"The column needs the tables {number}");
        reader.Raw((int)reader.Varint(MostCore));
        var rest = Unpack(ref reader, side.With(tables).zstd, MostRest, side);
        var record = side.Record;
        record.Clear();
        for (byte mark; (mark = rest.U8()) != End;)
        {
            if (mark == AsItWas) record.Raw(rest.Raw((int)rest.Varint(MostRest)));
            else if (mark is < FirstMap or >= FirstMap + ColumnParts.MapCount) throw Impossible;
        }
        return record.Span.ToArray();
    }

    static PackedDataException Impossible => new("The column has an impossible form");

    /// <summary>Goes through all of the rest once and checks it. The core needs the lists before it can begin.</summary>
    /// <returns>A bit for each map that is there</returns>
    static int ReadLists(ref ByteReader rest, ColumnParts parts)
    {
        int maps = 0;
        for (byte mark; (mark = rest.U8()) != End;)
        {
            if (mark == AsItWas) CheckKept(ref rest, inMapChunk: true);
            else if (mark >= FirstMap && mark < FirstMap + ColumnParts.MapCount && (maps & 1 << mark - FirstMap) == 0) maps |= 1 << mark - FirstMap;
            else throw Impossible;
        }
        for (int at = 0; at < parts.Height; at++)
        {
            var light = parts.Palettes[1][at];
            // Each of 1, 2, 3 and 16 at most once.
            int seen = 0;
            bool hasList = false, few = false, many = false, isMany = false;
            for (byte mark; (mark = rest.U8()) != End;)
            {
                if (mark == AsItWas)
                {
                    CheckKept(ref rest, inMapChunk: false);
                    continue;
                }
                int field = mark switch
                {
                    NoBlocks or BlocksOpen or BlocksCompressed or ManyBlocksOpen or ManyBlocksCompressed => 1,
                    LightEmpty or Light or ManyLight => 2,
                    LightListEmpty or LightList or ManyLightList => 4,
                    NoFluids or FluidsOpen or FluidsCompressed => 8,
                    _ => throw Impossible
                };
                if ((seen & field) != 0) throw Impossible;
                seen |= field;
                switch (mark)
                {
                    case Light:
                        few = true;
                        light.Bits = rest.U8();
                        if (light.Bits > MostBits) throw Impossible;
                        break;
                    case LightList:
                        few = true;
                        var lights = rest.Raw((int)rest.Varint(ColumnParts.MostKinds * 4));
                        hasList = !lights.IsEmpty;
                        if (hasList && !ReadList(lights, light)) throw Impossible;
                        break;
                    case ManyLight or ManyLightList:
                        many = true;
                        int length = (int)rest.Varint(MostRest);
                        isMany |= length > (mark == ManyLight ? MostBits * PlaneBytes : ColumnParts.MostKinds * 4);
                        rest.Raw(length);
                        break;
                    case FluidsOpen or FluidsCompressed or BlocksOpen or BlocksCompressed or ManyBlocksOpen or ManyBlocksCompressed:
                        bool toCore = mark is BlocksOpen or BlocksCompressed;
                        var (list, bits, _) = ReadBlocks(ref rest);
                        if (!toCore)
                        {
                            rest.Raw(bits * PlaneBytes);
                            // What a byte can name has other marks.
                            if (mark is ManyBlocksOpen or ManyBlocksCompressed && bits <= MostBits && list.Length <= ColumnParts.MostKinds * 4) throw Impossible;
                            break;
                        }
                        var palette = parts.Palettes[0][at];
                        palette.Bits = bits;
                        if (bits > MostBits || !ReadList(list, palette) || palette.Count > 1 << bits) throw Impossible;
                        break;
                }
            }
            if (few && many || many != isMany || !FitsLight(light, hasList)) throw Impossible;
        }
        return rest.AtEnd ? maps : throw new PackedDataException("Something is behind the column");
    }

    /// <summary>What stands before the planes, if there are any here.</summary>
    static ListOfBlocks ReadBlocks(ref ByteReader rest)
    {
        int length = (int)rest.Varint(MostRest), bits = (int)rest.Varint(MostOtherBits), frame = rest.U8();
        if (length == 0 || length % 4 != 0 || frame > 1 || frame == 0 && bits > 0) throw Impossible;
        return new(rest.Raw(length), bits, frame == 1);
    }

    readonly ref struct ListOfBlocks(ReadOnlySpan<byte> list, int bits, bool hasFrame)
    {
        readonly ReadOnlySpan<byte> list = list;

        public void Deconstruct(out ReadOnlySpan<byte> theList, out int theBits, out bool hasAFrame)
        {
            theList = list;
            theBits = bits;
            hasAFrame = hasFrame;
        }
    }

    static void WriteValue(ByteWriter record, int field, ReadOnlySpan<byte> value)
    {
        record.Varint((ulong)field << 3 | 2);
        record.Varint((ulong)value.Length);
        record.Raw(value);
    }

    static byte[] WriteMapChunk(ref ByteReader rest, Side side, int maps)
    {
        for (int map = 0; map < ColumnParts.MapCount; map++)
        {
            if ((maps & 1 << map) == 0 && side.Parts.Maps.AsSpan(map * ColumnParts.Layer, ColumnParts.Layer).ContainsAnyExcept(0u)) throw Impossible;
        }
        var record = side.Record;
        record.Clear();
        for (byte mark; (mark = rest.U8()) != End;)
        {
            if (mark == AsItWas)
            {
                record.Raw(rest.Raw((int)rest.Varint(MostRest)));
                continue;
            }
            int map = mark - FirstMap;
            var numbers = side.Parts.Maps.AsSpan(map * ColumnParts.Layer, ColumnParts.Layer);
            if (map < NumberMaps)
            {
                foreach (uint number in numbers)
                {
                    record.Varint((ulong)MapFields[map] << 3);
                    record.Varint(number);
                }
                continue;
            }
            side.Value.Clear();
            foreach (uint number in numbers)
            {
                if (map == SnowMap) side.Value.U32(number);
                else side.Value.U8(number < 256 ? (int)number : throw Impossible);
            }
            WriteValue(record, MapFields[map], side.Value.Span);
        }
        return record.Span.ToArray();
    }

    byte[] WriteChunk(ref ByteReader rest, Side side, int at)
    {
        var record = side.Record;
        var parts = side.Parts;
        record.Clear();
        for (byte mark; (mark = rest.U8()) != End;)
        {
            switch (mark)
            {
                case AsItWas: record.Raw(rest.Raw((int)rest.Varint(MostRest))); break;
                case NoBlocks: WriteValue(record, 1, [0, 0, 0, 0]); break;
                case NoFluids: WriteValue(record, 16, [0, 0, 0, 0]); break;
                case LightEmpty: WriteValue(record, 2, []); break;
                case LightListEmpty: WriteValue(record, 3, []); break;
                case ManyLight or ManyLightList or LightList: WriteValue(record, mark == ManyLight ? 2 : 3, side.Plain.PackForGame(rest.Raw((int)rest.Varint(MostRest)), GameLevel)); break;
                case Light:
                    int lightBits = rest.U8();
                    WriteValue(record, 2, side.Plain.PackForGame(Planes(1, lightBits), GameLevel));
                    break;
                default:
                    var (list, bits, hasFrame) = ReadBlocks(ref rest);
                    var planes = mark is BlocksOpen or BlocksCompressed ? Planes(0, bits) : rest.Raw(bits * PlaneBytes);
                    var value = side.Value;
                    value.Clear();
                    bool compressed = mark is BlocksCompressed or FluidsCompressed or ManyBlocksCompressed;
                    if (compressed) list = side.Plain.PackForGame(list, GameLevel);
                    value.U32(unchecked((uint)(compressed ? list.Length : -list.Length)));
                    value.Raw(list);
                    if (hasFrame) value.Raw(side.Plain.PackForGame(planes, GameLevel));
                    WriteValue(record, mark is FluidsOpen or FluidsCompressed ? 16 : 1, value.Span);
                    break;
            }
        }
        return record.Span.ToArray();

        ReadOnlySpan<byte> Planes(int kind, int bits)
        {
            var planes = side.Planes.AsSpan(0, bits * PlaneBytes);
            if (bits > 0) ColumnParts.ToPlanes(parts.VoxelsOf(kind, at), bits, planes);
            return planes;
        }
    }
}
