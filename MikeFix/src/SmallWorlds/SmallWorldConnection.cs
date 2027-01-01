using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Common.Database;

namespace MikeFix.SmallWorlds;

/// <summary>
/// What the game talks to instead of its own connection, once a small world is open. Every answer is the one the game's own connection would give.
/// </summary>
internal sealed class SmallWorldConnection : IGameDbConnection
{
    const int UpkeepEveryMs = 2000, AfterTheGame = 1000;

    readonly WorldStore store;
    readonly ILogger log;
    readonly Action<string, int> tell;
    readonly Backups? backups;
    readonly DiskRoom? room;
    readonly Stage stage;
    Timer? upkeep;
    WorldPacker? packer;
    int busy;
    volatile bool toldNoBackup, closing, checking;

    /// <summary>Not while all of the world is read: the log can't be folded then, and would only grow.</summary>
    internal bool MayPack => !closing && !checking;

    /// <summary>For tests: all is read, and nothing is said about it yet.</summary>
    internal Action? Checked;

    /// <summary>What is free on the disk of a folder.</summary>
    internal System.Func<string, long?> Free = SafeFiles.FreeSpace;

    /// <param name="tell">Tells all players something, after so many milliseconds</param>
    /// <param name="backups">What makes backups while the world is open, if anything does</param>
    /// <param name="room">What watches the disk, if anything does</param>
    public SmallWorldConnection(WorldStore store, ILogger log, Action<string, int> tell, System.Func<SmallWorldConnection, Backups?>? backups = null, DiskRoom? room = null)
    {
        (this.store, this.log, this.tell) = (store, log, tell);
        this.backups = backups?.Invoke(this);
        this.room = room;
        if (room != null) store.MakeRoom = room.GiveUp;
        stage = new(store.Path, why => log.Error("{0}", why), e =>
        {
            log.Warning("From now on, land that was unloaded since the last save is only kept in memory: {0}", e.Message);
            if (WorldStore.IsFull(e, () => Free(Path.GetDirectoryName(store.Path)!))) store.NoteFull(e.Message);
        });
    }

    public bool IsReadOnly => false;

    /// <summary>Called on any thread when saving or reading gets into trouble or out of it, with the reason.</summary>
    public event Action<Trouble, string>? Trouble
    {
        add => store.Changed += value;
        remove => store.Changed -= value;
    }

    /// <summary>From now on, waiting saves are tried again and a long log is folded, in the background.</summary>
    public void StartUpkeep() => upkeep = new Timer(_ => Upkeep(), null, UpkeepEveryMs, UpkeepEveryMs);

    /// <summary>Below that, the room is kept for what the game saves. A step of packing needs some before it gives more back.</summary>
    const long LeastRoom = 1L << 30;

    /// <summary>From now on, land is packed in the background, if the player hasn't switched that off.</summary>
    /// <param name="isLoaded">If the game has a column in memory. Asked on another thread</param>
    /// <param name="leastToLearn">For tests</param>
    public void PackInBackground(MikeFixConfig config, System.Func<long, bool> isLoaded, System.Func<long, bool> isRegionLoaded, int? leastToLearn = null)
    {
        if (!config.SmallWorldPackInBackground) return;
        string folder = Path.GetDirectoryName(store.Path)!;
        packer = new(store, isLoaded, isRegionLoaded, text => log.Notification("The small world: {0}", text)) { MayWork = () => MayPack && Free(folder) is null or >= LeastRoom };
        if (leastToLearn is { } least) packer.LeastToLearn = least;
        packer.Start();
    }

    OtherReaders? readers;

    /// <summary>From now on, mods that open the world file themselves can read the land in it.</summary>
    public void LetOthersRead() => readers = OtherReaders.Start(store, log);

    bool warned;

    public void Upkeep()
    {
        // Folding can take longer than the pause between two calls.
        if (Interlocked.Exchange(ref busy, 1) != 0) return;
        try
        {
            if (!closing) room?.Tick();
            if (!closing) store.Retry();
            if (!closing && store.LogSize > WorldStore.FoldAbove) store.Fold();
            if (store.NeverFolds && !warned)
            {
                warned = true;
                log.Warning("The small world: the disk made errors while the log was folded into the world file. All that is saved is in the log, which grows until the world is opened again. Look at the disk.");
            }
            if (!closing) backups?.Tick();
        }
        catch (ObjectDisposedException) { }
        catch (Exception e)
        {
            // An exception on this thread would end the whole game. What it means for the world is known to the store.
            Quietly(() => log.Error("The world file: {0}", e));
        }
        finally
        {
            Volatile.Write(ref busy, 0);
        }
    }

    /// <summary>The end of the session: the last saves, and one complete file.</summary>
    public void Dispose()
    {
        closing = true;
        if (Interlocked.Exchange(ref upkeep, null) is { } timer)
        {
            using var done = new ManualResetEvent(false);
            if (timer.Dispose(done)) done.WaitOne();
        }
        packer?.Dispose();
        readers?.Dispose();
        backups?.Stop();
        // Room for the last saves.
        room?.Dispose();
        // What is still there was never to be saved: the game saves before it closes the world.
        stage.Dispose();
        bool whole = store.Close();
        string keep = whole || store.LogSize == 0 ? "" : $" Keep {Path.GetFileName(store.Path)}-wal beside it: it holds the newest part.";
        if (store.Unsaved > 0) log.Fatal("{0} of the last saves could not be written to the world. The world is as it was before them.{1}", store.Unsaved, keep);
        else if (whole) log.Notification("The small world is saved and closed");
        else if (store.State == SmallWorlds.Trouble.Stopped) log.Fatal("The world file is damaged, and what was changed after that was found is not saved.{0}", keep);
        else log.Warning("The small world is saved, but its log could not be folded ({0}).{1}", store.State, keep);
    }

    // ---- chunks, map chunks, map regions

    static long Place(ulong position) => unchecked((long)position);

    public bool ChunkExists(ulong position) => store.Exists(RecordKind.Chunk, Place(position));
    public bool MapChunkExists(ulong position) => store.Exists(RecordKind.MapChunk, Place(position));
    public bool MapRegionExists(ulong position) => store.Exists(RecordKind.MapRegion, Place(position));

    public byte[] GetChunk(ulong position) => store.Read(RecordKind.Chunk, Place(position))!;
    public byte[] GetMapChunk(ulong position) => store.Read(RecordKind.MapChunk, Place(position))!;
    /// <summary>How far a column is generated, without opening its maps. Null if it was never saved.</summary>
    public int? PassOf(ulong position)
    {
        if ((stage.Get(RecordKind.MapChunk, Place(position)) ?? store.Outline(Place(position))) is not { } record) return null;
        try { return PassIn(record); }
        // Something this short way doesn't know. The game knows how to read it.
        catch (Packed.PackedDataException) { return (int)Vintagestory.Server.ServerMapChunk.FromBytes(record).CurrentIncompletePass; }
    }

    static int PassIn(byte[] record)
    {
        var reader = new Packed.ByteReader(record);
        int pass = 0;
        while (!reader.AtEnd)
        {
            ulong tag = reader.Varint(uint.MaxValue);
            switch (tag & 7)
            {
                case 0:
                    int number = unchecked((int)reader.Varint());
                    // As the game has it in ServerMapChunk.
                    if (tag >> 3 == 4) pass = number;
                    break;
                case 1: reader.Raw(8); break;
                case 2: reader.Raw((int)reader.Varint(int.MaxValue)); break;
                case 5: reader.Raw(4); break;
                default: throw new Packed.PackedDataException("Groups are not known");
            }
        }
        return pass;
    }

    /// <summary>These columns were asked for and will be read soon.</summary>
    public void Expect(IEnumerable<ulong> positions) => store.Expect(positions.Select(Place), Math.Clamp(Environment.ProcessorCount / 4, 1, 4));

    public byte[] GetMapRegion(ulong position) => store.Read(RecordKind.MapRegion, Place(position))!;

    public void SetChunks(IEnumerable<DbChunk> chunks) => Save(RecordKind.Chunk, chunks);
    public void SetMapChunks(IEnumerable<DbChunk> mapchunks) => Save(RecordKind.MapChunk, mapchunks);
    public void SetMapRegions(IEnumerable<DbChunk> mapregions) => Save(RecordKind.MapRegion, mapregions);

    public void DeleteChunks(IEnumerable<ChunkPos> positions) => Delete(RecordKind.Chunk, positions);
    public void DeleteMapChunks(IEnumerable<ChunkPos> positions) => Delete(RecordKind.MapChunk, positions);
    public void DeleteMapRegions(IEnumerable<ChunkPos> positions) => Delete(RecordKind.MapRegion, positions);

    void Save(RecordKind kind, IEnumerable<DbChunk> records)
    {
        store.Save(kind, [.. Rows(kind, records).Select(row => (row.position, (byte[]?)row.data))]);
    }

    static List<(long position, byte[] data)> Rows(RecordKind kind, IEnumerable<DbChunk> records)
    {
        var rows = new List<(long, byte[])>();
        foreach (var record in records)
        {
            // As the game does it.
            if (kind != RecordKind.Chunk) record.Position.Y = 0;
            if (record.Data == null) throw new ArgumentException($"A {kind} at {record.Position} has no content", nameof(records));
            rows.Add((Place(record.Position.ToChunkIndex()), record.Data));
        }
        return rows;
    }

    // ---- what was unloaded since the last save

    public byte[]? GetStageChunk(ulong position) => stage.Get(RecordKind.Chunk, Place(position));
    public byte[]? GetStageMapChunk(ulong position) => stage.Get(RecordKind.MapChunk, Place(position));
    public byte[]? GetStageMapRegion(ulong position) => stage.Get(RecordKind.MapRegion, Place(position));

    public void SetStageChunks(IEnumerable<DbChunk> chunks) => stage.Set(RecordKind.Chunk, Rows(RecordKind.Chunk, chunks));
    public void SetStageMapChunks(IEnumerable<DbChunk> mapchunks) => stage.Set(RecordKind.MapChunk, Rows(RecordKind.MapChunk, mapchunks));
    public void SetStageMapRegions(IEnumerable<DbChunk> mapregions) => stage.Set(RecordKind.MapRegion, Rows(RecordKind.MapRegion, mapregions));

    public void MoveStageChunks() => stage.MoveTo(RecordKind.Chunk, rows => store.Save(RecordKind.Chunk, rows));
    public void MoveStageMapChunks() => stage.MoveTo(RecordKind.MapChunk, rows => store.Save(RecordKind.MapChunk, rows));
    public void MoveStageMapRegions() => stage.MoveTo(RecordKind.MapRegion, rows => store.Save(RecordKind.MapRegion, rows));

    public void ClearStageData() => stage.Clear();

    /// <summary>There are no map chunks and regions with a height. The game's own connection finds nothing to delete there. Like that one, this leaves what was unloaded since the last save.</summary>
    void Delete(RecordKind kind, IEnumerable<ChunkPos> positions) =>
        store.Save(kind, positions.Where(position => kind == RecordKind.Chunk || position.Y == 0).Select(position => (Place(position.ToChunkIndex()), (byte[]?)null)).ToList());

    public IEnumerable<DbChunk> GetAllChunks() => All(RecordKind.Chunk);
    public IEnumerable<DbChunk> GetAllMapChunks() => All(RecordKind.MapChunk);
    public IEnumerable<DbChunk> GetAllMapRegions() => All(RecordKind.MapRegion);

    public void ForAllChunks(Action<DbChunk> action)
    {
        foreach (var chunk in All(RecordKind.Chunk)) action(chunk);
    }

    IEnumerable<DbChunk> All(RecordKind kind)
    {
        foreach (long position in LandReader.ColumnByColumn(store.Positions(kind)))
        {
            // Deleted since the question was asked.
            if (store.Read(kind, position) is not { } data) continue;
            yield return new DbChunk(ChunkPos.FromChunkIndex_saveGamev2(unchecked((ulong)position)), data);
        }
    }

    // ---- players and game data

    public byte[] GetPlayerData(string playeruid) => store.Player(playeruid)!;
    public void SetPlayerData(string playeruid, byte[]? data) => store.SavePlayer(playeruid, data);
    public byte[] GetGameData() => store.GameData()!;
    public void StoreGameData(byte[] data) => store.SaveGameData(data);

    // ---- the file

    public bool QuickCorrectSaveGameVersionTest() => true;

    public bool OpenOrCreate(string filename, ref string errorMessage, bool requireWriteAccess, bool corruptionProtection, bool doIntegrityCheck) =>
        throw new NotSupportedException("A small world is opened by MikeFix");

    /// <summary>A command of the game that makes the file smaller. Here, folding is what comes closest.</summary>
    public void Vacuum() => store.Fold();

    public bool IntegrityCheck()
    {
        var result = store.Check();
        foreach (var problem in result.Problems) log.Error("The world file: {0}", problem);
        return result.Verdict == Verdict.Sound;
    }

    /// <summary>Reads and unpacks all of the world, while the game goes on. Given up when the world is closed. For another thread than the game's.</summary>
    public Result CheckAll() => CheckAll(() => false);

    /// <param name="stop">If it should be given up, besides that</param>
    public Result CheckAll(System.Func<bool> stop)
    {
        const string ending = "the world is being closed";
        checking = true;
        try
        {
            if (closing || stop()) return new(Verdict.Unavailable, [ending]);
            if (InTrouble() is { } before) return before;
            var result = store.Check(() => closing || stop(), deep: true);
            Checked?.Invoke();
            foreach (var problem in result.Problems) Quietly(() => log.Error("The world file: {0}", problem));
            if (closing || stop()) return new(Verdict.Unavailable, [ending]);
            // It was read as it was at the beginning. What came since then counts as well.
            return result.Verdict == Verdict.Sound && InTrouble() is { } since ? since : result;
        }
        catch (ObjectDisposedException)
        {
            return new(Verdict.Unavailable, [ending]);
        }
        finally
        {
            checking = false;
        }

        // What waits is in no file yet, so nobody could check it.
        Result? InTrouble() => store.State is SmallWorlds.Trouble.Damaged or SmallWorlds.Trouble.Stopped ? new(Verdict.Damaged, ["the world file was found damaged while playing"])
            : store.State != SmallWorlds.Trouble.None || store.Unsaved > 0 ? new(Verdict.Unavailable, ["not everything can be saved right now"])
            : store.NeverFolds ? new(Verdict.Unavailable, ["the disk has made errors since the world was opened. Close the world, look at the disk, and try it again"]) : null;
    }

    /// <summary>The game says "Backup complete!" whatever happens, and an exception here would end it. So a failure is told right after that.</summary>
    public void CreateBackup(string backupFilename)
    {
        try
        {
            string file = Path.Combine(GamePaths.Backups, backupFilename);
            // It would fill the disk otherwise, and then the server has to stop.
            long need = new FileInfo(store.Path).Length + store.LogSize + Backups.RoomToLeave;
            if (Free(Path.GetDirectoryName(file)!) is { } free && free < need) throw new IOException($"there is not enough room for it: {need >> 20} MB are needed, {free >> 20} MB are free");
            store.CopyTo(file, () => closing);
        }
        catch (ObjectDisposedException)
        {
            NoBackup("the world is being closed");
        }
        catch (Exception e)
        {
            NoBackup(e.Message);
        }
    }

    public void BackupPartial(string backupFileName, Vec2i start, Vec2i end, int mapSizeYinChunks) =>
        NoBackup("part of a world can't be copied while the world is small. Use /db backup for all of it");

    void NoBackup(string why)
    {
        Quietly(() => log.Error("The backup was NOT made: {0}", why));
        Quietly(() => tell("The backup was NOT made: " + why, AfterTheGame));
    }

    /// <summary>Players hear of it once, until a backup has worked again.</summary>
    public void BackupFailed(string why)
    {
        Quietly(() => log.Error("{0}", why));
        if (toldNoBackup) return;
        toldNoBackup = true;
        Quietly(() => tell(why, 0));
    }

    public void BackupMade(string text)
    {
        toldNoBackup = false;
        Quietly(() => log.Notification("{0}", text));
    }

    /// <summary>The server may be half gone already, and an exception on a background thread ends the program.</summary>
    static void Quietly(Action tellSomeone)
    {
        try { tellSomeone(); }
        catch (Exception) { }
    }
}

/// <summary>
/// Takes the place of the connection when a small world may not be opened, so that nothing can reach the file until the server has stopped.
/// </summary>
internal sealed class RefusedConnection(string why) : IGameDbConnection
{
    InvalidOperationException Refused => new(why);

    public bool IsReadOnly => true;
    public void Dispose() { }

    public bool OpenOrCreate(string filename, ref string errorMessage, bool requireWriteAccess, bool corruptionProtection, bool doIntegrityCheck) => throw Refused;
    public void CreateBackup(string backupFilename) => throw Refused;
    public void Vacuum() => throw Refused;
    public IEnumerable<DbChunk> GetAllChunks() => throw Refused;
    public IEnumerable<DbChunk> GetAllMapChunks() => throw Refused;
    public IEnumerable<DbChunk> GetAllMapRegions() => throw Refused;
    public void ForAllChunks(Action<DbChunk> action) => throw Refused;
    public byte[] GetPlayerData(string playeruid) => throw Refused;
    public void SetPlayerData(string playeruid, byte[]? data) => throw Refused;
    public bool ChunkExists(ulong position) => throw Refused;
    public bool MapChunkExists(ulong position) => throw Refused;
    public bool MapRegionExists(ulong position) => throw Refused;
    public byte[] GetChunk(ulong coord) => throw Refused;
    public byte[] GetMapChunk(ulong coord) => throw Refused;
    public byte[] GetMapRegion(ulong coord) => throw Refused;
    public void SetChunks(IEnumerable<DbChunk> chunks) => throw Refused;
    public void SetMapChunks(IEnumerable<DbChunk> mapchunks) => throw Refused;
    public void SetMapRegions(IEnumerable<DbChunk> mapregions) => throw Refused;
    public void DeleteChunks(IEnumerable<ChunkPos> chunkpositions) => throw Refused;
    public void DeleteMapChunks(IEnumerable<ChunkPos> chunkpositions) => throw Refused;
    public void DeleteMapRegions(IEnumerable<ChunkPos> chunkpositions) => throw Refused;
    public byte[] GetGameData() => throw Refused;
    public void StoreGameData(byte[] data) => throw Refused;
    public bool QuickCorrectSaveGameVersionTest() => throw Refused;
    public byte[] GetStageChunk(ulong coord) => throw Refused;
    public byte[] GetStageMapChunk(ulong coord) => throw Refused;
    public byte[] GetStageMapRegion(ulong coord) => throw Refused;
    public void SetStageChunks(IEnumerable<DbChunk> chunks) => throw Refused;
    public void SetStageMapChunks(IEnumerable<DbChunk> mapchunks) => throw Refused;
    public void SetStageMapRegions(IEnumerable<DbChunk> mapregions) => throw Refused;
    public void MoveStageChunks() => throw Refused;
    public void MoveStageMapChunks() => throw Refused;
    public void MoveStageMapRegions() => throw Refused;
    public void ClearStageData() => throw Refused;
    public bool IntegrityCheck() => throw Refused;
    public void BackupPartial(string backupFileName, Vec2i start, Vec2i end, int mapSizeYinChunks) => throw Refused;
}
