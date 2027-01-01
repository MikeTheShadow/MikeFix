using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Makes an open small world smaller, a few columns at a time: reads what was saved, packs it, unpacks it again and compares, and only then puts it in place.
/// The game never waits for the packing itself. Whatever goes wrong in here, the records of the game stay as they are.
/// </summary>
/// <param name="isLoaded">If the game has this column in memory and will save it again. Asked on the thread of the packer, without any lock of the store</param>
/// <param name="note">For the log</param>
internal sealed class WorldPacker(WorldStore store, Func<long, bool> isLoaded, Func<long, bool> isRegionLoaded, Action<string> note) : IDisposable
{
    const int AtOnce = 32, RegionsAtOnce = 4, WaitMs = 5000, LeastRestMs = 20, LongestRestMs = 60_000;

    /// <summary>In complete columns. Fewer say too little about a world, and are little to save.</summary>
    public const int Least = 250;

    internal int LeastToLearn = Least, EnoughToLearn = 600, LearnAgain = 1200;

    /// <summary>After something was learned that couldn't be saved.</summary>
    internal long LearnAgainAfterMs = 600_000;

    /// <summary>For so long, nothing of it was saved.</summary>
    internal long SettledMs = 60_000;

    /// <summary>What was put in place since the world was opened.</summary>
    public long PackedColumns { get; private set; }
    public long PackedRegions { get; private set; }

    /// <summary>For tests: something is packed and proven, but not in place yet.</summary>
    internal Action? BeforeSwap;

    /// <summary>What the newest columns are packed with. Null until there are some.</summary>
    internal ColumnTables? Tables;

    /// <summary>For tests: how often it was tried.</summary>
    internal int TimesLearned;

    ColumnFormat format = new();
    readonly Dictionary<long, ColumnTables> tablesCache = [];
    readonly CancellationTokenSource stop = new();
    /// <summary>Columns and regions that can't be packed as they are, by the version they had.</summary>
    readonly Dictionary<long, long> left = [], leftRegions = [];
    long number, samples, tooFew;
    /// <summary>When something was learned that couldn't be saved.</summary>
    long? lostAt;
    ulong sum;
    Thread? thread;

    /// <summary>If there is room on the disk for it, and time.</summary>
    public Func<bool>? MayWork;

    public void Start()
    {
        thread = new Thread(Run) { IsBackground = true, Name = "MikeFix small world", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    /// <summary>Stops after the column it is at.</summary>
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        thread?.Join();
        format.Dispose();
        foreach (var one in tablesCache.Values) one.Dispose();
        tablesCache.Clear();
        Tables = null;
    }

    /// <summary>What fails once may fail every time, and each time is a long text in the log.</summary>
    internal static int WaitAfter(int failures) => failures >= 8 ? 600_000 : Math.Min(600_000, WaitMs << failures);

    /// <summary>
    /// How long to rest after a piece of work. At least as long as it took: the game needs the processor more. And while it is put in place, nobody can read land from the
    /// world, the game included, which takes long on a slow disk. So that is never more than a tenth of the time.
    /// </summary>
    internal static int RestAfter(long workMs, long heldMs) => (int)Math.Clamp(Math.Max(workMs, heldMs * 9), LeastRestMs, LongestRestMs);

    void Run()
    {
        var time = new Stopwatch();
        int failures = 0;
        while (!stop.IsCancellationRequested)
        {
            bool more = false;
            long held = store.HeldBesideMs;
            time.Restart();
            try
            {
                more = Step();
                failures = 0;
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            // An exception on this thread would end the whole game. What it means for the world is known to the store.
            catch (Exception e)
            {
                failures++;
                Quietly($"Packing failed, and is tried again later: {e}");
            }
            stop.Token.WaitHandle.WaitOne(more ? RestAfter(time.ElapsedMilliseconds, store.HeldBesideMs - held) : WaitAfter(failures));
        }
    }

    void Quietly(string text)
    {
        try { note(text); }
        catch (Exception) { }
    }

    /// <summary>One small piece of work. False if there is nothing to do right now.</summary>
    public bool Step()
    {
        if (stop.IsCancellationRequested || !store.MayPack || MayWork?.Invoke() == false) return false;
        return PackColumns() || PackRegions();
    }

    List<(long place, long version)> Ready(IEnumerable<(long place, long saved, long version)> all, Dictionary<long, long> left, Func<long, bool> isLoaded, int most) =>
        all.Where(one => store.Since(one.saved) >= SettledMs && left.GetValueOrDefault(one.place) != one.version && !isLoaded(one.place)).Take(most).Select(one => (one.place, one.version)).ToList();

    // ---- columns

    bool PackColumns()
    {
        var columns = Ready(store.FreshColumns(), left, isLoaded, AtOnce);
        if (columns.Count == 0 || !HasTables()) return false;
        var packed = new List<(Land land, byte[]? bytes)>();
        var notPacked = new Dictionary<long, long>();
        foreach (var (column, version) in columns)
        {
            if (stop.IsCancellationRequested) return false;
            var land = ReadLand(column);
            byte[]? bytes = land.MapChunk == null ? null : format.Pack(land.MapChunk, land.Chunks!, Tables);
            if (bytes != null || land.IsHidden || land.Packed == null && land.Fresh.Any(record => record.gone)) packed.Add((land, bytes));
            if (bytes == null) notPacked[column] = version;
        }
        BeforeSwap?.Invoke();
        if (!AreSound()) return false;
        var done = packed.Count == 0 ? [] : store.Swap(packed);
        PackedColumns += done.Count;
        // Until it changes. If something of it still has to be taken away, that is tried again.
        foreach (var (column, version) in notPacked)
        {
            if (done.Contains(column) || packed.All(one => one.land.Column != column)) left[column] = version;
        }
        // If all were left alone, there may be more behind them.
        return done.Count > 0 || packed.Count == 0;
    }

    /// <summary>Reads the raw bytes under the store lock and unpacks any packed column on this thread without holding the lock.</summary>
    Land ReadLand(long column)
    {
        var raw = store.ReadRawLand(column);
        if (raw.PackedBytes == null) return WorldStore.Assemble(raw, null);
        long packedTables = 0;
        try
        {
            packedTables = ColumnFormat.Look(raw.PackedBytes).tables;
            var tables = packedTables == 0 ? null : TablesFor(packedTables);
            return WorldStore.Assemble(raw, format.Unpack(raw.PackedBytes, tables));
        }
        catch (PackedDataException)
        {
            // Keep the active Tables intact so AreSound() catches memory corruption; evict older cached tables and let the store verify real damage.
            if (packedTables != 0 && packedTables != number && tablesCache.Remove(packedTables, out var stale)) stale.Dispose();
            return store.LandOf(column);
        }
    }

    ColumnTables TablesFor(long id)
    {
        if (!tablesCache.TryGetValue(id, out var found)) tablesCache[id] = found = store.LoadTables(id, out _);
        return found;
    }

    /// <summary>
    /// A flipped bit in the tables would pass the comparison after packing, because both ways use them. So they are looked at before anything that was made with them counts.
    /// </summary>
    bool AreSound()
    {
        if (Tables!.Sum() == sum) return true;
        Quietly("What was learned about the world has changed in memory. What was packed with it is thrown away. This can be a sign of bad memory in this computer");
        format.Dispose();
        format = new();
        foreach (var one in tablesCache.Values) one.Dispose();
        tablesCache.Clear();
        Tables = null;
        return false;
    }

    bool HasTables()
    {
        if (Tables == null && store.NewestTables() is > 0 and var newest) Use(newest);
        // What was learned stays in the world forever, so there are never more than two.
        if (samples >= EnoughToLearn || number >= 2) return true;
        int least = Tables == null ? LeastToLearn : LearnAgain;
        // Learning takes some seconds, and whatever was in the way may be there for a while.
        if (lostAt is { } then && store.Since(then) < LearnAgainAfterMs) return Tables != null;
        // Last time there were enough, but not enough of them were complete.
        if (store.MapChunks >= least && store.MapChunks >= tooFew) Learn(store.Positions(RecordKind.MapChunk).Order().ToList(), Tables == null ? LeastToLearn : (int)samples + 1);
        return Tables != null;
    }

    void Use(long newest)
    {
        var loaded = store.LoadTables(newest, out samples);
        if (tablesCache.TryGetValue(newest, out var previous)) previous.Dispose();
        tablesCache[newest] = Tables = loaded;
        (number, sum) = (newest, Tables.Sum());
    }

    void Learn(List<long> columns, int least)
    {
        TimesLearned++;
        var time = Stopwatch.StartNew();
        using var learning = new ColumnLearning();
        foreach (int i in ColumnLearning.Choose(columns.Select(column => ((int)(column & 0x3FFFFF), (int)(column >> 27 & 0x3FFFFF))).ToList(), EnoughToLearn))
        {
            stop.Token.ThrowIfCancellationRequested();
            if (ReadLand(columns[i]) is { MapChunk: { } mapChunk, Chunks: { Length: > 0 } chunks }) learning.Add(mapChunk, chunks);
        }
        if (learning.Count < least)
        {
            tooFew = columns.Count + columns.Count / 10 + 1;
            return;
        }
        byte[] saved;
        using (var learned = learning.Build(number + 1, 1, stop.Token)) saved = learned.Save();
        if (!store.AddTables(number + 1, learning.Count, saved))
        {
            lostAt = store.Now;
            return;
        }
        // From the file, so that what is used is what is there.
        Use(number + 1);
        Quietly($"Learned from {learning.Count} columns how to pack this world, in {time.ElapsedMilliseconds} ms");
    }

    // ---- map regions

    bool PackRegions()
    {
        var regions = Ready(store.FreshRegions(), leftRegions, isRegionLoaded, RegionsAtOnce);
        var packed = new List<(long, long, byte[]?)>();
        foreach (var (region, version) in regions)
        {
            if (stop.IsCancellationRequested) return false;
            var (data, sumOfFresh) = store.FreshRegion(region);
            byte[]? bytes = data == null ? null : RegionFormat.Pack(data);
            if (bytes == null && data != null) leftRegions[region] = version;
            else packed.Add((region, sumOfFresh, bytes));
        }
        if (packed.Count == 0) return regions.Count > 0;
        BeforeSwap?.Invoke();
        bool any = false;
        foreach (var (region, sumOfFresh, bytes) in packed)
        {
            if (!store.SwapRegion(region, sumOfFresh, bytes)) continue;
            PackedRegions++;
            any = true;
        }
        return any;
    }
}
