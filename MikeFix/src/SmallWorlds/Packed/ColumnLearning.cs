using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;

namespace MikeFix.SmallWorlds.Packed;

/// <summary>
/// Makes the tables of a world from some of its columns. Only here are numbers with fractions used: what comes out is saved as whole numbers, and only that counts.
/// </summary>
internal sealed class ColumnLearning : IDisposable
{
    const int DictionaryLength = 220 << 10, LeastOfSample = 1 << 11, MostMarks = 65536;

    readonly List<(byte[] mapChunk, IReadOnlyList<byte[]> chunks)> samples = [];
    readonly ColumnFormat format = new();

    public int Count => samples.Count;

    /// <summary>False if it has a form that isn't known. The records are kept until the end, so they may not be changed.</summary>
    public bool Add(byte[] mapChunk, IReadOnlyList<byte[]> chunks)
    {
        if (!format.Take(mapChunk, chunks, out _, out _)) return false;
        samples.Add((mapChunk, chunks));
        return true;
    }

    public void Dispose() => format.Dispose();

    /// <param name="number">Of the new tables</param>
    public ColumnTables Build(long number, int threads, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var tables = new ColumnTables(number);
        var rests = new byte[samples.Count][];
        var allScores = new Dictionary<uint, long[]>();
        // First which blocks are the ground, because the maps are guessed from that.
        Each<Dictionary<uint, long[]>>((format, scores, i) =>
        {
            format.Take(samples[i].mapChunk, samples[i].chunks, out var parts, out var rest);
            rests[i] = rest.ToArray();
            Score(parts, scores);
        }, scores =>
        {
            foreach (var (block, score) in scores)
            {
                if (!allScores.TryGetValue(block, out var all)) allScores[block] = all = new long[3];
                for (int i = 0; i < 3; i++) all[i] += score[i];
            }
        });
        foreach (var (block, mark) in allScores.Select(pair => (pair.Key, MarkOf(pair.Value))).Where(pair => pair.Item2 != 0).OrderBy(pair => pair.Key).Take(MostMarks)) tables.Marks[block] = mark;

        var allCounts = new ColumnCounts();
        Each<ColumnCounts>((format, counts, i) =>
        {
            format.Take(samples[i].mapChunk, samples[i].chunks, out var parts, out _);
            new ColumnCoder(tables).Count(parts, counts);
        }, counts =>
        {
            foreach (var (to, from) in Rows(allCounts).Zip(Rows(counts)))
            {
                for (int i = 0; i < to.Length; i++) to[i] += from[i];
            }
        });
        Finish(tables, allCounts, threads, stop);
        tables.SetDictionary(DictionaryOf(rests));
        return tables;

        // Every thread has its own numbers. They are only added up, so it doesn't matter which thread had which sample.
        void Each<T>(Action<ColumnFormat, T, int> work, Action<T> add) where T : new()
        {
            int next = -1;
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = stop }, _ =>
            {
                using var format = new ColumnFormat();
                var own = new T();
                for (int i; (i = Interlocked.Increment(ref next)) < samples.Count;)
                {
                    stop.ThrowIfCancellationRequested();
                    work(format, own, i);
                }
                lock (samples) add(own);
            });
        }
    }

    static IEnumerable<long[]> Rows(ColumnCounts counts) => [.. counts.Voxels, .. counts.Groups, .. counts.Layers, counts.Maps];

    // ---- which blocks carry the maps

    /// <summary>For each block: how often it was the highest that stops the rain, that is ground, or that is rock, and how often it was above that.</summary>
    static void Score(ColumnParts parts, Dictionary<uint, long[]> scores)
    {
        const int Layer = ColumnParts.Layer, Found = 1000, FoundRock = 8;
        for (int i = 0; i < Layer; i++)
        for (int map = 0; map < 3; map++)
        {
            uint wanted = parts.Maps[map * Layer + i];
            for (int y = parts.Height * 32 - 1; y >= 0; y--)
            {
                var list = parts.Palettes[0][y >> 5];
                uint block = list.Ids[list.Bits > 0 ? parts.Voxels[0][y * Layer + i] : 0];
                // Air.
                if (block == 0) continue;
                if (!scores.TryGetValue(block, out var score)) scores[block] = score = new long[3];
                if (map < 2 ? y == wanted : block == wanted)
                {
                    score[map] += map < 2 ? Found : FoundRock;
                    break;
                }
                if (map < 2) score[map]--;
            }
        }
    }

    internal static byte MarkOf(long[] score) => (byte)((score[0] > 0 ? 1 : 0) | (score[1] > 0 ? 2 : 0) | (score[2] > 0 ? 4 : 0));

    // ---- how likely each choice is

    /// <summary>Limits for one row. Every choice keeps a little room, so that all of them stay possible.</summary>
    static void Fit(Span<ushort> limits, ReadOnlySpan<double> counts, double least)
    {
        double sum = 0, below = 0;
        foreach (double count in counts) sum += count + least;
        for (int i = 0; i < counts.Length - 1; i++)
        {
            below += counts[i] + least;
            limits[i + 1] = (ushort)((int)(below / sum * (ColumnTables.Scale - counts.Length) + 0.5) + i + 1);
        }
    }

    static void Fit(ushort[] limits, long[] counts, int symbols, double least)
    {
        Span<double> row = stackalloc double[symbols];
        for (int i = 0; i < counts.Length / 16; i++)
        {
            for (int choice = 0; choice < symbols; choice++) row[choice] = counts[i * 16 + choice];
            Fit(limits.AsSpan(i * ColumnTables.Step16, ColumnTables.Step16), row, least);
        }
    }

    internal static void Finish(ColumnTables tables, ColumnCounts counts, int threads, CancellationToken stop)
    {
        for (int kind = 0; kind < 2; kind++)
        {
            Fit(tables.Groups[kind], counts.Groups[kind], 16, 0.05);
            Fit(tables.Layers[kind], counts.Layers[kind], ColumnTables.LayerSymbols, 0.02);
            Group(tables.Voxels[kind], tables.Classes[kind], counts.Voxels[kind], kind == 1 ? 1 << 12 : 1 << 9, threads, stop);
        }
        Fit(tables.Maps, counts.Maps, ColumnTables.MapSymbols, 0.05);
    }

    /// <summary>
    /// 131072 surroundings share 256 rows: the ones with similar choices go together (k-means, with the room it costs as the distance).
    /// </summary>
    /// <param name="shapes">The surroundings without the kind of block. One that was never seen is taken for what its shape does with other blocks</param>
    static void Group(ushort[] limits, byte[] classes, long[] counts, int shapes, int threads, CancellationToken stop)
    {
        const int Rows = ColumnTables.VoxelRows, Choices = 8, Rounds = 12;
        var ofShape = new double[shapes * Choices];
        var seen = new List<int>();
        for (int i = 0; i < ColumnTables.Contexts; i++)
        {
            long all = 0;
            for (int choice = 0; choice < Choices; choice++)
            {
                all += counts[i * Choices + choice];
                ofShape[(i & shapes - 1) * Choices + choice] += counts[i * Choices + choice];
            }
            if (all > 0) seen.Add(i);
        }

        // With few counts, a surrounding leans on its shape.
        var points = new float[seen.Count * Choices];
        var weights = new float[seen.Count];
        for (int n = 0; n < seen.Count; n++)
        {
            int shape = (seen[n] & shapes - 1) * Choices;
            double sum = 0, weight = 0;
            for (int choice = 0; choice < Choices; choice++) sum += ofShape[shape + choice] + 0.1;
            for (int choice = 0; choice < Choices; choice++) weight += points[n * Choices + choice] = (float)(counts[seen[n] * Choices + choice] + 4 * (ofShape[shape + choice] + 0.1) / sum);
            weights[n] = (float)weight;
        }

        var centers = new double[Rows * Choices];
        int[] heaviest = Enumerable.Range(0, seen.Count).OrderByDescending(n => weights[n]).ThenBy(n => n).Take(Rows).ToArray();
        for (int row = 0; row < Rows; row++)
        for (int choice = 0; choice < Choices; choice++) centers[row * Choices + choice] = heaviest.Length > 0 ? points[heaviest[row % heaviest.Length] * Choices + choice] : 1;

        var costs = new float[Rows * Choices];
        var nearest = new int[seen.Count];
        for (int round = 0; round < Rounds; round++)
        {
            for (int row = 0; row < Rows; row++)
            {
                double sum = 0;
                for (int choice = 0; choice < Choices; choice++) sum += centers[row * Choices + choice] + 1e-3;
                for (int choice = 0; choice < Choices; choice++) costs[row * Choices + choice] = (float)-Math.Log2((centers[row * Choices + choice] + 1e-3) / sum);
            }
            const int Portion = 1024;
            Parallel.For(0, (seen.Count + Portion - 1) / Portion, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = stop }, portion =>
            {
                for (int n = portion * Portion; n < Math.Min(seen.Count, (portion + 1) * Portion); n++) nearest[n] = Cheapest(Vector256.Create(points, n * Choices));
            });
            Array.Clear(centers);
            for (int n = 0; n < seen.Count; n++)
            for (int choice = 0; choice < Choices; choice++) centers[nearest[n] * Choices + choice] += points[n * Choices + choice];
        }

        for (int row = 0; row < Rows; row++) Fit(limits.AsSpan(row * ColumnTables.Step8, ColumnTables.Step8), centers.AsSpan(row * Choices, Choices), 0.03);

        var usual = new double[Choices];
        for (int i = 0; i < ofShape.Length; i++) usual[i % Choices] += ofShape[i];
        double total = usual.Sum() + Choices;
        var ofUnseen = new byte[shapes];
        var point = new float[Choices];
        for (int shape = 0; shape < shapes; shape++)
        {
            for (int choice = 0; choice < Choices; choice++) point[choice] = (float)(ofShape[shape * Choices + choice] + (usual[choice] + 1) / total);
            ofUnseen[shape] = (byte)Cheapest(Vector256.Create(point));
        }
        for (int i = 0; i < ColumnTables.Contexts; i++) classes[i] = ofUnseen[i & shapes - 1];
        for (int n = 0; n < seen.Count; n++) classes[seen[n]] = (byte)nearest[n];

        int Cheapest(Vector256<float> what)
        {
            float least = float.MaxValue;
            int best = 0;
            for (int row = 0; row < Rows; row++)
            {
                float cost = Vector256.Dot(what, Vector256.Create(costs, row * Choices));
                if (cost < least) (least, best) = (cost, row);
            }
            return best;
        }
    }

    // ---- the dictionary

    /// <summary>The beginnings of what isn't land, one after the other. zstd's own way to choose is hardly better, and isn't in every library.</summary>
    static byte[] DictionaryOf(byte[][] rests)
    {
        if (rests.Length == 0) return [];
        int each = Math.Max(LeastOfSample, DictionaryLength / rests.Length);
        var writer = new ByteWriter();
        foreach (var rest in rests)
        {
            if (writer.Span.Length >= DictionaryLength) break;
            writer.Raw(rest.AsSpan(0, Math.Min(each, Math.Min(rest.Length, DictionaryLength - writer.Span.Length))));
        }
        var content = writer.Span;
        if (ZstdDictionary.IsMade(content)) content = content[1..];
        return content.ToArray();
    }

    // ---- which columns

    /// <summary>Some columns from everywhere in the world, more from where there is more of it. The same ones every time.</summary>
    /// <returns>Places in the list, rising</returns>
    public static int[] Choose(IReadOnlyList<(int x, int z)> columns, int most = 600)
    {
        if (columns.Count <= most) return Enumerable.Range(0, columns.Count).ToArray();
        // Along a line that visits each corner of the world completely before it goes on to the next.
        int[] line = Enumerable.Range(0, columns.Count).OrderBy(i => Mixed(columns[i].x) | Mixed(columns[i].z) << 1).ThenBy(i => i).ToArray();
        return Enumerable.Range(0, most).Select(i => line[(int)((i * 2L + 1) * columns.Count / (most * 2L))]).Order().ToArray();
    }

    /// <summary>The bits of a number with a gap between each two.</summary>
    static ulong Mixed(int number)
    {
        ulong mixed = 0;
        for (uint left = (uint)number; left != 0; left &= left - 1) mixed |= 1ul << 2 * BitOperations.TrailingZeroCount(left);
        return mixed;
    }
}
