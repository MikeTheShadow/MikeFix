using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Puts another world in the place of one, in steps that can be continued after a power cut. The old world and its log stay under another name.
///
/// Two files, the world and its log, can't be exchanged in one step. The new world together with the old log would be ruined, and with no world at all
/// a server would make an empty one. So for a moment a stub takes the place, which is no world: the game can't open it, and leaves it alone.
///
///  1. a note says what is going to happen
///  2. the old world gets a second name, which takes no room, and its log is copied. Where a file can't have two names, the world is copied as well
///  3. the note says that this is complete, with the checksums of both
///  4. the stub takes the place of the world
///  5. the old log goes
///  6. the note says that only the last step is missing
///  7. the new world takes the place of the stub
///  8. what was set aside gets its lasting name, and the note goes
///
/// Until step 4, the world is in its place and is as much the player's as before: whatever is done with it then also happens to its second name, which counts for
/// nothing. From step 4 on, nobody can reach it any more, and not one byte of it is changed.
///
/// After a cut, only checksums and the note decide what is what. A world that isn't exactly the old one any more was used in the meantime. Then it stays if it
/// is sound, and otherwise it is kept under another name.
/// </summary>
internal static class Exchange
{
    /// <summary>What the complete, checked file has to be called: the name of the world with this behind it.</summary>
    public const string New = ".mikefix-new";
    public const string Note = ".mikefix-exchange";
    /// <summary>For copies that are needed while a new file is made.</summary>
    public const string Work = ".mikefix-work";
    const string Old = ".mikefix-old", StubName = ".mikefix-stub", LockName = ".mikefix-lock", Gone = ".mikefix-gone", Log = "-wal", Index = "-shm", Journal = "-journal";
    const string Title = "MikeFix exchange 1", None = "-";

    /// <summary>For the player: the game only says that a stub is "possibly corrupted", and loads no mod that could say more.</summary>
    public static string NoteOf(string world) => (world.EndsWith(".vcdbs", StringComparison.OrdinalIgnoreCase) ? world[..^".vcdbs".Length] : world) + " - NOT FINISHED, please read.txt";

    static readonly byte[] stub = Encoding.ASCII.GetBytes("MikeFix is putting another world in this place.".PadRight(64, '\n'));

    public enum Outcome
    {
        /// <summary>There was nothing to continue.</summary>
        Nothing,
        /// <summary>The world wasn't exchanged, and stays as it is.</summary>
        Cleared,
        /// <summary>The new world is in place.</summary>
        Done,
        /// <summary>The new file was lost or damaged, so the old world is back.</summary>
        PutBack,
        /// <summary>The world was changed after the exchange was cut off, and stays as it is now.</summary>
        Stayed
    }

    enum Phase
    {
        /// <summary>The old world is being set aside. It is untouched, and in its place.</summary>
        Begun,
        /// <summary>That is complete.</summary>
        Ready,
        /// <summary>Only the stub is there, without a log. If the new file is gone, it has taken the place.</summary>
        Replacing,
        /// <summary>The new file can't be used.</summary>
        PuttingBack,
        /// <summary>The old world is back as a whole. What is left beside it is of no use.</summary>
        Back,
        /// <summary>The world was used in the meantime, and stays.</summary>
        Staying
    }

    /// <param name="Sum">Of the new file</param>
    /// <param name="Name">What is put behind the name of the old world in the end</param>
    /// <param name="World">The old world. Not known in the first phase</param>
    sealed record Plan(Phase Phase, string Sum, string Name, State World);

    /// <summary>Checksums of a world and its log. An empty log says nothing, and is the same as none.</summary>
    public sealed record State(string World, string Log);

    /// <param name="world">The world. The new one lies beside it, with <see cref="New"/> behind its name</param>
    /// <param name="oldName">What is put behind the name of the old world. A number follows</param>
    /// <param name="before">Called before each step that changes a file</param>
    /// <param name="made">How the world was when the new file was made from it. If it isn't like that any more, someone has played meanwhile</param>
    /// <param name="alone">If the caller holds <see cref="Alone"/> already</param>
    /// <returns>The lasting name of the old world</returns>
    public static string Put(string world, string oldName, Action? before = null, State? made = null, bool alone = false)
    {
        world = SafeFiles.Real(world);
        using var own = alone ? null : Alone(world);
        if (File.Exists(world + Note)) throw new IOException("Another world was being put in this place, and that isn't finished yet");
        if (!File.Exists(world + New)) throw new IOException($"{world + New} is missing");
        if (Size(world + New + Log) > 0) throw new IOException($"{world + New} has a log beside it");
        if (Size(world + Journal) > 0) throw JournalError(world);
        if (File.Exists(world + Old) || File.Exists(world + Old + Log)) throw new IOException($"{world + Old} is there already, and nobody knows what it is. Give it another name");

        // From here on until the new world is in place, nobody else can open the old one.
        using var held = Held.Take(world);
        var plan = new Plan(Phase.Begun, Sum(world + New), Free(world, oldName), new(None, None));
        try
        {
            Write(world, plan, before);
            var state = SetAside(world, held, before);
            if (made != null && state != made) throw new IOException($"{Path.GetFileName(world)} has changed in the meantime. Start again");
            plan = plan with { Phase = Phase.Ready, World = state };
            Write(world, plan, before);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The world itself hasn't been touched. Windows doesn't let a name of an open file be deleted, not even its second one.
            held?.Dispose();
            Try(() => ClearUp(world, null));
            throw;
        }
        try
        {
            return Forward(world, plan, held, before) ?? Lasting(world, plan);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            held?.Dispose();
            Try(() =>
            {
                // Without the new file, it may be in place already, and can be the same as the old one.
                if (File.Exists(world + New) && IsWorld(world) && StateOf(world) == plan.World) PutBack(world, plan, null, out _);
            });
            throw;
        }
    }

    static void Try(Action work)
    {
        try { work(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Finishes what was cut off.</summary>
    public static Outcome Continue(string world, Action? before = null, bool alone = false) => Continue(world, out _, before, alone);

    /// <param name="kept">Where the old world is now, if there was one and it isn't in its place</param>
    public static Outcome Continue(string world, out string? kept, Action? before = null, bool alone = false)
    {
        kept = null;
        world = SafeFiles.Real(world);
        using var own = alone ? null : Alone(world);
        if (!File.Exists(world + Note))
        {
            RemovePrepared(world);
            return Outcome.Nothing;
        }
        var plan = Read(world);
        if (plan.Phase is Phase.Begun or Phase.Back)
        {
            ClearUp(world, before);
            return plan.Phase == Phase.Back ? Outcome.PutBack : Outcome.Cleared;
        }
        // It may belong to what is there now. The stub has none.
        if (IsWorld(world) && Size(world + Journal) > 0) throw JournalError(world);
        if (plan.Phase == Phase.PuttingBack) return PutBack(world, plan, before, out kept);
        if (plan.Phase == Phase.Replacing && !File.Exists(world + New) && IsWorld(world))
        {
            kept = Finish(world, plan, before);
            return Outcome.Done;
        }
        var seen = StateOf(world);
        bool changed = IsWorld(world) && seen != plan.World;
        // Then it was never out of its place, and what was changed is the old world itself.
        bool itself = changed && SafeFiles.IsSameFile(world, world + Old);
        bool lost = changed && LogIsLost(world, seen, plan.World);
        if (plan.Phase == Phase.Staying || changed && !lost && StaysThere(world, itself, before))
        {
            kept = Stay(world, plan, before);
            return Outcome.Stayed;
        }
        if (itself && !lost)
        {
            // Of no use, but it is all there is of the old world, and the log beside it is the one that belongs to it now.
            KeepLog(world, seen, plan.World, before);
            before?.Invoke();
            if (seen.Log == None) SafeFiles.Delete(world + Old + Log);
            else SafeFiles.Copy(world + Log, world + Old + Log);
            plan = plan with { World = seen };
            Write(world, plan, before);
            changed = false;
        }
        if (!File.Exists(world + New) || Sum(world + New) != plan.Sum) return PutBack(world, plan, before, out kept, lost ? null : seen);
        using var held = IsWorld(world) ? Held.Take(world) : null;
        if (held != null && held.State(world) != seen) throw new InUseException(world);
        if (held != null && !changed) SetAside(world, held, before);
        // Its log stays as it was copied.
        if (held != null && lost) SetAside(world, held, seen.World, before);
        // What is there instead of the old world has just been copied together with its log. Beside the stub, only the old log has been copied.
        kept = Forward(world, changed && !lost ? plan with { World = seen } : plan, held, before, seen);
        return Outcome.Done;
    }

    /// <summary>What is in the place of the world stays there. If the old one is another file, it gets its lasting name.</summary>
    static string? Stay(string world, Plan plan, Action? before)
    {
        // So that this is what goes on if it is cut off, and nobody looks at half of the copies.
        if (plan.Phase != Phase.Staying) Write(world, plan with { Phase = Phase.Staying }, before);
        before?.Invoke();
        SafeFiles.Delete(world + New);
        if (SafeFiles.IsSameFile(world, world + Old))
        {
            // The world has its own log. Its second name goes last: without it, the copy of the log would look like something to keep.
            KeepLog(world, StateOf(world), plan.World, before);
            before?.Invoke();
            SafeFiles.Delete(world + Old + Log);
            before?.Invoke();
            SafeFiles.Delete(world + Old);
        }
        return Finish(world, plan, before);
    }

    /// <summary>
    /// For a world that isn't the old one: SQLite has written the old log into it or into the stub, someone has played, or somebody has put something there.
    /// If it can be used, it stays. If not, it isn't for the program to judge what it is, and it is copied.
    /// </summary>
    /// <param name="itself">It has a second name already, and needs no copy</param>
    static bool StaysThere(string world, bool itself, Action? before)
    {
        if (InUse(world)) throw new InUseException(world);
        if (CanBeUsed(world)) return true;
        if (itself) return false;
        string name = world + Free(world, "unknown");
        before?.Invoke();
        if (Size(world + Log) > 0) SafeFiles.Copy(world + Log, name + Log);
        before?.Invoke();
        SafeFiles.Copy(world, name);
        return false;
    }

    /// <summary>
    /// The world itself is as it was, but its log is gone, or damaged so that nothing is in it that the copy doesn't have: a program has taken it, or the disk has lost something. That is not how a world looks
    /// that was played in, and the copy holds the last saves. It wouldn't do to ask if the world can be opened: SQLite leaves out what is damaged without a word, and opens it as it was before.
    /// </summary>
    /// <param name="known">The world and the copied log</param>
    static bool LogIsLost(string world, State now, State known) => CopyFits(world, now, known) && (now.Log == None || !Compare(world).HasMore);

    /// <summary>If someone has played on after damage in the log, that counts. But then the copy has saves that nothing else has, so it isn't deleted with the rest.</summary>
    static void KeepLog(string world, State now, State known, Action? before)
    {
        if (!CopyFits(world, now, known) || now.Log != None && Compare(world).HasAll) return;
        before?.Invoke();
        SafeFiles.Replace(world + Old + Log, world + Free(world, "unknown") + Log);
        SafeFiles.FlushFolderOf(world);
    }

    /// <summary>The copied log is there and belongs to this world, which has another one now.</summary>
    static bool CopyFits(string world, State now, State known) =>
        known.Log != None && now.World == known.World && now.Log != known.Log && SumOrNone(world + Old + Log) == known.Log;

    /// <summary>If the log of the world has complete saves that the copy lacks, and if it has all that the copy has.</summary>
    static (bool HasMore, bool HasAll) Compare(string world)
    {
        int pageSize = PageSize(world);
        long end = WorldLog.SoundPart(world, pageSize).End, endOfCopy = WorldLog.SoundPart(world + Old, pageSize).End;
        // A damaged header alone adds nothing. But SQLite doesn't look at anything behind it.
        return (end > 0 && !AreAlike(world, WorldLog.HeaderBytes, end), AreAlike(world, 0, endOfCopy));
    }

    /// <summary>If the log and its copy are the same from here to there, and both go that far.</summary>
    static bool AreAlike(string world, long from, long to)
    {
        using var copy = SafeFiles.Reading(world + Old + Log);
        using var log = SafeFiles.Reading(world + Log);
        if (Math.Min(copy.Length, log.Length) < to) return false;
        copy.Position = log.Position = from;
        byte[] ours = new byte[1 << 16], theirs = new byte[1 << 16];
        while (from < to)
        {
            int length = (int)Math.Min(ours.Length, to - from);
            copy.ReadExactly(ours, 0, length);
            log.ReadExactly(theirs, 0, length);
            if (!ours.AsSpan(0, length).SequenceEqual(theirs.AsSpan(0, length))) return false;
            from += length;
        }
        return true;
    }

    /// <summary>Not for a world that is held, see <see cref="Held"/>.</summary>
    static int PageSize(string world)
    {
        using var file = SafeFiles.Reading(world);
        var header = new byte[18];
        // SQLite writes the largest, 65536, as 1.
        return file.ReadAtLeast(header, header.Length, false) < header.Length ? 4096 : (header[16] << 8 | header[17]) is var size && size == 1 ? 65536 : size;
    }

    static bool CanBeUsed(string world)
    {
        var result = WorldCheck.Check(world);
        if (result.Verdict == Verdict.Unavailable) throw new IOException($"{world} can't be read right now: {result.Problems[0]}");
        if (result.Verdict != Verdict.UnknownFormat) return result.Verdict == Verdict.Sound;
        try
        {
            // A normal world, or a small one of a later version.
            using var connection = WorldCheck.Open(world, SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = "select count(*) from sqlite_master where name in ('gamedata', 'playerdata')";
            if (Convert.ToInt64(command.ExecuteScalar()) != 2) return false;
            command.CommandText = "pragma integrity_check(1)";
            return command.ExecuteScalar() is "ok";
        }
        catch (SqliteException e) when (WorldCheck.IsDamage(e))
        {
            return false;
        }
        catch (SqliteException e)
        {
            throw new IOException($"{world} can't be read right now: {e.Message}", e);
        }
    }

    /// <summary>From the complete copies on. Every step can be there already.</summary>
    /// <param name="held">The world, if it is still there</param>
    /// <param name="now">How the world is, if not as in the plan</param>
    static string? Forward(string world, Plan plan, Held? held, Action? before, State? now = null)
    {
        PutStub(world, held, now ?? plan.World, before);
        RemoveLog(world, plan.World.Log, before);
        Write(world, plan with { Phase = Phase.Replacing }, before);
        before?.Invoke();
        SafeFiles.Replace(world + New, world);
        // Whoever has opened the old file in the last moment was locked out until now, and nobody can open it any more.
        held?.Dispose();
        return Finish(world, plan, before);
    }

    /// <param name="held">The world, if it is there</param>
    /// <param name="known">What has been copied</param>
    static void PutStub(string world, Held? held, State known, Action? before)
    {
        if (File.Exists(world) && IsStub(world))
        {
            // SQLite opens the log beside it, even if the world is only a stub. On Windows, it couldn't be moved then.
            if (OperatingSystem.IsWindows()) held?.Dispose();
            return;
        }
        before?.Invoke();
        // Useful, but no reason to stop.
        Try(() => File.WriteAllText(NoteOf(world), $"""
            MikeFix was putting another world in the place of "{Path.GetFileName(world)}", and was stopped in the middle.

            Nothing is lost. The world is in the files beside this one, so don't delete, move or rename any of them.
            Until this is finished, the game says that the world is corrupted. Don't let the game repair it.

            To finish it, start this, and choose the world:
              {WayIn.HowToStart ?? "the program of MikeFix, in the folder MikeFix of the game's data folder"}

            This text goes away by itself when it is done.
            """));
        before?.Invoke();
        using (var file = new FileStream(world + StubName, FileMode.Create, FileAccess.Write, FileShare.None, 0))
        {
            file.Write(stub);
            SafeFiles.Flush(file);
        }
        before?.Invoke();
        if (held == null && IsWorld(world) && StateOf(world) != known) throw new InUseException(world);
        if (!OperatingSystem.IsWindows())
        {
            SafeFiles.Replace(world + StubName, world);
            return;
        }
        // Windows doesn't let an open file be replaced, whoever has it open. If something else has it open now, that may be the game, which saves and closes
        // it again. So before each further try it has to be the same as before.
        held?.Dispose();
        for (int tries = 0; !SafeFiles.ReplaceOnce(world + StubName, world); tries++)
        {
            if (tries == 50) throw new InUseException(world);
            System.Threading.Thread.Sleep(200);
            if (IsWorld(world) && StateOf(world) != known) throw new InUseException(world);
        }
    }

    /// <param name="known">The log that has been copied. Any other one is kept</param>
    static void RemoveLog(string world, string known, Action? before)
    {
        foreach (var part in new[] { Log, Journal })
        {
            if (!File.Exists(world + part)) continue;
            bool keep = Size(world + part) > 0 && (part == Journal || Sum(world + part) != known);
            before?.Invoke();
            // First another name: a file that is deleted while a virus scanner reads it can keep its name on Windows, and be back after a power cut.
            SafeFiles.Replace(world + part, world + (keep ? Free(world, "unknown") + part : Gone));
        }
        SafeFiles.Delete(world + Gone);
        SafeFiles.Delete(world + Index);
        SafeFiles.FlushFolderOf(world);
    }

    /// <summary>The old world takes its place again. It is moved there, after its log: there may be no room for a copy.</summary>
    /// <param name="copied">What was in its place and has been copied already, if it was of no use</param>
    static Outcome PutBack(string world, Plan plan, Action? before, out string? kept, State? copied = null)
    {
        kept = null;
        if (plan.Phase != Phase.PuttingBack)
        {
            plan = plan with { Phase = Phase.PuttingBack };
            Write(world, plan, before);
        }
        for (int tries = 0; ; tries++)
        {
            var now = StateOf(world);
            if (now == plan.World)
            {
                // The note may only say so while nobody can change what is there.
                using var held = Held.Take(world);
                if (held == null || held.State(world) == now)
                {
                    // With half of it gone, and someone playing, it would look as if there was something to put back.
                    Write(world, plan with { Phase = Phase.Back }, before);
                    // Windows doesn't let a name of an open file be deleted, not even its second one. From here on, the world isn't looked at any more.
                    held?.Dispose();
                    ClearUp(world, before);
                    return Outcome.PutBack;
                }
                // Someone was faster. What is there now has to be looked at anew.
                if (tries == 5) throw new InUseException(world);
                continue;
            }
            if (tries == 5) throw new InUseException(world);
            if (SafeFiles.IsSameFile(world, world + Old))
            {
                // It was in its place already, about to leave it again for its log, and somebody has used it. Now it is just the world.
                before?.Invoke();
                SafeFiles.Delete(world + Old);
            }
            bool aside = File.Exists(world + Old), there = IsWorld(world);
            // If it was damaged since then, it is still the best there is.
            var aim = new State(aside ? Sum(world + Old) : there && now.World == plan.World.World ? now.World : None, SumOrNone(world + Old + Log));
            if (there && now.World == aim.World && aim.Log != None && (now.Log == None || LogIsLost(world, now, aim)))
            {
                // Only the log is missing or damaged. Nobody may use the world until it is there: it would be the log of another state then. So the stub takes its place, and
                // both come back as from the beginning.
                using var held = Held.Take(world);
                if (held != null && held.State(world) == now)
                {
                    if (!aside) SetAside(world, held, now.World, before);
                    PutStub(world, held, now, before);
                }
                continue;
            }
            // Then the old world was back with its log, and has been used since. Whether it can still be opened doesn't matter: there is no better one.
            bool back = there && !aside && plan.World.World != None;
            if (back && InUse(world)) throw new InUseException(world);
            if (back || there && (now == aim || now != copied && StaysThere(world, false, before)))
            {
                if (back)
                {
                    // It belongs to nothing any more.
                    KeepLog(world, now, plan.World, before);
                    before?.Invoke();
                    SafeFiles.Delete(world + Old + Log);
                }
                kept = Stay(world, plan, before);
                return now == aim ? Outcome.PutBack : Outcome.Stayed;
            }
            if (aim.World == None && plan.World.World != None)
            {
                // Of no use without its world, but it isn't for the program to delete it.
                if (File.Exists(world + Old + Log)) SafeFiles.Replace(world + Old + Log, world + Free(world, "unknown") + Log);
                RemoveNote(world);
                throw new IOException($"Neither the new world {world + New} nor the old one {world + Old} can be found. Restore a backup");
            }
            if (aim != plan.World)
            {
                // Once it is moved, only the note says that this is what was meant to be there.
                plan = plan with { World = aim };
                Write(world, plan, before);
            }
            PutStub(world, null, now, before);
            before?.Invoke();
            SafeFiles.Delete(world + New);
            RemoveLog(world, there ? now.Log : aim.Log, before);
            if (aim.Log != None)
            {
                before?.Invoke();
                SafeFiles.Copy(world + Old + Log, world + Log);
            }
            before?.Invoke();
            if (aim.World == None) SafeFiles.Delete(world);
            // A disk that knows no links may not replace a file in one step for sure, either. There was room for a copy, and if there still is, the other stays until this one is complete.
            else if (!SafeFiles.KnowsLinks(world) && !(FreeBeside(world) < Size(world + Old) + Spare)) SafeFiles.Copy(world + Old, world);
            else SafeFiles.Replace(world + Old, world);
            SafeFiles.FlushFolderOf(world);
        }
    }

    /// <summary>What isn't set aside yet: the world gets its second name, and the log is copied.</summary>
    static State SetAside(string world, Held? held, Action? before)
    {
        string log = None, file = None;
        if (Size(world + Log) > 0)
        {
            // Without it, a power cut could take the last saves while the note says that all is as it was.
            SafeFiles.Flush(world + Log);
            log = Sum(world + Log);
            if (SumOrNone(world + Old + Log) != log)
            {
                before?.Invoke();
                SafeFiles.Copy(world + Log, world + Old + Log);
                if (Sum(world + Old + Log) != log) throw new IOException("A copy is not the same as the log. Look at the disk");
            }
        }
        if (held != null)
        {
            file = held.Sum();
            SetAside(world, held, file, before);
        }
        return new(file, log);
    }

    /// <param name="sum">Of the world as it is now</param>
    static void SetAside(string world, Held held, string sum, Action? before)
    {
        // Whoever has written to it may have been killed before the system had it on the disk, and its log goes soon.
        held.Flush(world);
        // Only if it is another file may it be opened, see Held.
        if (SafeFiles.IsSameFile(world, world + Old) || SumOrNone(world + Old) == sum) return;
        before?.Invoke();
        SafeFiles.Delete(world + Old);
        // Asked first with another file: on Windows, a name that turns out to be of no use can't be deleted while the world is open.
        if (SafeFiles.KnowsLinks(world) && SafeFiles.Link(world, world + Old)) return;
        if (FreeBeside(world) is { } free && free < held.Length + Spare)
            throw new IOException($"On this disk, the world can't just get another name and has to be copied, and only {Outside.Report.Readable(free)} are free there");
        held.CopyTo(world + Old);
        if (Sum(world + Old) != sum) throw new IOException("A copy is not the same as the world. Look at the disk");
    }

    /// <returns>The lasting name of the old world, if there is one</returns>
    static string? Finish(string world, Plan plan, Action? before)
    {
        if (Taken(Old) && Taken(plan.Name) || Taken(Old + Log) && Taken(plan.Name + Log))
        {
            // The name was free when it began.
            plan = Read(world) with { Name = Free(world, plan.Name[1..plan.Name.LastIndexOf('-')]) };
            Write(world, plan, before);
        }
        foreach (var part in new[] { Log, "" })
        {
            if (!File.Exists(world + Old + part)) continue;
            before?.Invoke();
            SafeFiles.Move(world + Old + part, world + plan.Name + part);
            SafeFiles.FlushFolderOf(world);
        }
        before?.Invoke();
        RemoveNote(world);
        return Taken(plan.Name) ? Lasting(world, plan) : null;

        bool Taken(string part) => File.Exists(world + part) || Directory.Exists(world + part);
    }

    static string Lasting(string world, Plan plan) => world + plan.Name;

    /// <summary>For a world that is exactly the old one: only takes away what this has made beside it.</summary>
    static void ClearUp(string world, Action? before)
    {
        foreach (var part in new[] { Old, Old + Log, New })
        {
            if (!File.Exists(world + part)) continue;
            before?.Invoke();
            SafeFiles.Delete(world + part);
        }
        before?.Invoke();
        RemoveNote(world);
    }

    /// <summary>What was made for an exchange that hasn't begun.</summary>
    public static void RemovePrepared(string world)
    {
        foreach (var part in new[] { New, Work, Work + Log })
        foreach (var end in new[] { "", SafeFiles.Unfinished })
        foreach (var beside in new[] { "", Log, Index, Journal }) SafeFiles.Delete(world + part + end + beside);
        SafeFiles.Delete(world + Note + SafeFiles.Unfinished);
    }

    static void RemoveNote(string world)
    {
        Try(() => File.Delete(NoteOf(world)));
        foreach (var part in new[] { StubName, Gone, Old + Index, Old + SafeFiles.Unfinished, Old + Log + SafeFiles.Unfinished, SafeFiles.Unfinished, Log + SafeFiles.Unfinished }) SafeFiles.Delete(world + part);
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(world)!, Path.GetFileName(world) + ".unknown-*" + SafeFiles.Unfinished)) SafeFiles.Delete(file);
        RemovePrepared(world);
        // All others have to be gone for good before the note is.
        SafeFiles.FlushFolderOf(world);
        SafeFiles.Delete(world + Note);
        SafeFiles.FlushFolderOf(world);
    }

    static void Write(string world, Plan plan, Action? before)
    {
        before?.Invoke();
        string unfinished = world + Note + SafeFiles.Unfinished;
        using (var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 0))
        {
            file.Write(Encoding.UTF8.GetBytes(string.Join('\n', Title, plan.Phase.ToString().ToLowerInvariant(), plan.Sum, plan.World.World, plan.World.Log, plan.Name, "This file belongs to MikeFix. Start its program again to finish.", "")));
            SafeFiles.Flush(file);
        }
        SafeFiles.Replace(unfinished, world + Note);
    }

    static Plan Read(string world)
    {
        if (SafeFiles.ReadText(world + Note).Replace("\r", "").Split('\n') is [Title, var phase, { Length: 64 } sum, var file, var log, var name, ..]
            && Enum.TryParse(phase, true, out Phase known) && name.StartsWith('.') && name.Contains('-') && name == Path.GetFileName(name)) return new(known, sum, name, new(file, log));
        throw new IOException($"{world + Note} can't be read. Don't delete anything beside the world");
    }

    /// <summary>The first name that nothing has, neither a world nor its log.</summary>
    static string Free(string world, string name)
    {
        for (int number = 1; ; number++)
        {
            string free = $".{name}-{number}";
            if (!new[] { "", Log, Journal }.Any(end => File.Exists(world + free + end) || Directory.Exists(world + free + end))) return free;
        }
    }

    static bool IsStub(string file)
    {
        if (Size(file) != stub.Length) return false;
        using var stream = SafeFiles.Reading(file);
        var there = new byte[stub.Length];
        return stream.ReadAtLeast(there, there.Length, throwOnEndOfStream: false) == there.Length && there.AsSpan().SequenceEqual(stub);
    }

    /// <summary>If anything but the stub is there.</summary>
    static bool IsWorld(string file) => File.Exists(file) && !IsStub(file);

    static string Sum(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static string SumOrNone(string file) => Size(file) > 0 ? Sum(file) : None;

    /// <summary>What is in the world and its log now. Sizes and times wouldn't do: some disks only know every other second.</summary>
    public static State StateOf(string world)
    {
        world = SafeFiles.Real(world);
        return new(File.Exists(world) ? Sum(world) : None, SumOrNone(world + Log));
    }

    /// <summary>For the note and what others write there.</summary>
    const long Spare = 16L << 20;

    static long? FreeBeside(string world) => SafeFiles.FreeSpace(Path.GetDirectoryName(world)!);

    static long Size(string file) => new FileInfo(file) is { Exists: true } info ? info.Length : 0;

    static IOException JournalError(string world) => new($"{world}{Journal} is there: a step was cut off. Open the world once with the game, which undoes it");

    sealed class InUseException(string world) : IOException($"{Path.GetFileName(world)} is in use. Close the game or the server first");

    /// <summary>If the game, a server or anybody else has this world open. Each of them holds a lock on it, as long as they use a log.</summary>
    /// <exception cref="IOException">If that can't be found out</exception>
    public static bool InUse(string world)
    {
        if (!File.Exists(world)) return false;
        try
        {
            using var connection = Lock(world);
            return false;
        }
        catch (InUseException)
        {
            return true;
        }
    }

    /// <summary>As long as this connection is open, nobody else can read or write the world. Null if it is so damaged that nobody can open it at all.</summary>
    static SqliteConnection? Lock(string world)
    {
        SqliteConnection? connection = null;
        try
        {
            connection = WorldCheck.Open(world, SqliteOpenMode.ReadWrite, 1);
            // Each by itself: with several in one command, an error of any but the first is lost without a word.
            foreach (var step in new[] { "pragma locking_mode=exclusive", "begin exclusive" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = step;
                command.ExecuteNonQuery();
            }
            return connection;
        }
        catch (SqliteException e)
        {
            connection?.Dispose();
            if (e.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED) throw new InUseException(world);
            if (WorldCheck.IsDamage(e)) return null;
            throw new IOException($"{Path.GetFileName(world)} can't be opened for writing: {e.Message}", e);
        }
    }

    /// <summary>
    /// The world, locked and open for reading. On Linux and Mac, a program loses its locks on a file as soon as it closes that file anywhere, so while this is
    /// held, the world is only read through it, and never under its second name.
    /// </summary>
    sealed class Held : IDisposable
    {
        // What SQLite locks: 512 bytes, 1 GB into the file.
        const long LockAt = 1L << 30;
        const int LockLength = 512, LockViolation = unchecked((int)0x80070021);

        readonly FileStream file;
        readonly AroundLock around;
        readonly SqliteConnection? connection;

        Held(string world)
        {
            // Without a buffer, which would read on into the locked bytes.
            file = new(world, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0);
            try
            {
                around = new(file, LockAt, LockLength);
                connection = Lock(world);
            }
            catch (IOException e) when (e.HResult == LockViolation)
            {
                file.Dispose();
                throw new InUseException(world);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        public static Held? Take(string world) => File.Exists(world) ? new(world) : null;

        public string Sum()
        {
            around.Position = 0;
            return Convert.ToHexString(SHA256.HashData(around));
        }

        public long Length => file.Length;

        public State State(string world) => new(Sum(), SumOrNone(world + Log));

        public void Flush(string world)
        {
            // Windows wants the right to write for this, and doesn't let go of locks when the file is closed.
            if (OperatingSystem.IsWindows()) SafeFiles.Flush(world);
            else SafeFiles.Flush(file);
        }

        public void CopyTo(string target)
        {
            around.Position = 0;
            SafeFiles.Copy(around, target);
        }

        public void Dispose()
        {
            connection?.Dispose();
            file.Dispose();
        }
    }

    /// <summary>
    /// Held by whoever works on a world: this program, or the game as long as the world is open. A server that hangs would otherwise write its old state over
    /// what the one started after it has saved. If a program is killed, the system lets go of it.
    /// </summary>
    public static IDisposable Alone(string world)
    {
        world = SafeFiles.Real(world);
        string name = world + LockName;
        for (int tries = 0; tries < 100; tries++)
        {
            FileStream file;
            try
            {
                // Elsewhere, .NET would delete whatever has this name at the end, also the file of somebody else.
                file = new(name, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"{Path.GetFileName(world)} is in use by the game, a server or another start of this program, or nothing can be written beside it: {e.Message}", e);
            }
            // The one before may have deleted it since it was opened here. Then the next one would get a new file, and both would be at work.
            bool mine = false;
            try { mine = HasName(file, name); }
            finally
            {
                if (!mine) file.Dispose();
            }
            if (mine) return new Lone(file, name);
        }
        throw new IOException($"{name} can't be locked: the disk doesn't show what is changed there");
    }

    /// <summary>
    /// If this open file is still the one with this name. A locked file can't be opened a second time to find out, but its time can be set through the one
    /// and read through the other. Windows doesn't let anybody take the name away from an open file.
    /// </summary>
    internal static bool HasName(FileStream file, string name)
    {
        if (OperatingSystem.IsWindows()) return true;
        // Some disks only know every other second.
        var mark = DateTime.UnixEpoch.AddSeconds(2 * Random.Shared.Next(300_000_000, 1_000_000_000));
        try
        {
            File.SetLastWriteTimeUtc(file.SafeFileHandle, mark);
            if (File.GetLastWriteTimeUtc(name) == mark) return true;
        }
        // Left behind by another user, an admin for example. Only the owner may set the time.
        catch (UnauthorizedAccessException) { }
        return HasNameByLength(file, name);
    }

    /// <summary>Whoever may write to a file can change its length. Small so that filesystems without sparse files don't allocate megabytes.</summary>
    internal static bool HasNameByLength(FileStream file, string name)
    {
        long mark = Random.Shared.Next(1, 4096);
        file.SetLength(mark);
        try { return new FileInfo(name) is { Exists: true } info && info.Length == mark; }
        finally { file.SetLength(0); }
    }

    sealed class Lone(FileStream file, string name) : IDisposable
    {
        public void Dispose()
        {
            if (file.SafeFileHandle.IsClosed) return;
            // Before the lock is gone. Whoever has opened it already finds out that it has no name any more.
            try
            {
                if (!OperatingSystem.IsWindows() && HasName(file, name)) File.Delete(name);
            }
            // The file alone locks nothing. The next one takes it over.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            finally { file.Dispose(); }
        }
    }
}
