using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.Tests;

/// <summary>
/// Damages packed land on purpose. Whatever is done to it, it has to be refused in the one way that everybody expects, or give exactly the land that was packed.
/// </summary>
internal sealed class PackedDamage : IDisposable
{
    readonly Random random;
    readonly List<(byte[] packed, ColumnTables tables, byte[] map, byte[][] chunks)> columns = [];
    readonly List<(byte[] packed, byte[] region)> regions = [];
    readonly List<byte[]> tables = [];
    readonly ColumnFormat format = new();
    readonly Zstd plain = new();
    readonly Dictionary<ColumnTables, Zstd> with = [];

    /// <summary>What went wrong, for the message of a failed test.</summary>
    public List<string> Wrong { get; } = [];
    public long Tried { get; private set; }
    /// <summary>Damage without any effect, for example in a bit of a frame that has no meaning.</summary>
    public long Harmless { get; private set; }
    /// <summary>How often our own checks were reached, because the frame around the damage was made anew.</summary>
    public long Inside { get; private set; }
    public double SlowestMilliseconds { get; private set; }

    public PackedDamage(int seed) => random = new(seed);

    public void AddColumn(byte[] map, byte[][] chunks, ColumnTables withTables, bool whole)
    {
        columns.Add((format.Pack(map, chunks, whole ? null : withTables)!, withTables, map, chunks));
        if (!with.ContainsKey(withTables)) with[withTables] = new(withTables.Dictionary);
    }

    public void AddRegion(byte[] region) => regions.Add((RegionFormat.Pack(region)!, region));
    public void AddTables(byte[] saved) => tables.Add(saved);

    public void Go(TimeSpan time)
    {
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < time && Wrong.Count < 5;)
        {
            for (int i = 0; i < 20; i++) One();
        }
    }

    void One()
    {
        Tried++;
        int which = random.Next(100);
        bool inside = random.Next(2) == 0;
        if (inside) Inside++;
        if (which < 70)
        {
            var (packed, own, map, chunks) = columns[random.Next(columns.Count)];
            byte[] damaged = inside ? InsideColumn(packed, own) : Damaged(packed);
            Try("column", damaged, packed, () =>
            {
                ColumnFormat.Look(damaged);
                var back = format.Unpack(damaged, own);
                return back.mapChunk.AsSpan().SequenceEqual(map) && back.chunks.Length == chunks.Length && chunks.Zip(back.chunks).All(pair => RecordContent.Same(pair.First, pair.Second));
            });
        }
        else if (which < 95)
        {
            var (packed, region) = regions[random.Next(regions.Count)];
            byte[] damaged = inside ? InsideFrame(packed, 2, plain) : Damaged(packed);
            Try("region", damaged, packed, () => RegionFormat.Unpack(damaged).AsSpan().SequenceEqual(region));
        }
        else
        {
            byte[] saved = tables[random.Next(tables.Count)];
            byte[] damaged = inside ? InsideFrame(saved, 1, plain) : Damaged(saved);
            Try("tables", damaged, saved, () =>
            {
                using ColumnTables back = ColumnTables.Load(1, damaged), before = ColumnTables.Load(1, saved);
                return back.Sum() == before.Sum();
            });
        }
    }

    void Try(string what, byte[] damaged, byte[] before, Func<bool> right)
    {
        long from = Stopwatch.GetTimestamp();
        try
        {
            if (!right()) Wrong.Add($"{what}: accepted with other content, {Convert.ToHexString(damaged.AsSpan(0, Math.Min(200, damaged.Length)))}");
            else if (!damaged.AsSpan().SequenceEqual(before)) Harmless++;
        }
        catch (PackedDataException)
        {
        }
        catch (Exception e)
        {
            Wrong.Add($"{what}: {e}");
        }
        SlowestMilliseconds = Math.Max(SlowestMilliseconds, Stopwatch.GetElapsedTime(from).TotalMilliseconds);
    }

    byte[] Damaged(ReadOnlySpan<byte> bytes)
    {
        var result = bytes.ToArray().ToList();
        for (int times = random.Next(4) == 0 ? random.Next(2, 10) : 1; times > 0 && result.Count > 0; times--)
        {
            // Half of it near the beginning, where the numbers stand that everything depends on.
            int at = random.Next(random.Next(2) == 0 ? Math.Min(result.Count, 40) : result.Count), length = Math.Min(1 + random.Next(8), result.Count - at);
            switch (random.Next(7))
            {
                case 0 or 1: result[at] ^= (byte)(1 << random.Next(8)); break;
                case 2: result[at] = (byte)random.Next(256); break;
                case 3: result[at] = (byte)(random.Next(2) * 255); break;
                case 4: result.RemoveRange(random.Next(3) == 0 ? at : result.Count - length, length); break;
                case 5: result.InsertRange(at, Enumerable.Range(0, length).Select(_ => (byte)random.Next(256))); break;
                default:
                    for (int i = 0; i < length; i++) result[at + i] = (byte)random.Next(256);
                    break;
            }
        }
        return [.. result];
    }

    /// <summary>Damages what is in the frame that goes up to the sum, and makes the frame anew: otherwise zstd's own checksum finds nearly all of it.</summary>
    byte[] InsideFrame(byte[] packed, int head, Zstd zstd)
    {
        var reader = new ByteReader(packed.AsSpan(head..^8));
        reader.Varint();
        byte[] opened = Damaged(zstd.Unpack(reader.Rest, 128 << 20));
        return [.. packed[..head], .. PackedSamples.Varint((ulong)opened.Length), .. zstd.Pack(opened, 1), .. packed[^8..]];
    }

    byte[] InsideColumn(byte[] packed, ColumnTables own)
    {
        var reader = new ByteReader(packed);
        reader.Raw(2);
        reader.Varint();
        reader.Varint();
        int head = packed.Length - reader.Rest.Length;
        if (packed[1] == ColumnFormat.Whole) return InsideFrame(packed, head, plain);
        var core = reader.Raw((int)reader.Varint());
        int rest = packed.Length - reader.Rest.Length;
        if (random.Next(3) != 0) return InsideFrame(packed, rest, with[own]);
        byte[] other = Damaged(core);
        return [.. packed[..head], .. PackedSamples.Varint((ulong)other.Length), .. other, .. packed[rest..]];
    }

    public void Dispose()
    {
        format.Dispose();
        plain.Dispose();
        foreach (var zstd in with.Values) zstd.Dispose();
    }
}
