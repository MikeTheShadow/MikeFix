using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Xunit;

namespace MikeFix.Tests;

[Collection("config")]
public sealed class SmallWorldConnectionTests : IDisposable
{
    const string Version = "1.23.0-rc.1";

    sealed class Lines : LoggerBase
    {
        public readonly List<string> All = [];
        protected override void LogImpl(EnumLogType logType, string format, params object[] args)
        {
            lock (All) All.Add(logType + ": " + string.Format(format, args));
        }
    }

    readonly SmallWorldFiles files = new();
    readonly Lines log = new();
    readonly List<string> told = [];
    public void Dispose() => files.Dispose();

    static byte[] Bytes(int seed, int length = 100) => SmallWorldFiles.Bytes(seed, length);

    SmallWorldConnection Small(string name) => new(WorldStore.CreateNew(files.At(name)), log, (text, _) => told.Add(text));

    SQLiteDbConnectionv2 Plain(string name)
    {
        var plain = new SQLiteDbConnectionv2(log);
        string error = "";
        Assert.True(plain.OpenOrCreate(files.At(name), ref error, true, true, false), error);
        return plain;
    }

    /// <summary>The same calls on both, and after each of them the same answers.</summary>
    [Fact]
    public void Every_call_of_the_game_gives_what_its_own_connection_gives()
    {
        using var plain = Plain("plain");
        using var small = Small("small");
        IGameDbConnection[] both = [plain, small];
        var random = new Random(3);
        ChunkPos Place() => new(random.Next(3) * 700_000 + random.Next(3), random.Next(3) * 255, random.Next(3) * 900_000 + random.Next(3), random.Next(3) * 40);

        for (int i = 0; i < 600; i++)
        {
            var places = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Place()).ToList();
            var contents = places.Select((_, n) => Bytes(i * 10 + n, random.Next(4) == 0 ? 0 : random.Next(300))).ToList();
            string player = "player" + random.Next(4);
            int what = random.Next(14);
            foreach (var one in both)
            {
                var rows = places.Zip(contents, (place, data) => new DbChunk(place, data)).ToList();
                switch (what)
                {
                    case 0 or 1: one.SetChunks(rows); break;
                    case 2: one.SetMapChunks(rows); break;
                    case 3: one.SetMapRegions(rows); break;
                    case 4: one.DeleteChunks(places); break;
                    // With a height there is no such map chunk, and nothing is deleted.
                    case 5: one.DeleteMapChunks(i % 3 == 0 ? places : places.Select(Flat)); break;
                    case 6: one.DeleteMapRegions(places.Select(Flat)); break;
                    case 7: one.SetPlayerData(player, i % 5 == 0 ? null! : contents[0]); break;
                    case 8: one.StoreGameData(contents[0]); break;
                    case 9 or 10: one.SetStageChunks(rows); break;
                    case 11: one.SetStageMapChunks(rows); break;
                    case 12: one.SetStageMapRegions(rows); break;
                    case 13 when i % 4 == 0: one.ClearStageData(); break;
                    // In the order of the game.
                    case 13:
                        one.MoveStageMapRegions();
                        one.MoveStageMapChunks();
                        one.MoveStageChunks();
                        break;
                }
            }
            foreach (var place in places)
            {
                ulong at = place.ToChunkIndex(), flat = Flat(place).ToChunkIndex();
                Same(x => x.GetChunk(at));
                Same(x => x.GetMapChunk(flat));
                Same(x => x.GetMapRegion(flat));
                Same(x => x.GetStageChunk(at));
                Same(x => x.GetStageMapChunk(flat));
                Same(x => x.GetStageMapRegion(flat));
                Assert.Equal(plain.ChunkExists(at), small.ChunkExists(at));
                Assert.Equal(plain.MapChunkExists(flat), small.MapChunkExists(flat));
                Assert.Equal(plain.MapRegionExists(flat), small.MapRegionExists(flat));
            }
            Same(x => x.GetPlayerData(player));
            Same(x => x.GetGameData());
        }
        SameList(x => x.GetAllChunks());
        SameList(x => x.GetAllMapChunks());
        SameList(x => x.GetAllMapRegions());
        SameList(x =>
        {
            var all = new List<DbChunk>();
            x.ForAllChunks(all.Add);
            return all;
        });
        Assert.True(small.QuickCorrectSaveGameVersionTest());
        Assert.True(small.IntegrityCheck());
        Assert.False(small.IsReadOnly);
        small.Vacuum();

        void Same(System.Func<IGameDbConnection, byte[]?> question) => Assert.Equal(question(plain), question(small));
        void SameList(System.Func<IGameDbConnection, IEnumerable<DbChunk>> question)
        {
            // In another order: the game doesn't ask for one, and column by column nothing has to be unpacked twice.
            var expected = question(plain).OrderBy(x => x.Position.ToChunkIndex()).ToList();
            var found = question(small).OrderBy(x => x.Position.ToChunkIndex()).ToList();
            Assert.NotEmpty(expected);
            Assert.Equal(expected.Select(x => x.Position.ToChunkIndex()), found.Select(x => x.Position.ToChunkIndex()));
            Assert.Equal(expected.Select(x => x.Data), found.Select(x => x.Data));
        }
        static ChunkPos Flat(ChunkPos place) => new(place.X, 0, place.Z, place.Dimension);
    }

    /// <summary>Deleting has calls of its own. Content that is missing by mistake must not delete what is there.</summary>
    [Fact]
    public void Missing_content_is_an_error_and_deletes_nothing()
    {
        using var small = Small("small");
        var place = new ChunkPos(1, 0, 1, 0);
        small.SetChunks([new DbChunk(place, Bytes(1))]);
        Assert.Throws<ArgumentException>(() => small.SetChunks([new DbChunk(place, null)]));
        Assert.Throws<ArgumentNullException>(() => small.StoreGameData(null!));
        Assert.Equal(Bytes(1), small.GetChunk(place.ToChunkIndex()));
    }

    [Fact]
    public void Closing_leaves_one_file()
    {
        using (var small = Small("small")) small.StoreGameData(Bytes(1));
        Assert.Equal([files.At("small")], Directory.GetFiles(files.Folder));
    }

    [Fact]
    public void A_refused_connection_lets_nothing_through()
    {
        IGameDbConnection refused = new RefusedConnection("because of this");
        int checked_ = 0;
        foreach (var method in typeof(IGameDbConnection).GetMethods())
        {
            var arguments = method.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
            if (method.Name == "get_IsReadOnly") continue;
            var error = Assert.Throws<TargetInvocationException>(() => method.Invoke(refused, arguments)).InnerException;
            Assert.IsType<InvalidOperationException>(error);
            Assert.Contains("because of this", error!.Message);
            checked_++;
        }
        Assert.True(checked_ > 25);
        refused.Dispose();
    }

    /// <summary>A backup that is asked for while the server stops. Its owner should understand why there is none.</summary>
    [Fact]
    public void A_backup_that_comes_after_the_world_was_closed_says_why_there_is_none()
    {
        var small = Small("small");
        small.Dispose();
        small.CreateBackup(files.At("too late.vcdbs"));
        Assert.Contains("NOT made: the world is being closed", Assert.Single(told));
        Assert.False(File.Exists(files.At("too late.vcdbs")));
    }

    [Fact]
    public void The_backup_command_makes_a_checked_copy_or_says_that_it_did_not()
    {
        string before = GamePaths.DataPath;
        GamePaths.DataPath = files.Folder;
        try
        {
            Directory.CreateDirectory(GamePaths.Backups);
            using var small = Small("small");
            small.StoreGameData(Bytes(1));
            small.CreateBackup("copy.vcdbs");
            Assert.Equal(Verdict.Sound, WorldCheck.Check(Path.Combine(GamePaths.Backups, "copy.vcdbs")).Verdict);
            Assert.Empty(told);

            Directory.Delete(GamePaths.Backups, true);
            small.CreateBackup("copy.vcdbs");
            Assert.Contains("NOT", Assert.Single(told));
            small.BackupPartial("part.vcdbs", new Vec2i(0, 0), new Vec2i(1, 1), 8);
            Assert.Equal(2, told.Count);
            Assert.Contains("NOT", told[1]);
        }
        finally
        {
            GamePaths.DataPath = before;
        }
    }

    [Fact]
    public void Upkeep_saves_what_waited_and_folds_a_long_log()
    {
        string world = files.At("small");
        using var small = Small("small");
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "begin immediate");
            small.StoreGameData(Bytes(1));
        }
        small.Upkeep();
        using (var other = SmallWorldFiles.Connect(world)) Assert.Equal(Bytes(1), SmallWorldFiles.Run(other, "select data from gamedata"));

        for (int i = 0; i < 70; i++) small.SetChunks([new DbChunk(new ChunkPos(i, 0, 0, 0), Bytes(i, 1_000_000))]);
        Assert.True(new FileInfo(world + "-wal").Length > WorldStore.FoldAbove);
        small.Upkeep();
        Assert.Equal(0, new FileInfo(world + "-wal").Length);
    }

    // ---- taking over

    GameDatabase Opened(string name)
    {
        var database = new GameDatabase(log);
        Assert.True(database.OpenConnection(files.At(name), 2, true, false));
        return database;
    }

    static IGameDbConnection Inside(GameDatabase database) => (IGameDbConnection)AccessTools.Field(typeof(GameDatabase), "connection").GetValue(database)!;

    [Fact]
    public void A_small_world_is_taken_over()
    {
        files.Make("world");
        using (var database = Opened("world"))
        {
            Assert.Null(SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var small));
            Assert.Same(small, Inside(database));
            Assert.Equal(Bytes(402, 700), database.GetPlayerData("player2"));
            database.SetPlayerData("player2", Bytes(1));
        }
        Assert.Equal([files.At("world")], Directory.GetFiles(files.Folder));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(files.At("world")).Verdict);
    }

    [Fact]
    public void A_plain_world_is_left_alone()
    {
        using var database = Opened("plain");
        database.SetPlayerData("a", Bytes(1));
        var before = Inside(database);
        Assert.Null(SmallWorldStart.TakeOver(database, "9.99.9", log, (_, _) => { }, out var small));
        Assert.Null(small);
        Assert.Same(before, Inside(database));
        database.SetPlayerData("a", Bytes(2));
        Assert.Equal(Bytes(2), database.GetPlayerData("a"));
    }

    /// <summary>The game keeps its own writes back then, but not those of a small world: packing, upkeep and backups.</summary>
    [Fact]
    public void A_server_that_may_only_read_does_not_open_a_small_world()
    {
        string world = files.Make("world");
        byte[] before = SmallWorldFiles.Read(world);
        using var database = new GameDatabase(log);
        Assert.True(database.OpenConnection(world, 2, out _, false, true, false));
        string? reason = SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var small);
        Assert.Null(small);
        Assert.Contains("--readonly", reason);
        Assert.IsType<RefusedConnection>(Inside(database));
        Assert.Equal(before, SmallWorldFiles.Read(world));
    }

    [Theory]
    [InlineData("9.99.9", Version, null)]
    [InlineData(Version, "gamedata is damaged", "update mf_state set writer=1; update gamedata set data=x'00'; update mf_state set writer=0")]
    [InlineData(Version, "format 7", "update mf_state set format=7")]
    public void A_world_that_is_refused_is_not_touched_and_says_why(string version, string why, string? damage)
    {
        string world = files.Make("world");
        if (damage != null)
        {
            using var other = SmallWorldFiles.Connect(world);
            SmallWorldFiles.Run(other, damage);
        }
        using (var database = Opened("world"))
        {
            byte[] before = SmallWorldFiles.Read(world);
            string? reason = SmallWorldStart.TakeOver(database, version, log, (_, _) => { }, out var small);
            Assert.Null(small);
            Assert.Contains(why, reason);
            Assert.Contains("Nothing was changed", reason);
            Assert.IsType<RefusedConnection>(Inside(database));
            Assert.Throws<InvalidOperationException>(() => database.GetChunk(5, 0, 5));
            Assert.Throws<InvalidOperationException>(() => database.SetPlayerData("player1", Bytes(1)));
            Assert.Equal(before, SmallWorldFiles.Read(world));
        }
    }

    /// <summary>The game has the file open already, and would fold the wrong log into the world when its connection is closed.</summary>
    [Fact]
    public void A_log_of_another_copy_is_refused_and_kept()
    {
        string world = files.Make("world"), other = files.At("other");
        File.Copy(world, other);
        string log1 = files.At("log");
        using (var connection = SmallWorldFiles.Connect(other))
        {
            SmallWorldFiles.Run(connection, "update mf_chunk set data=x'01' where position=0");
            File.Copy(other + "-wal", log1);
        }
        File.Move(log1, world + "-wal", true);
        File.Delete(world + "-shm");
        byte[] main = SmallWorldFiles.Read(world), wal = SmallWorldFiles.Read(world + "-wal");
        using (var database = Opened("world"))
        {
            Assert.Contains("world-wal", SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out _));
        }
        Assert.Equal(main, SmallWorldFiles.Read(world));
        Assert.Equal(wal, SmallWorldFiles.Read(world + "-wal"));
    }

    [Fact]
    public void Small_worlds_are_off_unless_chosen() => Assert.False(new MikeFixConfig().SmallWorlds);

    /// <summary>The game would read the small world through the log of a plain one, take it for plain, and fold that log into it.</summary>
    [Fact]
    public void A_log_of_a_plain_world_beside_a_small_one_is_refused_and_kept()
    {
        string world = files.Make("world");
        using (var plain = Plain("plain"))
        {
            for (int i = 0; i < 200; i++) plain.SetPlayerData("player" + i, Bytes(i, 3000));
            File.Copy(files.At("plain") + "-wal", world + "-wal", true);
        }
        byte[] main = SmallWorldFiles.Read(world), wal = SmallWorldFiles.Read(world + "-wal");
        using (var database = Opened("world"))
        {
            Assert.Contains("world-wal", SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var small));
            Assert.Null(small);
        }
        Assert.Equal(main, SmallWorldFiles.Read(world));
        Assert.Equal(wal, SmallWorldFiles.Read(world + "-wal"));
    }

    /// <summary>A backup runs on a thread where an exception ends the game. That may be when the server is half gone already.</summary>
    [Fact]
    public void Not_being_able_to_tell_does_not_end_the_game()
    {
        using var small = new SmallWorldConnection(WorldStore.CreateNew(files.At("small")), log, (_, _) => throw new InvalidOperationException("the server is gone"));
        small.BackupPartial("part.vcdbs", new Vec2i(0, 0), new Vec2i(1, 1), 8);
        small.CreateBackup("no/such/folder/copy.vcdbs");
        Assert.Equal(2, log.All.Count(line => line.Contains("NOT")));
    }

    [Fact]
    public void Land_is_packed_in_the_background_unless_the_player_has_switched_that_off()
    {
        Assert.True(new MikeFixConfig().SmallWorldPackInBackground);
        string file = files.At("small");
        using (var store = WorldStore.CreateNew(file))
        {
            for (int i = 0; i < 12; i++)
            {
                var (map, chunks) = PackedSamples.Column(i, SampleKind.Ordinary, 2);
                store.Save(RecordKind.Chunk, chunks.Select((chunk, y) => (WorldLayout.At(100 + i, y), (byte[]?)chunk)).ToList());
                store.Save(RecordKind.MapChunk, [(100 + i, map)]);
            }
            store.Close();
        }
        Assert.Equal(24, Fresh(false, null));
        // Not enough room: the last saves need it more.
        Assert.Equal(24, Fresh(true, 100L << 20));
        Assert.Equal(0, Fresh(true, null));

        long Fresh(bool pack, long? free)
        {
            var store = WorldStore.Open(file);
            using (var small = new SmallWorldConnection(store, log, (_, _) => { }) { Free = _ => free })
            {
                small.PackInBackground(new MikeFixConfig { SmallWorldPackInBackground = pack }, _ => false, _ => false, 10);
                for (var time = System.Diagnostics.Stopwatch.StartNew(); time.ElapsedMilliseconds < (pack && free == null ? 20_000 : 500) && store.FreshColumns().Count > 0;) System.Threading.Thread.Sleep(20);
            }
            using var world = SmallWorldFiles.Connect(file);
            return (long)SmallWorldFiles.Run(world, "select count(*) from mf_chunk")!;
        }
    }

    /// <summary>As the game itself reads it from the whole map chunk.</summary>
    [Fact]
    public void How_far_a_column_is_generated_is_known_without_its_maps()
    {
        Assert.True(new MikeFixConfig().SmallWorldUnpackAhead);
        var store = WorldStore.CreateNew(files.At("small"));
        using var small = new SmallWorldConnection(store, log, (_, _) => { });
        for (int i = 0; i < 12; i++)
        {
            var map = new Vintagestory.Server.ServerMapChunk { RainHeightMap = new ushort[1024], WorldGenTerrainHeightMap = new ushort[1024], TopRockIdMap = new int[1024], SedimentaryThicknessMap = new ushort[1024], CaveHeightDistort = new byte[1024],
                Moddata = new() { ["a"] = [32, 1, 2] }, CurrentIncompletePass = (Vintagestory.API.Server.EnumWorldGenPass)(i % 7) };
            store.Save(RecordKind.Chunk, [(100 + i, PackedSamples.Column(i, SampleKind.Ordinary, 1).chunks[0])]);
            store.Save(RecordKind.MapChunk, [(100 + i, map.ToBytes())]);
        }
        Same();
        using (var packer = new WorldPacker(store, _ => false, _ => false, _ => { }) { LeastToLearn = 10, SettledMs = -1 }) while (packer.Step()) { }
        Assert.Empty(store.FreshColumns());
        Same();
        Assert.Null(small.PassOf(5));
        // As the game never writes it, but reads it: a number in a longer form than it needs, in a field nobody knows.
        store.Save(RecordKind.MapChunk, [(111, small.GetMapChunk(111).Concat(new byte[] { 0xF8, 0x07, 0x81, 0x00 }).ToArray())]);
        Same();

        // Unloaded since the last save: that is what the game would load.
        int before = small.PassOf(105)!.Value;
        var unloaded = Vintagestory.Server.ServerMapChunk.FromBytes(small.GetMapChunk(105));
        unloaded.CurrentIncompletePass = before == 5 ? Vintagestory.API.Server.EnumWorldGenPass.Terrain : Vintagestory.API.Server.EnumWorldGenPass.Done;
        small.SetStageMapChunks([new DbChunk(ChunkPos.FromChunkIndex_saveGamev2(105), unloaded.ToBytes()), new DbChunk(ChunkPos.FromChunkIndex_saveGamev2(5), unloaded.ToBytes())]);
        Assert.Equal((int)unloaded.CurrentIncompletePass, small.PassOf(105));
        Assert.Equal((int)unloaded.CurrentIncompletePass, small.PassOf(5));

        void Same()
        {
            for (ulong i = 100; i < 112; i++) Assert.Equal((int)Vintagestory.Server.ServerMapChunk.FromBytes(small.GetMapChunk(i)).CurrentIncompletePass, small.PassOf(i));
        }
    }

    [Fact]
    public void One_backup_is_kept_unless_the_player_wants_it_otherwise()
    {
        using var store = WorldStore.Open(files.Make("world"));
        Assert.Null(SmallWorldStart.BackupsFor(new MikeFixConfig { SmallWorldBackups = false }, store, files.At("Backups"), _ => { }, _ => { }));
        Assert.NotNull(SmallWorldStart.BackupsFor(new MikeFixConfig(), store, files.At("Backups"), _ => { }, _ => { }));
        Assert.Equal(new BackupSettings(60, 1, 0, ""), SmallWorldStart.BackupSettingsOf(new MikeFixConfig()));
        // Written as null in the file by somebody.
        Assert.Equal("", SmallWorldStart.BackupSettingsOf(new MikeFixConfig { SmallWorldBackupFolder = null! }).Folder);
    }

    [Fact]
    public void The_upkeep_makes_backups_and_closing_ends_that()
    {
        long time = 1_000_000;
        var made = new List<string>();
        var store = WorldStore.Open(files.Make("world"), () => time);
        var backups = new Backups(store, new(60, 2, 3, ""), files.At("Backups"), () => time, () => new DateTime(2026, 12, 27), text => made.Add("failed: " + text), made.Add) { Room = _ => long.MaxValue };
        var small = new SmallWorldConnection(store, log, (_, _) => { }, _ => backups);
        small.SetPlayerData("player1", Bytes(1));
        time += 120_000;
        small.Upkeep();
        backups.Wait();
        Assert.Contains("is made and checked", Assert.Single(made));
        small.SetPlayerData("player1", Bytes(2));
        time += 7_200_000;
        small.Dispose();
        backups.Tick();
        backups.Wait();
        Assert.Single(made);
    }

    [Fact]
    public void The_upkeep_watches_the_disk_and_closing_gives_the_room_back()
    {
        string world = files.Make("world"), reserve = world + DiskRoom.Name;
        var store = WorldStore.Open(world);
        var small = new SmallWorldConnection(store, log, (_, _) => { }, room: new DiskRoom(world, () => 1L << 40, _ => { }, 1 << 20));
        small.Upkeep();
        Assert.True(File.Exists(reserve));
        Assert.True(store.MakeRoom!());
        Assert.False(File.Exists(reserve));
        small.Dispose();
        Assert.Equal([world], Directory.GetFiles(files.Folder));
    }

    [Fact]
    public void Watching_the_disk_can_be_switched_off()
    {
        Assert.Null(SmallWorldStart.RoomFor(new MikeFixConfig { SmallWorldWatchDisk = false }, "world", _ => { }));
        Assert.NotNull(SmallWorldStart.RoomFor(new MikeFixConfig(), "world", _ => { }));
    }

    /// <summary>Whoever has switched them on relies on them. Once is enough, though, until one works again.</summary>
    [Fact]
    public void Players_are_told_once_that_there_is_no_backup()
    {
        long time = 1_000_000, room = 0;
        var told = new List<string>();
        var store = WorldStore.Open(files.Make("world"), () => time);
        Backups? backups = null;
        using var small = new SmallWorldConnection(store, log, (text, _) => told.Add(text), connection =>
            backups = new Backups(store, new(1, 2, 3, ""), files.At("Backups"), () => time, () => new DateTime(2026, 12, 27), connection.BackupFailed, connection.BackupMade) { Room = _ => room });
        void Next(byte value)
        {
            small.SetPlayerData("player1", [value]);
            time += 120_000;
            small.Upkeep();
            backups!.Wait();
        }
        Next(1);
        Next(2);
        Assert.Contains("room", Assert.Single(told));
        Assert.Equal(2, log.All.Count(line => line.Contains("There is no new backup")));
        room = long.MaxValue;
        Next(3);
        Assert.Single(told);
        room = 0;
        Next(4);
        Assert.Equal(2, told.Count);
    }

    [Fact]
    public void Closing_with_unsaved_calls_says_to_keep_the_log()
    {
        string world = files.Make("world");
        var small = new SmallWorldConnection(WorldStore.Open(world), log, (_, _) => { });
        small.SetPlayerData("player1", Bytes(1));
        using (var other = SmallWorldFiles.Connect(world))
        {
            SmallWorldFiles.Run(other, "begin immediate");
            small.SetPlayerData("player2", Bytes(2));
            SmallWorldFiles.Run(other, "delete from mf_player where playeruid='player2'");
            SmallWorldFiles.Run(other, "commit");
            small.Dispose();
        }
        string fatal = Assert.Single(log.All, line => line.StartsWith("Fatal"));
        Assert.Contains("Keep world-wal", fatal);
    }

    [Fact]
    public void Damage_found_by_the_check_of_the_game_stops_folding()
    {
        string world = files.Make("world");
        using var small = new SmallWorldConnection(WorldStore.Open(world), log, (_, _) => { });
        var found = new List<Trouble>();
        small.Trouble += (trouble, _) => found.Add(trouble);
        Assert.True(small.IntegrityCheck());
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        Assert.False(small.IntegrityCheck());
        Assert.Equal([Trouble.Damaged], found);
    }

    /// <summary>The log belongs to this world and holds its newest saves. Nobody may be told to take it away.</summary>
    [Fact]
    public void For_a_damaged_log_nobody_is_told_to_move_it()
    {
        string world = files.Make("world");
        using (var store = WorldStore.Open(world)) store.Close();
        using (var store = WorldStore.Open(world))
        {
            for (int i = 0; i < 5; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 9000))]);
        }
        SmallWorldFiles.Flip(world + "-wal", 32 + 24 + 500);
        using var database = Opened("world");
        string reason = SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out _)!;
        Assert.Contains("copy", reason);
        Assert.DoesNotContain("move", reason);
    }

    /// <summary>Whoever can't open a world has to know what to do now. The program is there before anything else is tried.</summary>
    [Theory]
    [InlineData("9.99.9")]
    [InlineData(Version)]
    public void A_refused_world_names_the_program(string version)
    {
        string world = files.Make("world");
        using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_chunk set data=x'00' where position=0");
        using var database = Opened("world");
        string reason = SmallWorldStart.TakeOver(database, version, log, (_, _) => { }, out _, wayIn: path => path == world ? "/data/MikeFix/worlds.sh" : null)!;
        Assert.Contains("/data/MikeFix/worlds.sh", reason);
    }

    [Fact]
    public void For_a_normal_world_no_program_is_put_anywhere()
    {
        using (var plain = SmallWorldFiles.Connect(files.At("plain"))) SmallWorldFiles.Run(plain, "create table x(y)");
        using var database = Opened("plain");
        Assert.Null(SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out _, wayIn: _ => throw new InvalidOperationException("nobody asked for it")));
    }

    [Fact]
    public void A_world_behind_a_link_is_named_as_the_real_file()
    {
        if (OperatingSystem.IsWindows()) return;
        files.Make("real");
        File.CreateSymbolicLink(files.At("link"), files.At("real"));
        using var database = Opened("link");
        Assert.Contains("real was made", SmallWorldStart.TakeOver(database, "9.99.9", log, (_, _) => { }, out _));
    }

    sealed class ChunkThreadOfStratum { public object? stratumReadPool; }

    /// <summary>With a setting of its own, Stratum reads the file past every connection of the game, and finds only locked tables there.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_server_that_reads_the_file_itself_is_refused(bool itself)
    {
        var thread = new ChunkThreadOfStratum { stratumReadPool = itself ? new object() : null };
        Assert.Equal(itself, SmallWorldStart.ReadsPastUs(thread));
        Assert.False(SmallWorldStart.ReadsPastUs(new object()));

        string world = files.Make("world");
        byte[] before = SmallWorldFiles.Read(world);
        using var database = Opened("world");
        string? reason = SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out var small, pastUs: SmallWorldStart.ReadsPastUs(thread));
        Assert.Equal(itself, small == null);
        if (!itself)
        {
            Assert.Null(reason);
            return;
        }
        Assert.Contains("ChunkIo", reason);
        Assert.Contains("stratum-performance.json", reason);
        Assert.Contains("Nothing was changed", reason);
        Assert.Equal(before, SmallWorldFiles.Read(world));
    }

    /// <summary>The names of tables say nothing to a player. Whoever helps them finds the numbers in the log.</summary>
    [Fact]
    public void Damaged_land_is_named_in_words()
    {
        string world = files.Make("world");
        long[] places = [SmallWorldFiles.Chunk(0, 0), SmallWorldFiles.Chunk(3, 0), SmallWorldFiles.Chunk(5, 0)];
        foreach (long place in places) Damage(world, place);
        using var database = Opened("world");
        string reason = SmallWorldStart.TakeOver(database, Version, log, (_, _) => { }, out _)!;
        Assert.Contains("3 pieces of the world are damaged", reason);
        Assert.DoesNotContain("mf_", reason);
        foreach (long place in places) Assert.Contains(log.All, line => line.Contains($"mf_chunk {place} is damaged"));
    }

    [Theory]
    [InlineData("1 piece of the world is damaged", "mf_mapregion 5 is lost")]
    [InlineData("player abc is damaged", "player abc is damaged")]
    [InlineData("2 pieces of the world are damaged, and also: gamedata is damaged", "mf_chunk 5 is lost", "gamedata is damaged", "mf_list 7 is damaged")]
    [InlineData("gamedata is damaged, and 1 more", "gamedata is damaged", "player abc is lost")]
    [InlineData("its own notes are damaged", "mf_state has the format 0")]
    public void Every_kind_of_damage_has_words(string words, params string[] problems) => Assert.Equal(words, SmallWorldStart.InWords(problems));

    void Damage(string world, long position)
    {
        using var other = SmallWorldFiles.Connect(world);
        SmallWorldFiles.Run(other, $"update mf_chunk set data=x'00' where position={position}");
    }

    /// <summary>A server that hangs, and the host starts another one: each would write its own old state over what the other has saved.</summary>
    [Fact]
    public void Only_one_has_a_world_open()
    {
        string world = files.Make("small");
        using (var first = WorldStore.Open(world))
        {
            var refused = Assert.Throws<WorldRefusedException>(() => WorldStore.Open(world));
            Assert.Equal(Verdict.Unavailable, refused.Result.Verdict);
            Assert.Contains("in use", refused.Result.Problems[0]);
            first.SavePlayer("still here", [1]);
        }
        using (var next = WorldStore.Open(world))
        {
            Assert.Equal([1], next.Player("still here"));
            Assert.True(next.Close());
        }
        Assert.Equal([world], Directory.GetFiles(files.Folder));
    }

    [Fact]
    public void After_damage_nobody_is_told_that_all_is_saved()
    {
        string world = files.Make("small");
        using (var small = new SmallWorldConnection(WorldStore.Open(world), log, (_, _) => { }))
        {
            using (var other = SmallWorldFiles.Connect(world)) SmallWorldFiles.Run(other, "update mf_player set sum=5 where playeruid='player1'");
            Assert.ThrowsAny<Exception>(() => small.SetPlayerData("player1", [1]));
        }
        Assert.DoesNotContain(log.All, line => line.Contains("is saved"));
        Assert.Contains(log.All, line => line.StartsWith("Fatal") && line.Contains("not saved"));
    }

    /// <summary>Something can go wrong before the server listens. It has to hear of it all the same, because it stops then.</summary>
    [Fact]
    public void What_happens_before_anybody_listens_is_told_later()
    {
        string world = files.Make("small");
        using var store = WorldStore.Open(world);
        Damage(world, 0);
        Assert.ThrowsAny<Exception>(() => store.Read(RecordKind.Chunk, 0));
        var heard = new List<Trouble>();
        store.Changed += (trouble, _) => heard.Add(trouble);
        store.Retry();
        Assert.Equal([Trouble.Damaged], heard);
    }

    /// <summary>The room it takes is needed for the last saves then.</summary>
    [Fact]
    public void A_copy_is_given_up_when_there_is_trouble()
    {
        string world = files.Make("small");
        using var store = WorldStore.Open(world);
        store.Save(RecordKind.Chunk, [.. Enumerable.Range(0, 200).Select(i => (5000L + i, (byte[]?)Bytes(i, 20_000)))]);
        bool asked = false;
        var e = Assert.ThrowsAny<Exception>(() => store.CopyTo(files.At("copy"), () =>
        {
            if (asked) return false;
            asked = true;
            Damage(world, 0);
            Assert.ThrowsAny<Exception>(() => store.Read(RecordKind.Chunk, 0));
            return false;
        }));
        Assert.True(asked);
        Assert.IsAssignableFrom<IOException>(e);
        Assert.Empty(Directory.GetFiles(files.Folder, "copy*"));
    }

    [Fact]
    public void Closing_gives_up_a_copy_that_a_player_has_asked_for()
    {
        string world = files.Make("small");
        var small = new SmallWorldConnection(WorldStore.Open(world), log, (_, _) => { });
        for (int i = 0; i < 40; i++) small.SetChunks([.. Enumerable.Range(0, 20).Select(k => new DbChunk(new ChunkPos(i, k, 5, 0), Bytes(i, 100_000)))]);
        string copy = files.At("asked for.vcdbs");
        var making = System.Threading.Tasks.Task.Run(() => small.CreateBackup(copy));
        Assert.True(System.Threading.SpinWait.SpinUntil(() => new FileInfo(copy + ".unfinished") is { Exists: true, Length: > 1 << 20 }, 10_000));
        small.Dispose();
        making.Wait();
        Assert.False(File.Exists(copy));
        Assert.Contains(log.All, line => line.Contains("NOT made"));
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    /// <summary>A copy that fills the disk would stop the server.</summary>
    [Fact]
    public void No_copy_is_begun_without_room_for_it()
    {
        using var small = Small("small");
        small.SetPlayerData("someone", Bytes(1));
        small.Free = _ => 100 << 20;
        small.CreateBackup(files.At("asked for.vcdbs"));
        Assert.False(File.Exists(files.At("asked for.vcdbs")));
        Assert.Contains(log.All, line => line.Contains("NOT made") && line.Contains("room"));
        small.Free = _ => null;
        small.CreateBackup(files.At("asked for.vcdbs"));
        Assert.True(File.Exists(files.At("asked for.vcdbs")));
    }

    /// <summary>A virus scanner can hold the reserve for a moment.</summary>
    [Fact]
    public void Room_that_could_not_be_made_is_asked_for_again()
    {
        string world = files.Make("small");
        long time = 1_000_000;
        using var store = WorldStore.Open(world, () => time);
        int asked = 0;
        store.MakeRoom = () => ++asked == 3;
        for (int i = 0; i < 6; i++) store.WasFull("full");
        Assert.Equal(3, asked);
        Assert.Equal(Trouble.Full, store.State);
    }

    /// <summary>However long a dying disk takes to flush the log for folding, no save is half written meanwhile.</summary>
    [Fact]
    public void No_save_is_written_while_folding_flushes_the_log()
    {
        using var store = WorldStore.CreateNew(files.At("small"));
        for (int i = 0; i < 20; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 100_000))]);
        System.Threading.Tasks.Task? save = null;
        long size = 0;
        int times = 0;
        store.Flushing = () =>
        {
            times++;
            size = store.LogSize;
            save = System.Threading.Tasks.Task.Run(() => store.SavePlayer("meanwhile", [1]));
            Assert.False(save.Wait(300));
            Assert.Equal(size, store.LogSize);
        };
        Assert.True(store.Fold());
        Assert.Equal(1, times);
        Assert.True(save!.Wait(10_000));
        Assert.Equal([1], store.Player("meanwhile"));
        Assert.Equal(0, store.Unsaved);
    }

    [Fact]
    public void If_folding_can_not_flush_the_log_it_is_written_again()
    {
        string world = files.At("small");
        using var store = WorldStore.CreateNew(world);
        for (int i = 0; i < 20; i++) store.Save(RecordKind.Chunk, [(i, Bytes(i, 100_000))]);
        bool fails = true;
        // What is thrown there is the same for SQLite as a disk that fails.
        store.Flushing = () =>
        {
            if (fails) throw new IOException("a broken disk");
        };
        var old = new DateTime(2020, 1, 1);
        File.SetLastWriteTime(world + "-wal", old);
        Assert.False(store.Fold());
        Assert.NotEqual(old, File.GetLastWriteTime(world + "-wal"));
        Assert.Equal(0, store.Unsaved);
        Assert.Equal(Trouble.None, store.State);
        fails = false;
        Assert.True(store.Fold());
        Assert.True(store.Close());
        Assert.Equal(Verdict.Sound, WorldCheck.Check(world).Verdict);
    }

    [Fact]
    public void Closing_waits_for_an_in_flight_upkeep_timer_callback()
    {
        string world = files.Make("small");
        var store = WorldStore.Open(world);
        using var entered = new System.Threading.ManualResetEventSlim();
        using var release = new System.Threading.ManualResetEventSlim();
        bool finished = false;
        var small = new SmallWorldConnection(store, log, (_, _) => { });
        // Trigger upkeep on a short timer and hold it inside store.Flushing while Dispose() starts.
        for (int i = 0; i < 70; i++) store.Save(RecordKind.Chunk, [(5000 + i, Bytes(i, 1_000_000))]);
        store.Flushing = () =>
        {
            entered.Set();
            release.Wait(5000);
            finished = true;
        };
        AccessTools.Field(typeof(SmallWorldConnection), "upkeep").SetValue(small, new System.Threading.Timer(_ => small.Upkeep(), null, 10, System.Threading.Timeout.Infinite));
        Assert.True(entered.Wait(5000));
        var disposing = System.Threading.Tasks.Task.Run(() => small.Dispose());
        Assert.False(disposing.Wait(150));
        release.Set();
        Assert.True(disposing.Wait(5000));
        Assert.True(finished);
    }
}
