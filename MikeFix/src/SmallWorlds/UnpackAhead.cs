using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Unpacks columns that will be asked for soon, on threads of its own. What comes out depends on the packed bytes alone, and only counts for whoever comes with exactly
/// the same bytes, just read from the file. So nothing in here can be out of date.
/// </summary>
internal sealed class UnpackAhead : IDisposable
{
    sealed class Work(byte[] packed, ColumnTables? tables)
    {
        public readonly byte[] Packed = packed;
        public readonly ColumnTables? Tables = tables;
        /// <summary>1 once somebody has begun with it.</summary>
        public int Begun;
        public readonly ManualResetEventSlim Done = new();
        public (byte[] mapChunk, byte[][] chunks)? Land;
    }

    // Only used by whoever holds the lock of the store.
    readonly Dictionary<long, Work> known = [];
    readonly Queue<(long column, Work work)> order = [];
    readonly BlockingCollection<Work> waiting = [];
    readonly Thread[] threads;

    /// <summary>For tests.</summary>
    internal Action? Fault;

    public UnpackAhead(int threads)
    {
        this.threads = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            this.threads[i] = new Thread(Run) { IsBackground = true, Name = "MikeFix small world, reading" };
            this.threads[i].Start();
        }
    }

    public int Count => known.Count;

    public bool Knows(long column) => known.ContainsKey(column);

    /// <param name="most">So many are kept at once. The oldest go first</param>
    public void Add(long column, byte[] packed, ColumnTables? tables, int most)
    {
        var work = new Work(packed, tables);
        known[column] = work;
        order.Enqueue((column, work));
        while (known.Count > most || order.Count > most * 2)
        {
            var (oldest, its) = order.Dequeue();
            if (known.GetValueOrDefault(oldest) == its) known.Remove(oldest);
            // Nobody will ask for it any more.
            Interlocked.Exchange(ref its.Begun, 1);
        }
        waiting.Add(work);
    }

    /// <summary>Null if it isn't there, was made from other bytes, or if nobody has begun with it yet: then the caller is faster without waiting.</summary>
    public (byte[] mapChunk, byte[][] chunks)? Take(long column, byte[] packed)
    {
        if (!known.Remove(column, out var work) || Interlocked.Exchange(ref work.Begun, 1) == 0) return null;
        work.Done.Wait();
        return work.Packed.AsSpan().SequenceEqual(packed) ? work.Land : null;
    }

    /// <summary>For tests.</summary>
    internal void WaitForAll()
    {
        foreach (var work in known.Values) work.Done.Wait();
    }

    void Run()
    {
        using var format = new ColumnFormat();
        foreach (var work in waiting.GetConsumingEnumerable())
        {
            if (Interlocked.Exchange(ref work.Begun, 1) != 0) continue;
            try
            {
                Fault?.Invoke();
                work.Land = format.Unpack(work.Packed, work.Tables);
            }
            // Whoever needs it tries it again, and says what is wrong. An exception on this thread would end the whole game.
            catch (Exception) { }
            work.Done.Set();
        }
    }

    public void Dispose()
    {
        waiting.CompleteAdding();
        foreach (var work in known.Values) Interlocked.Exchange(ref work.Begun, 1);
        foreach (var thread in threads) thread.Join();
        known.Clear();
        order.Clear();
    }
}
