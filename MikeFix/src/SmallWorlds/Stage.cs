using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Land that was unloaded since the last save. Since 1.23 the game keeps it apart until the next save, and forgets it if there is none: after a crash, all of the world is as it was last saved, and not some of it
/// newer than the rest. So nothing of this is ever in the world file, and nothing has to survive. It is kept in memory, and if it gets too much, the rest in a file beside the world.
/// Once that file couldn't be written, all that is new stays in memory: on a full disk, what room there is belongs to the last saves.
/// </summary>
internal sealed class Stage : IDisposable
{
    public const string Name = ".mikefix-stage";
    const int MoveAtOnce = 32 << 20;

    /// <param name="Data">If it is in memory</param>
    readonly record struct Entry(byte[]? Data, long At, int Length, long Sum);

    readonly string path;
    readonly long mostInMemory;
    readonly Action<string> damaged;
    readonly Action<Exception> noRoom;
    readonly Dictionary<long, Entry>[] entries = [.. Enum.GetValues<RecordKind>().Select(_ => new Dictionary<long, Entry>())];
    FileStream? file;
    long inMemory, end, unused;
    bool onlyMemory, closed;

    /// <param name="damaged">Told when something can't be read again. It is as it was last saved then</param>
    /// <param name="noRoom">Told once, when the file can't be written. From then on everything is kept in memory</param>
    public Stage(string world, Action<string> damaged, Action<Exception> noRoom, long mostInMemory = 64L << 20)
    {
        (path, this.damaged, this.noRoom, this.mostInMemory) = (world + Name, damaged, noRoom, mostInMemory);
        Remove(); // what was left behind if the game was killed
    }

    /// <summary>If that isn't possible now, it is written over, or deleted when the world is opened the next time.</summary>
    void Remove()
    {
        try { SafeFiles.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public void Set(RecordKind kind, IReadOnlyList<(long position, byte[] data)> rows)
    {
        Exception? failed = null;
        lock (entries)
        {
            if (closed) return; // there is no save any more that it could wait for
            foreach (var (position, data) in rows)
            {
                Forget(kind, position);
                var entry = new Entry(data, 0, data.Length, 0);
                if (inMemory + data.Length > mostInMemory && !onlyMemory)
                {
                    try { entry = Write(kind, position, data); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        (failed, onlyMemory) = (e, true);
                        Cut();
                    }
                }
                if (entry.Data != null) inMemory += entry.Length;
                entries[(int)kind][position] = entry;
            }
        }
        // Not under the lock: it may make the server save.
        if (failed != null) noRoom(failed);
    }

    /// <returns>Null if nothing was unloaded there since the last save</returns>
    public byte[]? Get(RecordKind kind, long position)
    {
        lock (entries)
        {
            if (!entries[(int)kind].TryGetValue(position, out var entry)) return null;
            if (Read(kind, position, entry) is { } data) return data;
            Forget(kind, position);
            return null;
        }
    }

    /// <summary>For a save. Each part is only forgotten once the world has it.</summary>
    public void MoveTo(RecordKind kind, Action<IReadOnlyList<(long position, byte[]? data)>> save)
    {
        lock (entries)
        {
            var all = entries[(int)kind];
            var part = new List<(long, byte[]?)>();
            var places = new List<long>();
            long size = 0;
            void Move()
            {
                if (part.Count > 0) save(part);
                foreach (long place in places) Forget(kind, place);
                part = [];
                places.Clear();
                size = 0;
            }
            // In the order they lie in the file.
            foreach (var (position, entry) in all.OrderBy(e => e.Value.Data == null).ThenBy(e => e.Value.At).ToList())
            {
                places.Add(position);
                if (Read(kind, position, entry) is { } data)
                {
                    part.Add((position, data));
                    size += data.Length;
                }
                if (size >= MoveAtOnce) Move();
            }
            Move();
        }
    }

    public void Clear()
    {
        lock (entries)
        {
            foreach (var kind in entries) kind.Clear();
            inMemory = 0;
            Empty();
        }
    }

    public void Dispose()
    {
        lock (entries)
        {
            closed = true;
            foreach (var kind in entries) kind.Clear();
            file?.Dispose();
            file = null;
        }
        Remove();
    }

    Entry Write(RecordKind kind, long position, byte[] data)
    {
        // For a server that runs for days and saves seldom.
        if (unused > Math.Max(4 * mostInMemory, end / 2)) Shrink();
        file ??= new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete, 0);
        file.Position = end;
        file.Write(data);
        var entry = new Entry(null, end, data.Length, WorldLayout.Sum(Name + (int)kind, position, data));
        end += data.Length;
        return entry;
    }

    byte[]? Read(RecordKind kind, long position, Entry entry)
    {
        if (entry.Data != null) return entry.Data;
        string why = "it has changed";
        try
        {
            var data = new byte[entry.Length];
            file!.Position = entry.At;
            file.ReadExactly(data);
            if (WorldLayout.Sum(Name + (int)kind, position, data) == entry.Sum) return data;
        }
        catch (IOException e) { why = e.Message; }
        damaged($"{kind} {position} can't be read from {path}, so that place is as it was last saved: {why}");
        return null;
    }

    void Forget(RecordKind kind, long position)
    {
        if (!entries[(int)kind].Remove(position, out var entry)) return;
        if (entry.Data != null) inMemory -= entry.Length;
        else if ((unused += entry.Length) == end) Empty();
    }

    void Empty()
    {
        (end, unused) = (0, 0);
        Cut();
    }

    /// <summary>Gives back the room behind what counts.</summary>
    void Cut()
    {
        try { file?.SetLength(end); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Writes what still counts to the beginning of the file. Everything moves towards the front, so nothing is overwritten that is still needed.</summary>
    void Shrink()
    {
        long to = 0;
        foreach (var (kind, position, entry) in Enum.GetValues<RecordKind>().SelectMany(kind => entries[(int)kind].Where(e => e.Value.Data == null).Select(e => (kind, e.Key, e.Value))).OrderBy(e => e.Value.At).ToList())
        {
            if (entry.At != to)
            {
                if (Read(kind, position, entry) is not { } data)
                {
                    Forget(kind, position);
                    continue;
                }
                try
                {
                    file!.Position = to;
                    file.Write(data);
                }
                catch (Exception)
                {
                    // It may have been written half over itself. All behind it is still where it was.
                    entries[(int)kind][position] = new Entry(data, 0, data.Length, 0);
                    inMemory += data.Length;
                    Entry[] left = [.. entries.SelectMany(e => e.Values).Where(v => v.Data == null)];
                    end = left.Select(v => v.At + v.Length).DefaultIfEmpty().Max();
                    unused = end - left.Sum(v => (long)v.Length);
                    throw;
                }
                entries[(int)kind][position] = entry with { At = to };
            }
            to += entry.Length;
        }
        (end, unused) = (to, 0);
        file!.SetLength(to);
    }
}
