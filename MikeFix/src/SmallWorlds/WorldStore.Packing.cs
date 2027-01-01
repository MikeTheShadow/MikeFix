using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Packed;
using SQLitePCL;

namespace MikeFix.SmallWorlds;

/// <summary>A column as it is in the file: its fresh records, and under them what is packed.</summary>
/// <param name="MapChunk">Null, like the chunks, if the column isn't complete</param>
/// <param name="Fresh">Every fresh record of it with its checksum. Gone: it only notes that something was deleted</param>
/// <param name="Packed">The checksum of the packed column, if there is one</param>
/// <param name="IsHidden">Nothing of the packed column counts any more</param>
internal sealed record Land(long Column, byte[]? MapChunk, byte[][]? Chunks, IReadOnlyList<(RecordKind kind, long position, long sum, bool gone)> Fresh, long? Packed, bool IsHidden);

/// <summary>What is read under the lock before unpacking a packed column on a background thread.</summary>
internal sealed record RawLand(
    long Column,
    bool HasFreshMap,
    byte[]? FreshMap,
    SortedDictionary<int, byte[]?> FreshChunks,
    IReadOnlyList<(RecordKind kind, long position, long sum, bool gone)> Fresh,
    byte[]? PackedBytes,
    long? PackedSum);

internal sealed partial class WorldStore
{
    /// <summary>What was saved since a column was packed last.</summary>
    sealed class FreshColumn
    {
        public readonly SortedSet<int> Heights = [];
        public bool Map;
        public long Saved, Version;
    }

    /// <summary>Before this session.</summary>
    const long LongAgo = long.MinValue / 2;

    readonly Dictionary<long, FreshColumn> freshColumns = [];
    readonly Dictionary<long, (long saved, long version)> freshRegions = [];
    readonly LandReader land;
    long versions;

    void FindFresh()
    {
        foreach (var kind in Enum.GetValues<RecordKind>())
        {
            using var row = Command($"select position from {WorldLayout.TableOf(kind)}").ExecuteReader();
            while (row.Read()) NoteFresh(kind, row.GetInt64(0), LongAgo);
        }
    }

    /// <summary>How many there are, without looking into the file.</summary>
    public int MapChunks { get; private set; }

    void NoteFresh(RecordKind kind, long position, long saved)
    {
        versions++;
        if (kind == RecordKind.MapRegion)
        {
            freshRegions[position] = (saved, versions);
            return;
        }
        long column = WorldLayout.ColumnOf(position);
        if (!freshColumns.TryGetValue(column, out var fresh)) freshColumns[column] = fresh = new();
        if (kind == RecordKind.MapChunk) fresh.Map = true;
        else fresh.Heights.Add(WorldLayout.HeightOf(position));
        (fresh.Saved, fresh.Version) = (saved, versions);
    }

    /// <summary>If now is a time for packing: nothing waits, and nothing is wrong.</summary>
    public bool MayPack
    {
        get { lock (gate) return !closed && MayFold; }
    }

    /// <summary>All columns with fresh records: when something of them was saved last, and a number that is another one after each save.</summary>
    public IReadOnlyList<(long column, long saved, long version)> FreshColumns()
    {
        lock (gate) return freshColumns.Select(pair => (pair.Key, pair.Value.Saved, pair.Value.Version)).ToList();
    }

    public IReadOnlyList<(long region, long saved, long version)> FreshRegions()
    {
        lock (gate) return freshRegions.Select(pair => (pair.Key, pair.Value.saved, pair.Value.version)).ToList();
    }

    /// <summary>For a time that <see cref="FreshColumns"/> gave.</summary>
    public long Since(long saved) => clock() - saved;
    public long Now => clock();

    internal RawLand ReadRawLand(long column) => Locked(() => Reading(() => ReadRawLandCore(column)));

    RawLand ReadRawLandCore(long column)
    {
        var fresh = new List<(RecordKind, long, long, bool)>();
        freshColumns.TryGetValue(column, out var known);
        var chunks = new SortedDictionary<int, byte[]?>();
        foreach (int height in known?.Heights ?? [])
        {
            long position = WorldLayout.At(column, height);
            var (found, data, sum) = land.Fresh(RecordKind.Chunk, position);
            if (!found) continue;
            fresh.Add((RecordKind.Chunk, position, sum, data == null));
            chunks[height] = data;
        }
        var map = known?.Map == true ? land.Fresh(RecordKind.MapChunk, column) : default;
        if (map.found) fresh.Add((RecordKind.MapChunk, column, map.sum, map.data == null));

        var packedBytes = land.Packed(WorldLayout.Columns, column, out long sumOfPacked);
        return new RawLand(column, map.found, map.data, chunks, fresh, packedBytes, packedBytes != null ? sumOfPacked : null);
    }

    internal static Land Assemble(RawLand raw, (byte[] mapChunk, byte[][] chunks)? below)
    {
        var chunks = new SortedDictionary<int, byte[]?>(raw.FreshChunks);
        byte[]? mapChunk = raw.FreshMap;
        bool hidden = raw.HasFreshMap;
        if (below is { } unpacked)
        {
            if (!raw.HasFreshMap) mapChunk = unpacked.mapChunk;
            for (int height = 0; height < unpacked.chunks.Length; height++) hidden &= !chunks.TryAdd(height, unpacked.chunks[height]);
        }
        var there = chunks.Where(chunk => chunk.Value != null).ToList();
        // At the edge of what was explored, nothing is above the map chunk yet.
        bool complete = mapChunk != null && (there.Count == 0 || there[^1].Key == there.Count - 1);
        return new Land(raw.Column, complete ? mapChunk : null, complete ? there.Select(chunk => chunk.Value!).ToArray() : null, raw.Fresh, raw.PackedSum, raw.PackedSum != null && hidden);
    }

    public Land LandOf(long column) => Locked(() => Reading(() =>
    {
        var raw = ReadRawLandCore(column);
        return Assemble(raw, raw.PackedBytes == null ? null : land.Column(column)!.Value);
    }));

    public (byte[]? data, long sum) FreshRegion(long region) => Locked(() => Reading(() =>
    {
        var (_, data, sum) = land.Fresh(RecordKind.MapRegion, region);
        return (data, sum);
    }));

    // ---- reading ahead

    UnpackAhead? ahead;

    /// <summary>For tests.</summary>
    internal int TakenFromAhead { get; private set; }
    internal Action? FaultAhead;
    internal int WaitingAhead => Locked(() => ahead?.Count ?? 0);
    internal void WaitForAhead() => Locked(() => { ahead?.WaitForAll(); return 0; });

    /// <summary>These columns will be read soon. Other threads begin to unpack them now.</summary>
    /// <param name="most">So many are kept until they are asked for: about 20 MB</param>
    public void Expect(IEnumerable<long> columns, int threads, int most = 256) => Locked(() => Reading(() =>
    {
        foreach (long column in columns)
        {
            if (!WorldLayout.Fits(RecordKind.MapChunk, column) || ahead?.Knows(column) == true || land.Packed(WorldLayout.Columns, column, out _) is not { } packed) continue;
            long number;
            try { number = ColumnFormat.Look(packed).tables; }
            // Whoever reads it is told.
            catch (PackedDataException) { continue; }
            if (ahead == null)
            {
                ahead = new(threads) { Fault = () => FaultAhead?.Invoke() };
                land.OnTablesReset = ahead.Reset;
                land.Ahead = (one, bytes) =>
                {
                    var ready = ahead.Take(one, bytes);
                    if (ready != null) TakenFromAhead++;
                    return ready;
                };
            }
            ahead.Add(column, packed, number == 0 ? null : land.TablesOf(number), most);
        }
        return 0;
    }));

    public long NewestTables() => Locked(() => Reading(land.NewestTables));

    public ColumnTables LoadTables(long number, out long samples)
    {
        long of = 0;
        var tables = Locked(() => Reading(() => land.LoadTables(number, out of) ?? throw new WorldDamagedException($"{WorldLayout.Tables} {number} is lost")));
        samples = of;
        return tables;
    }

    /// <summary>
    /// Puts packed columns in the place of their fresh records, in one step. A column that isn't as it was when it was read stays as it is now.
    /// </summary>
    /// <param name="packed">Null: only takes away what doesn't count any more</param>
    /// <returns>The columns that were changed</returns>
    public IReadOnlyCollection<long> Swap(IReadOnlyList<(Land land, byte[]? packed)> columns)
    {
        var done = new HashSet<long>();
        return Beside((ref long total) => Swap(columns, done, ref total), () => Swapped(columns.Where(one => done.Contains(one.land.Column)))) ? done : [];
    }

    bool Swap(IReadOnlyList<(Land land, byte[]? packed)> columns, HashSet<long> done, ref long total)
    {
        foreach (var (was, packed) in columns)
        {
            if (!IsAsRead(was)) continue;
            if (packed != null)
            {
                Put(WorldLayout.Columns, was.Column, packed, was.Packed, ref total);
            }
            else if (was.Packed is { } old)
            {
                if (!was.IsHidden) continue;
                Change($"delete from {WorldLayout.Columns} where position=$1", was.Column);
                total = unchecked(total - old);
            }
            foreach (var (kind, position, sum, gone) in was.Fresh)
            {
                // What notes that something was deleted has nothing to hide any more.
                if (packed == null && !gone) continue;
                Change($"delete from {WorldLayout.TableOf(kind)} where position=$1", position);
                total = unchecked(total - sum);
            }
            done.Add(was.Column);
        }
        return done.Count > 0;
    }

    void Swapped(IEnumerable<(Land land, byte[]? packed)> columns)
    {
        foreach (var (was, packed) in columns)
        {
            land.Forget(was.Column);
            if (!freshColumns.TryGetValue(was.Column, out var fresh)) continue;
            foreach (var (kind, position, _, gone) in was.Fresh)
            {
                if (packed == null && !gone) continue;
                if (kind == RecordKind.MapChunk) fresh.Map = false;
                else fresh.Heights.Remove(WorldLayout.HeightOf(position));
            }
            if (!fresh.Map && fresh.Heights.Count == 0) freshColumns.Remove(was.Column);
        }
    }

    bool IsAsRead(Land was)
    {
        freshColumns.TryGetValue(was.Column, out var known);
        // Something that wasn't there then.
        if ((known?.Heights.Count ?? 0) + (known?.Map == true ? 1 : 0) != was.Fresh.Count) return false;
        foreach (var (kind, position, sum, _) in was.Fresh)
        {
            if (Command($"select sum from {WorldLayout.TableOf(kind)} where position=$1", position).ExecuteScalar() is not long now || now != sum) return false;
        }
        return Command($"select sum from {WorldLayout.Columns} where position=$1", was.Column).ExecuteScalar() as long? == was.Packed;
    }

    /// <param name="old">The checksum of what is there now, if anything is</param>
    void Put(string table, long position, byte[] packed, long? old, ref long total)
    {
        long sum = WorldLayout.Sum(table, position, packed);
        Change($"insert or replace into {table}(position, data, sum) values($1,$2,$3)", position, packed, sum);
        total = unchecked(total + sum - (old ?? 0));
    }

    /// <summary>The same for a map region.</summary>
    /// <param name="sum">Of the fresh record that was packed</param>
    /// <param name="packed">Null if the region was deleted</param>
    public bool SwapRegion(long region, long sum, byte[]? packed) => Beside((ref long total) =>
    {
        if (Command("select sum from mf_mapregion where position=$1", region).ExecuteScalar() is not long now || now != sum) return false;
        long? old = Command($"select sum from {WorldLayout.Regions} where position=$1", region).ExecuteScalar() as long?;
        if (packed != null) Put(WorldLayout.Regions, region, packed, old, ref total);
        else if (old != null)
        {
            Change($"delete from {WorldLayout.Regions} where position=$1", region);
            total = unchecked(total - old.Value);
        }
        Change("delete from mf_mapregion where position=$1", region);
        total = unchecked(total - sum);
        return true;
    }, () => freshRegions.Remove(region));

    /// <summary>Saves what was learned. The number has to be the next one.</summary>
    public bool AddTables(long number, long samples, byte[] saved) => Beside((ref long total) =>
    {
        if (land.NewestTables() != number - 1) return false;
        long sum = WorldLayout.Sum(WorldLayout.NameOfTables(samples), number, saved);
        Change($"insert into {WorldLayout.Tables}(id, samples, data, sum) values($1,$2,$3,$4)", number, samples, saved, sum);
        total = unchecked(total + sum);
        return true;
    }, () => { });

    /// <returns>If there is anything to keep</returns>
    internal delegate bool ChangeOf(ref long total);

    long heldBesideMs;

    /// <summary>How long steps beside the saves have kept everybody else waiting, all in all. Nearly all of that is the flush to the disk.</summary>
    public long HeldBesideMs => Interlocked.Read(ref heldBesideMs);

    /// <summary>
    /// A step that only changes how something is kept. If it isn't possible right now, nothing has changed, and nothing is lost: what the game saved stays where it is.
    /// </summary>
    /// <param name="after">Once it is on the disk</param>
    internal bool Beside(ChangeOf change, Action after)
    {
        // Folding, copying and closing are more important.
        if (!Monitor.TryEnter(folding)) return false;
        try
        {
            return Locked(() =>
            {
                if (!MayFold) return false;
                long start = Environment.TickCount64;
                try
                {
                    if (!Step(change)) return false;
                }
                catch (OutOfMemoryException)
                {
                    // Nobody needs this step, and the game may still have enough for its saves. Whether the step is in the log isn't known.
                    logUnsure = true;
                    return false;
                }
                catch (Exception e) when (WorldCheck.IsUnavailable(e))
                {
                    // A write or a flush that failed may leave the log in a state that only writing it again makes sure of.
                    if (e is not SqliteException { SqliteErrorCode: raw.SQLITE_BUSY or raw.SQLITE_LOCKED }) logUnsure = true;
                    return false;
                }
                catch (Exception e)
                {
                    Set(ref writing, Trouble.Stopped, e.Message);
                    return false;
                }
                finally { Interlocked.Add(ref heldBesideMs, Environment.TickCount64 - start); }
                after();
                return true;
            });
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            Monitor.Exit(folding);
            Tell();
        }
    }

    /// <summary>One transaction. Without anything to keep, it is taken back.</summary>
    bool Step(ChangeOf change)
    {
        // Takes the right to write at once, so that nothing read below can be out of date.
        using var step = connection.BeginTransaction(deferred: false);
        transaction = step;
        try
        {
            long total = Convert.ToInt64(Command("select total from mf_state").ExecuteScalar() ?? throw new WorldDamagedException("mf_state is lost"));
            if (!change(ref total)) return false;
            Change("update mf_state set total=$1, writer=0", total);
            step.Commit();
            return true;
        }
        finally
        {
            transaction = null;
        }
    }
}
