using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace MikeFix.SmallWorlds;

/// <summary>
/// The game has opened the world before any mod is loaded. If it is a small one, this checks all of it and then takes the place of the game's
/// connection. No patch is involved, so another mod that removes patches can't undo it in the middle of a session.
/// </summary>
internal static class SmallWorldStart
{
    /// <summary>
    /// Another version may expect something else from the world file. So on any other version a small world stays closed, untouched, until MikeFix has
    /// been tested with it.
    /// </summary>
    public static readonly string[] TestedVersions = ["1.23.0-rc.1"];

    public static void Begin(ICoreServerAPI api, ILogger log)
    {
        if (api.World is not ServerMain server) return;
        if (AccessTools.Field(typeof(ServerMain), "chunkThread")?.GetValue(server) is not { } thread
            || AccessTools.Field(thread.GetType(), "gameDatabase")?.GetValue(thread) is not GameDatabase database)
        {
            // A small world is locked against the game itself, so nothing happens to it.
            log.Error("This version of the game keeps its world file elsewhere. Small worlds can't be opened");
            return;
        }

        SmallWorldConnection? small = null;
        bool pastUs = ReadsPastUs(thread);
        bool corruptionProtection = server.Config.CorruptionProtection;
        bool repairMode = server.Config.RepairMode || server.Config.RegenerateCorruptChunks;
        string id = api.WorldManager.SaveGame?.SavegameIdentifier ?? "";
        string? program = null;
        string? refused;
        // The loading screen has a button to cancel. The game then waits until this is through.
        using (var stop = new CancellationTokenSource())
        using (new System.Threading.Timer(_ => StopIfEnding(server, stop), null, 100, 100))
        {
            refused = Converting.Begin(database, id, MF.Config.SmallWorlds, corruptionProtection, log, TellWhoCanChangeIt, SmallWorldTalk.WhyNotHere(GameVersion.ShortGameVersion, pastUs, IsUntestedMac(MF.Config), corruptionProtection, repairMode), Say, stop.Token);
        }
        // A normal world may have come out of it, but if it wasn't finished, the way to finish it is needed.
        if (refused != null) program = MakeWayIn(database.DatabaseFilename);
        if (refused != null && program != null) refused += $" ({program})";
        refused ??= TakeOver(database, GameVersion.ShortGameVersion, log, Tell, out small,
            (store, connection) => BackupsFor(MF.Config, store, Path.Combine(GamePaths.Backups, "MikeFix"), connection.BackupFailed, connection.BackupMade),
            world => RoomFor(MF.Config, world, Little),
            MakeWayIn, pastUs, IsUntestedMac(MF.Config), corruptionProtection, repairMode, Say);
        if (refused != null)
        {
            server.Stop("The world could not be opened: " + refused, EnumExitMode.HardExit, refused, EnumLogType.Fatal);
            return;
        }
        AddCommands(api, server, log, database.DatabaseFilename, id, small, pastUs);
        if (small == null) return;
        small.Trouble += (trouble, why) => OnTrouble(api, server, log, Tell, trouble, why);
        small.StartUpkeep();
        // What is loaded will be saved again, and would have to be packed again.
        if (AccessTools.Field(typeof(ServerMain), "loadedMapChunks")?.GetValue(server) is ConcurrentDictionary<long, ServerMapChunk> columns
            && AccessTools.Field(typeof(ServerMain), "loadedMapRegions")?.GetValue(server) is ConcurrentDictionary<long, ServerMapRegion> regions)
        {
            small.PackInBackground(MF.Config, column => columns.ContainsKey(server.WorldMap.MapChunkIndex2D(X(column), Z(column))), region => regions.ContainsKey(server.WorldMap.MapRegionIndex2D(X(region), Z(region))));
        }
        else log.Warning("This version of the game keeps what is loaded elsewhere. New land in the small world is not packed");

        static int X(long position) => (int)(position & 0x3FFFFF);
        static int Z(long position) => (int)(position >> 27 & 0x3FFFFF);

        string? MakeWayIn(string world) => WayIn.Make(Path.Combine(GamePaths.DataPath, "MikeFix"), world, why => log.Warning("{0}", why));

        // The loading screen of a singleplayer world only shows this kind, and the console of a server doesn't show it.
        void Say(string text) => log.Log(server.IsDedicatedServer ? EnumLogType.Notification : EnumLogType.StoryEvent, "{0}", text);

        // Nobody has joined yet. The first one who may do something about it is told.
        void TellWhoCanChangeIt(string text)
        {
            log.Notification("{0}", text);
            api.Event.PlayerNowPlaying += Say;
            void Say(IServerPlayer player)
            {
                if (!player.HasPrivilege(Privilege.controlserver)) return;
                api.Event.PlayerNowPlaying -= Say;
                player.SendMessage(GlobalConstants.GeneralChatGroup, "[MikeFix] " + text, EnumChatType.Notification);
            }
        }

        void Little(string text)
        {
            log.Warning("{0}", text);
            Tell(text, 0);
        }

        void Tell(string text, int afterMs)
        {
            api.Event.EnqueueMainThreadTask(() =>
            {
                if (afterMs == 0) Send();
                else api.Event.RegisterCallback(_ => Send(), afterMs);
            }, "mikefix-tell");
            void Send()
            {
                // The console has shown something else from the game by now.
                if (afterMs > 0) log.Error("{0}", text);
                api.BroadcastMessageToAllGroups("[MikeFix] " + text, EnumChatType.Notification);
            }
        }
    }

    static void StopIfEnding(ServerMain server, CancellationTokenSource stop)
    {
        try
        {
            if (server.exitState is { Exit: true }) stop.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    static void AddCommands(ICoreServerAPI api, ServerMain server, ILogger log, string world, string id, SmallWorldConnection? small, bool pastUs)
    {
        bool isSmall = small != null;
        if (!OldWorlds.NeedCommands(world, isSmall, MF.Config)) return;
        OldWorlds olds = null!;
        bool Ends() => olds.IsEnding || server.exitState is { Exit: true };
        olds = new OldWorlds(world, id, () => small?.CheckAll(Ends) ?? OldWorlds.CheckNormal(world, Ends));
        api.Event.ServerRunPhase(EnumServerRunPhase.Shutdown, olds.End);
        SmallWorldTalk Talk() => new(world, id, isSmall, GameVersion.ShortGameVersion, pastUs, MF.Config,
            corruptionProtection: server.Config.CorruptionProtection, repairMode: server.Config.RepairMode || server.Config.RegenerateCorruptChunks);
        var words = api.ChatCommands.Parsers;
        api.ChatCommands.Create("smallworld").WithDescription("Makes this world take less room on the disk, or a normal one again (MikeFix)").RequiresPrivilege(Privilege.controlserver)
            .HandleWith(_ => TextCommandResult.Success(Talk().State()))
            .BeginSubCommand("enable").WithDescription("Makes the world smaller at its next start").WithArgs(words.OptionalWord("confirm")).HandleWith(args => TextCommandResult.Success(Talk().Enable(args[0] as string))).EndSubCommand()
            .BeginSubCommand("disable").WithDescription("Makes it a normal world again at its next start").WithArgs(words.OptionalWord("confirm")).HandleWith(args => TextCommandResult.Success(Talk().Disable(args[0] as string))).EndSubCommand()
            .BeginSubCommand("cancel").WithDescription("The world stays as it is").HandleWith(_ => TextCommandResult.Success(Talk().Cancel())).EndSubCommand()
            .BeginSubCommand("cleanup").WithDescription("Deletes the old copies of this world that were kept").WithArgs(words.OptionalWord("confirm")).HandleWith(args => TextCommandResult.Success(olds.Cleanup(args[0] as string, text => Answer(args.Caller, text)))).EndSubCommand();

        // Whoever asked may have left, so the log has it in any case.
        void Answer(Caller caller, string text)
        {
            log.Notification("{0}", text);
            api.Event.EnqueueMainThreadTask(() =>
            {
                if (caller.Player is IServerPlayer { ConnectionState: EnumClientState.Playing } player) player.SendMessage(caller.FromChatGroupId, "[MikeFix] " + text, EnumChatType.CommandSuccess);
            }, "mikefix-cleanup");
        }
    }

    /// <summary>Null if the player has switched it off.</summary>
    public static DiskRoom? RoomFor(MikeFixConfig config, string world, Action<string> tell) =>
        config.SmallWorldWatchDisk ? new(world, () => SafeFiles.FreeSpace(Path.GetDirectoryName(world)!), tell) : null;

    /// <summary>Null if the player hasn't switched backups on.</summary>
    public static Backups? BackupsFor(MikeFixConfig config, WorldStore store, string standard, Action<string> warn, Action<string> note) =>
        config.SmallWorldBackups ? new Backups(store, BackupSettingsOf(config), standard, () => Environment.TickCount64, () => DateTime.Now, warn, note) : null;

    public static BackupSettings BackupSettingsOf(MikeFixConfig config) =>
        new(config.SmallWorldBackupEveryMinutes, config.SmallWorldBackupKeepNewest, config.SmallWorldBackupKeepDays, config.SmallWorldBackupFolder ?? "");

    static void OnTrouble(ICoreServerAPI api, ServerMain server, ILogger log, Action<string, int> tell, Trouble trouble, string why)
    {
        switch (trouble)
        {
            case Trouble.None:
                log.Notification("The world file can be written again, and everything is saved");
                break;
            case Trouble.Waiting:
                log.Warning("The world file can't be written right now. Saves wait in memory and are tried again: {0}", why);
                break;
            case Trouble.Lasting:
                log.Fatal("The world file can't be written for more than a minute, so the server stops: {0}", why);
                Stop("The world can't be saved: " + why, EnumExitMode.SoftExit);
                break;
            case Trouble.Full:
                log.Fatal("There is no more room for the world, so the server saves and stops: {0}", why);
                Stop("There is no more room for the world: " + why, EnumExitMode.SoftExit);
                break;
            case Trouble.Damaged:
                log.Fatal("The world file is damaged, so the server stops. Everything new is saved beside it: {0}", why);
                Stop("The world file is damaged: " + why, EnumExitMode.SoftExit);
                break;
            case Trouble.Stopped:
                log.Fatal("The world file is damaged. Nothing more is written to it, and the server stops: {0}", why);
                Stop("The world file is damaged: " + why, EnumExitMode.HardExit);
                break;
        }

        // Not from here: this can be any thread, and stopping waits for all of them.
        void Stop(string reason, EnumExitMode mode)
        {
            tell(reason, 0);
            api.Event.EnqueueMainThreadTask(() => server.Stop(reason, mode), "mikefix-stop");
        }
    }

    /// <summary>Until somebody has tried it there, the owner of a Mac has to say that they want to.</summary>
    public static bool IsUntestedMac(MikeFixConfig config, bool? isMac = null) => (isMac ?? OperatingSystem.IsMacOS()) && !config.SmallWorldsOnMac;

    /// <summary>
    /// Stratum, a changed server, can read chunks with connections of its own if its owner has switched that on. They find only locked tables in a small world.
    /// </summary>
    public static bool ReadsPastUs(object chunkThread) => AccessTools.Field(chunkThread.GetType(), "stratumReadPool")?.GetValue(chunkThread) != null;

    /// <param name="pastUs">If this server reads the file past the game's connection</param>
    /// <returns>Why a small world stays closed. Null if it is open, or if it isn't a small world</returns>
    public static string? TakeOver(GameDatabase database, string gameVersion, ILogger log, Action<string, int> tell, out SmallWorldConnection? small,
        System.Func<WorldStore, SmallWorldConnection, Backups?>? backups = null, System.Func<string, DiskRoom?>? room = null,
        System.Func<string, string?>? wayIn = null, bool pastUs = false, bool untestedMac = false, bool corruptionProtection = true, bool repairMode = false, Action<string>? say = null)
    {
        small = null;
        var place = AccessTools.Field(typeof(GameDatabase), "connection");
        if (place?.GetValue(database) is not SQLiteDbConnectionv2 theirs) return null;
        if (AccessTools.Field(typeof(SQLiteDbConnectionv2), "sqliteConn")?.GetValue(theirs) is not SqliteConnection connection) return null;
        string path = SafeFiles.Real(database.DatabaseFilename), name = Path.GetFileName(path);
        // The log beside the world may belong to another one and hide what the file itself is. So both are asked. The game deals with its own broken
        // worlds, and a small one is locked in any case.
        if (!Is(() => WorldCheck.IsSmallWithoutLog(path)) && !Is(() => WorldCheck.IsSmall(connection))) return null;

        // From here on, nothing of the game reaches the file.
        place.SetValue(database, new RefusedConnection("The small world isn't open"));
        string reason;
        string? program = wayIn?.Invoke(path);
        try
        {
            WorldCheck.NoFoldingOnClose(connection);
            theirs.Dispose();
            // It keeps statements that nobody closes. As long as it is there, the connection finds them all.
            GC.KeepAlive(theirs);
            if (!TestedVersions.Contains(gameVersion))
            {
                reason = $"{name} was made smaller by MikeFix, and this version of MikeFix has only been tested with Vintage Story {string.Join(", ", TestedVersions)}, not with {gameVersion}. "
                    + "Wait for an update of MikeFix, or go back to the version of the game you had before.";
            }
            else if (SafeFiles.WhyNotThisLink(database.DatabaseFilename) is { } link)
            {
                reason = $"{link}.";
            }
            else if (untestedMac)
            {
                reason = $"{name} was made smaller by MikeFix, and nobody has tested that on a Mac yet. Set \"SmallWorldsOnMac\" to true in mikefix.json to open it all the same, best a copy.";
            }
            else if (pastUs)
            {
                reason = $"This server reads chunks past MikeFix, and {name} was made smaller by MikeFix. Set \"Enabled\" to false below \"ChunkIo\" in stratum-performance.json, and start the server again.";
            }
            else if (!corruptionProtection)
            {
                reason = $"{name} was made smaller by MikeFix, and CorruptionProtection is switched off in serverconfig.json. Without it, the game turns off the log before MikeFix loads, which can lose saves after a crash. Set \"CorruptionProtection\" to true in serverconfig.json, and start again.";
            }
            else if (database.ReadOnly)
            {
                reason = $"{name} was made smaller by MikeFix, which can't open it for reading only. Start the server without --readonly, best with a copy.";
            }
            else if (repairMode)
            {
                reason = $"{name} was made smaller by MikeFix, and repair mode (or RegenerateCorruptChunks) is switched on. That can replace damaged land with empty chunks instead of stopping. Switch it off to open {name}, or use the program outside to check it.";
            }
            else
            {
                say?.Invoke("Checking the small world...");
                var time = System.Diagnostics.Stopwatch.StartNew();
                var store = WorldStore.Open(path);
                try { small = new SmallWorldConnection(store, log, tell, connection => backups?.Invoke(store, connection), room?.Invoke(path)); }
                catch
                {
                    store.Dispose();
                    throw;
                }
                place.SetValue(database, small);
                if (MF.Config.SmallWorldReadableByMods) small.LetOthersRead();
                log.Notification("Small world opened: all of it is sound, checked in {0} ms", time.ElapsedMilliseconds);
                return null;
            }
        }
        catch (WorldRefusedException e)
        {
            foreach (var problem in e.Result.Problems) log.Error("The world file: {0}", problem);
            reason = Explain(name, e.Result);
        }
        catch (Exception e)
        {
            log.Error("The world file: {0}", e);
            reason = $"{name} could not be opened: {e.Message}.";
        }
        reason += " Nothing was changed.";
        if (program != null) reason += $" To look at the world, put a backup in its place or turn it into a normal one, close the game and start {program}";
        place.SetValue(database, new RefusedConnection(reason));
        return reason;
    }

    static bool Is(Func<bool> question)
    {
        try { return question(); }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    internal static string Explain(string name, Result result)
    {
        string first = result.Verdict is Verdict.UnknownFormat or Verdict.Unavailable ? result.Problems.FirstOrDefault() ?? "" : InWords(result.Problems);
        return result.Verdict switch
        {
            Verdict.UnknownFormat => $"{first}.",
            Verdict.Unavailable => $"{name} can't be used right now: {first}. Close other programs that use it, and look at the disk and at who may write to the file.",
            Verdict.BadLog => $"{name} is sound by itself, but {name}-wal beside it doesn't fit ({first}). Make a copy of both files before you try anything. If you put an older copy of the world back, "
                + $"{name}-wal is from the newer one: move it somewhere else and keep it. If you didn't, it holds what was saved last and is damaged.",
            Verdict.DamagedLog => $"{name}-wal belongs to {name} and holds what was saved last, but it is damaged in the middle. Make a copy of both files before you try anything, and leave them beside each other.",
            _ => $"{name} is damaged: {first}. The log names every place. Make a copy of the world and the files beside it before you try anything."
        };
    }

    /// <summary>What is wrong, without the names of tables and numbers that say nothing to a player. Those are in the log.</summary>
    public static string InWords(IReadOnlyList<string> problems)
    {
        string[] land = ["mf_chunk ", "mf_mapchunk ", "mf_mapregion ", "mf_list ", "mf_column ", "mf_region "];
        int pieces = problems.Count(problem => land.Any(table => problem.StartsWith(table, StringComparison.Ordinal)));
        var others = problems.Where(problem => !land.Any(table => problem.StartsWith(table, StringComparison.Ordinal)))
            .Select(problem => problem.Contains("mf_", StringComparison.Ordinal) ? "its own notes are damaged" : problem).Distinct().ToList();
        string first = others.Count == 0 ? "" : others[0] + (others.Count > 1 ? $", and {others.Count - 1} more" : "");
        if (pieces == 0) return first;
        string words = pieces == 1 ? "1 piece of the world is damaged" : $"{pieces} pieces of the world are damaged";
        return first == "" ? words : $"{words}, and also: {first}";
    }
}
