using System;
using System.IO;
using System.Threading;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Outside;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.Common.Database;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Does what a player has asked for in the last session, before the game reads any land: makes a small world of this one, or a normal one again. The new file is
/// made beside the world, which is only read, and <see cref="Exchange"/> puts it in place. If anything goes wrong, the world opens as it was.
/// </summary>
internal static class Converting
{
    /// <param name="id">Of the savegame that is open</param>
    /// <param name="allowed">If small worlds are switched on. Turning one back is always allowed</param>
    /// <param name="tell">For the players</param>
    /// <param name="whyNotSmall">Why a small world couldn't be opened here, if that is so</param>
    /// <param name="say">For whoever waits for it: how far it is</param>
    /// <param name="stop">If they don't want to wait any more</param>
    /// <returns>Why the world can't be opened now. Null if it is open, whether anything was done or not</returns>
    public static string? Begin(GameDatabase database, string id, bool allowed, bool corruptionProtection, ILogger log, Action<string> tell, string? whyNotSmall = null,
        Action<string>? say = null, CancellationToken stop = default)
    {
        string path = SafeFiles.Real(database.DatabaseFilename), name = Path.GetFileName(path);
        if (!Wish.Exists(path)) return null;
        if (Wish.Read(path, out bool begun) is not { } wish || wish.id != id)
        {
            Remove(path, log);
            return null;
        }
        // It waits until small worlds are switched on again, or somebody takes it back.
        if (wish.aim == Aim.Small && !allowed) return null;
        var place = AccessTools.Field(typeof(GameDatabase), "conn");
        if (place?.GetValue(database) is not SQLiteDbConnectionv2 theirs || AccessTools.Field(typeof(SQLiteDbConnectionv2), "sqliteConn")?.GetValue(theirs) is not SqliteConnection connection)
        {
            Remove(path, log);
            return null;
        }
        bool isSmall = WorldCheck.IsSmall(connection);
        if (isSmall == (wish.aim == Aim.Small))
        {
            Remove(path, log);
            return null;
        }
        string aim = wish.aim == Aim.Small ? "smaller" : "a normal one again";
        if (wish.aim == Aim.Small && whyNotSmall != null)
        {
            Remove(path, log);
            tell($"The world was not made smaller, and is as it was: {whyNotSmall}");
            return null;
        }

        // Before anything else: whatever ends the program from here on, the next start doesn't try it again.
        try { Wish.Write(path, wish.aim, id, begun: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            tell($"The world was not made {aim}, because nothing can be written beside it: {e.Message}");
            return null;
        }
        // Nothing of the game reaches the file while it is exchanged. The log of a small world is folded by nobody but the store.
        place.SetValue(database, new RefusedConnection("The world is being changed"));
        if (isSmall) WorldCheck.NoFoldingOnClose(connection);
        theirs.Dispose();
        string? text;
        try
        {
            text = begun ? CutOff(path, aim) : Change(path, wish.aim, log, say, stop);
        }
        catch (OperationCanceledException)
        {
            // Nobody is there to be told now. The wish stays as begun, so the next start does it.
            log.Notification("The world was not made {0}, because the game is ending. It is as it was", aim);
            text = null;
        }
        catch (Exception e)
        {
            log.Error("The world was not made {0}: {1}", aim, e);
            text = $"The world was not made {aim}, and is as it was: {e.Message}";
        }
        if (text != null)
        {
            Remove(path, log);
            tell(text);
        }
        // What is there now can't be opened by the game, and somebody has to look at it. A normal start would call the world corrupted.
        if (File.Exists(path + Exchange.Note)) return $"{text}. This isn't finished: please read {Path.GetFileName(Exchange.NoteOf(path))} beside the world";
        try
        {
            string? error = null;
            if (!database.OpenConnection(path, 2, out error, requireWriteAccess: true, corruptionProtection, doIntegrityCheck: false)) return $"{name} could not be opened again: {error}";
            database.UpgradeToWriteAccess();
            return null;
        }
        catch (Exception e)
        {
            log.Error("The world file: {0}", e);
            return $"{name} could not be opened again: {e.Message}";
        }
    }

    /// <summary>The last start was ended in the middle. The new file is no use any more, and may take a lot of room.</summary>
    static string CutOff(string path, string aim)
    {
        Exchange.Continue(path);
        return $"The world was to be made {aim} at the last start, but the game was ended in the middle. Nothing is lost. If you still want it, use the command again";
    }

    static string Change(string path, Aim aim, ILogger log, Action<string>? say, CancellationToken stop)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        string name = Path.GetFileName(path);
        using var alone = Exchange.Alone(path);
        // Something the program for outside had begun. A world that was put in place only now isn't the one the player saw.
        if (Exchange.Continue(path, alone: true) != Exchange.Outcome.Nothing) throw new IOException("Something else was cut off before, and is finished now. Look at the world, and use the command again if you still want this");
        long before = Report.Size(path) + Report.Size(path + "-wal");
        log.Notification("{0} is being made {1}. This can take minutes. The world itself isn't touched until the new file is complete", name, aim == Aim.Small ? "smaller" : "a normal world");
        say?.Invoke($"The world is being made {(aim == Aim.Small ? "smaller" : "a normal one again")}. This can take minutes. If you cancel it, the world stays as it is");
        try
        {
            var made = Exchange.StateOf(path);
            int records = aim == Aim.Small ? Ways.ToSmall(path, say, stop) : Ways.ToNormal(path, note: say, stop: stop);
            stop.ThrowIfCancellationRequested();
            long after = Report.Size(path + Exchange.New);
            string old = Exchange.Put(path, aim == Aim.Small ? "before-mikefix" : "small", made: made, alone: true);
            log.Notification("Done in {0} s: {1} records, all compared", time.ElapsedMilliseconds / 1000, records);
            string is_ = aim == Aim.Small ? $"The world is small now: {Report.Readable(after)} instead of {Report.Readable(before)}" : $"The world is a normal one again, and opens without MikeFix: {Report.Readable(after)}";
            return $"{is_}. The old one is kept as {Path.GetFileName(old)}, beside it. Delete it when you are sure that all is well";
        }
        finally
        {
            // If anything is still there, it wasn't used.
            try
            {
                if (!File.Exists(path + Exchange.Note)) Exchange.RemovePrepared(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static void Remove(string path, ILogger log)
    {
        try { Wish.Remove(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warning("{0} can't be deleted: {1}", path + Wish.Name, e.Message); }
    }
}
