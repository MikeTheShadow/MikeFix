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
        string file = database.DatabaseFilename, path = SafeFiles.Real(file), name = Path.GetFileName(path);
        // The last exchange of files was cut off, by the wish or by the program for outside. Nobody may play before that is finished.
        if (!File.Exists(path + Exchange.Note) && !Wish.Exists(path)) return null;
        var seen = Look(path);
        var (cutOff, _, wish, begun, _, _) = seen;
        if (!cutOff && wish == null && seen.WhyNotRead is { } unread)
        {
            tell($"{name}{Wish.Name} beside the world can't be read right now: {unread}. The world is as it was. If it was to be changed, that is tried again at the next start");
            return null;
        }
        if (!cutOff && (wish == null || wish.Value.id != id))
        {
            RemoveAlone(path, seen, log);
            return null;
        }
        if (database.ReadOnly) return cutOff || begun ? $"{name} is not finished, and this server was started with --readonly. Start it once without that" : null;
        // It waits until small worlds are switched on again, or somebody takes it back.
        if (!cutOff && !begun && wish!.Value.aim == Aim.Small && !allowed) return null;
        string aim = wish?.aim == Aim.Normal ? "a normal one again" : "smaller";
        var place = AccessTools.Field(typeof(GameDatabase), "connection");
        string? not = SafeFiles.WhyNotThisLink(file);
        if (place?.GetValue(database) is not SQLiteDbConnectionv2 theirs || AccessTools.Field(typeof(SQLiteDbConnectionv2), "sqliteConn")?.GetValue(theirs) is not SqliteConnection connection)
        {
            not ??= "this version of the game keeps its world file elsewhere";
            (theirs, connection) = (null!, null!);
        }
        if (not != null)
        {
            if (cutOff) return $"{name} is not finished, and can't be finished from here: {not}. Please read {Path.GetFileName(Exchange.NoteOf(path))} beside the world";
            RemoveAlone(path, seen, log);
            tell($"The world was not made {aim}, and is as it was: {not}");
            return null;
        }
        bool isSmall = WorldCheck.IsSmall(connection);
        if (!cutOff && isSmall == (wish!.Value.aim == Aim.Small))
        {
            RemoveAlone(path, seen, log);
            // The last start got as far as that, or the program for outside has finished it.
            if (begun) tell($"The world is {(isSmall ? "small" : "a normal one")} now. The old one is still beside it, if nobody has deleted it. /smallworld names it");
            return null;
        }
        if (!cutOff && !begun && wish!.Value.aim == Aim.Small && whyNotSmall != null)
        {
            RemoveAlone(path, seen, log);
            tell($"The world was not made smaller, and is as it was: {whyNotSmall}");
            return null;
        }

        string? text, again = null;
        IDisposable alone;
        try { alone = Exchange.Alone(path); }
        // Somebody else is at it, maybe with this very wish. What is there now is about to be replaced.
        catch (IOException e) when (e.InnerException is not UnauthorizedAccessException) { return $"{e.Message}. Try again when that is over."; }
        catch (IOException e)
        {
            if (cutOff) return $"{name} is not finished: {e.Message}. Please read {Path.GetFileName(Exchange.NoteOf(path))} beside the world";
            tell($"The world was not made {aim}, because nothing can be written beside it: {e.Message}");
            return null;
        }
        using (alone)
        {
            // Whoever held the lock a moment ago. What was found out before it doesn't count any more.
            if (Look(path) != seen || !cutOff && seen.IsSmall != isSmall) return $"Another program was just at {name}. Please open the world again.";
            // Before anything else: whatever ends the program from here on, the next start doesn't try it again.
            try
            {
                if (!cutOff) Wish.Write(path, wish!.Value.aim, id, begun: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                tell($"The world was not made {aim}, because nothing can be written beside it: {e.Message}");
                return null;
            }
            // Nothing of the game reaches the file while it is exchanged. Also never fold a normal world's log on close: a cut-off exchange compares its checksums.
            place.SetValue(database, new RefusedConnection("The world is being changed"));
            WorldCheck.NoFoldingOnClose(connection);
            theirs.Dispose();
            // It keeps statements that nobody closes. As long as it is there, the connection finds them all.
            GC.KeepAlive(theirs);
            try
            {
                if (cutOff) text = Finish(path, ref again);
                else if (begun) text = CutOff(path, aim);
                else text = Change(path, wish!.Value.aim, log, say, stop);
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
                text = File.Exists(path + Exchange.Note) ? $"The world was not made {aim}: {e.Message}" : $"The world was not made {aim}, and is as it was: {e.Message}";
            }
        }
        if (text != null)
        {
            Remove(path, log);
            tell(text);
        }
        // What is there now can't be opened by the game, and somebody has to look at it. A normal start would call the world corrupted.
        if (File.Exists(path + Exchange.Note)) return $"{text}. This isn't finished: please read {Path.GetFileName(Exchange.NoteOf(path))} beside the world";
        if (again != null) return again;
        try
        {
            string? error = null;
            // With the name it had, also if that is a link. Never open a small world with journal_mode=Off: that would fold a damaged log before TakeOver checks it.
            bool keepLog = corruptionProtection || IsSmallWithoutLog(path);
            bool opened = database.OpenConnection(file, 2, out error, requireWriteAccess: true, keepLog, doIntegrityCheck: false);
            // Before anything else can go wrong: whoever closes it now, the log of a small world is folded by nobody but the store.
            if (place.GetValue(database) is SQLiteDbConnectionv2 its && AccessTools.Field(typeof(SQLiteDbConnectionv2), "sqliteConn")?.GetValue(its) is SqliteConnection { State: System.Data.ConnectionState.Open } anew
                && IsSmallOrUnknown(anew)) WorldCheck.NoFoldingOnClose(anew);
            if (!opened) return $"{name} could not be opened again: {error}";
            return null;
        }
        catch (Exception e)
        {
            log.Error("The world file: {0}", e);
            return $"{name} could not be opened again: {e.Message}";
        }
    }

    static bool IsSmallOrUnknown(SqliteConnection connection)
    {
        try { return WorldCheck.IsSmall(connection); }
        catch (SqliteException) { return true; }
    }

    static bool IsSmallWithoutLog(string path)
    {
        try { return WorldCheck.IsSmallWithoutLog(path); }
        catch (SqliteException) { return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>All that decides what is done with a world. Two looks are equal if nobody was at it in between.</summary>
    /// <param name="Wished">If there is a wish at all, also one that nobody can read</param>
    /// <param name="WhyNotRead">Why the wish can't be read right now, if that is so</param>
    /// <param name="IsSmall">What the file by itself is. Null if that can't be told, as in the middle of an exchange</param>
    internal readonly record struct Seen(bool CutOff, bool Wished, (Aim aim, string id)? Wish, bool Begun, bool? IsSmall, string? WhyNotRead);

    internal static Seen Look(string path)
    {
        bool cutOff = File.Exists(path + Exchange.Note), wished = Wish.Exists(path);
        var wish = Wish.Read(path, out bool begun, out string? why);
        bool? isSmall = null;
        try
        {
            if (!cutOff) isSmall = WorldCheck.IsSmallWithoutLog(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { }
        return new(cutOff, wished, wish, begun, isSmall, why);
    }

    /// <summary>The last start was ended in the middle, before the world itself was touched. The new file is no use any more, and may take a lot of room.</summary>
    static string CutOff(string path, string aim)
    {
        Exchange.Continue(path, alone: true);
        return $"The world was to be made {aim} at the last start, but the game was ended in the middle. Nothing is lost. If you still want it, use the command again";
    }

    /// <summary>The last start, or the program for outside, was ended while the new world was put in place of the old one.</summary>
    /// <param name="again">Why the world has to be opened anew, if that is so</param>
    /// <param name="stateOf">For tests</param>
    internal static string Finish(string path, ref string? again, System.Func<string, Exchange.State>? stateOf = null)
    {
        stateOf ??= Exchange.StateOf;
        var before = stateOf(path);
        // The game has already read something from the file that was there, or from the world without its log, and would save it into this one. That counts until the opposite is known.
        again = "Another world was being put in this place, and the game was ended in the middle. That is finished now, and nothing is lost. Please open the world again.";
        var outcome = Exchange.Continue(path, out string? kept, alone: true);
        if (stateOf(path) == before) again = null;
        string old = kept == null ? "" : $" The old one is kept as {Path.GetFileName(kept)}, beside it";
        return outcome switch
        {
            Exchange.Outcome.Done => $"What was cut off the last time is finished now: the new world is in place.{old}",
            Exchange.Outcome.Stayed => $"Another world was to be put in this place, and that was cut off. The world that you have played in since then stays.{old}",
            _ => $"Another world was to be put in this place, and that was cut off. The world is as it was.{old}"
        };
    }

    static string Change(string path, Aim aim, ILogger log, Action<string>? say, CancellationToken stop)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        string name = Path.GetFileName(path);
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
            return $"{is_}. The old one is kept as {Path.GetFileName(old)}, beside it. When you are sure that all is well, /smallworld cleanup deletes it";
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

    /// <summary>Before the lock is held. If somebody else has it, or has changed the wish since, it isn't ours any more.</summary>
    static void RemoveAlone(string path, Seen seen, ILogger log)
    {
        try
        {
            using var alone = Exchange.Alone(path);
            if (Look(path) == seen) Remove(path, log);
        }
        catch (IOException e) { log.Notification("{0} stays for now: {1}", path + Wish.Name, e.Message); }
    }

    static void Remove(string path, ILogger log)
    {
        try { Wish.Remove(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warning("{0} can't be deleted: {1}", path + Wish.Name, e.Message); }
    }
}
