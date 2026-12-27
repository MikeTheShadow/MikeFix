using System;
using System.IO;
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
///  2. the old world and its log get a second name or a copy
///  3. the note says that this is complete
///  4. the stub takes the place of the world
///  5. the old log goes
///  6. the new world takes the place of the stub
///  7. the old files get their lasting names, and the note goes
/// </summary>
internal static class Exchange
{
    /// <summary>What the complete, checked file has to be called: the name of the world with this behind it.</summary>
    public const string New = ".mikefix-new";
    public const string Note = ".mikefix-exchange";
    /// <summary>For copies that are needed while a new file is made.</summary>
    public const string Work = ".mikefix-work";
    const string Old = ".mikefix-old", StubName = ".mikefix-stub", LockName = ".mikefix-lock", Log = "-wal", Index = "-shm";
    const string Title = "MikeFix exchange 1", Begun = "begun", Ready = "ready";

    static readonly byte[] stub = Encoding.ASCII.GetBytes("MikeFix is putting another world in this place.".PadRight(64, '\n'));

    public enum Outcome
    {
        /// <summary>There was nothing to continue.</summary>
        Nothing,
        /// <summary>The world had not been exchanged yet, and stays as it is.</summary>
        Cleared,
        /// <summary>The new world is in place.</summary>
        Done,
        /// <summary>The new file was lost or damaged, so the old world is back.</summary>
        PutBack
    }

    sealed record Plan(string Phase, string Sum, string Name);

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
        if (Size(world + "-journal") > 0) throw new IOException($"{world}-journal is there: a step was cut off. Open the world once with the game, which undoes it");
        if (File.Exists(world + Old) || File.Exists(world + Old + Log)) throw new IOException($"{world + Old} is there already, and nobody knows what it is. Give it another name");
        if (InUse(world)) throw InUseError(world);
        if (made != null && StateOf(world) != made) throw new IOException($"{Path.GetFileName(world)} has changed in the meantime. Start again");

        var plan = new Plan(Begun, Sum(world + New), Free(world, oldName));
        try
        {
            before?.Invoke();
            Write(world, plan);
            var state = StateOf(world);
            SetAside(world, before);
            // Whoever has opened it since then may have saved something.
            if (InUse(world) || StateOf(world) != state) throw InUseError(world);
            before?.Invoke();
            Write(world, plan with { Phase = Ready });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The world itself hasn't been touched.
            try { ClearUp(world, null); }
            catch (Exception other) when (other is IOException or UnauthorizedAccessException) { }
            throw;
        }
        Forward(world, plan, before);
        return world + plan.Name;
    }

    /// <summary>Finishes what was cut off.</summary>
    public static Outcome Continue(string world, Action? before = null, bool alone = false)
    {
        world = SafeFiles.Real(world);
        using var own = alone ? null : Alone(world);
        if (!File.Exists(world + Note))
        {
            RemovePrepared(world);
            return Outcome.Nothing;
        }
        var plan = Read(world);
        bool there = File.Exists(world);
        if (there && plan.Phase == Begun)
        {
            ClearUp(world, before);
            return Outcome.Cleared;
        }
        if (there && !IsStub(world) && !File.Exists(world + New))
        {
            Finish(world, plan, before);
            return Outcome.Done;
        }
        if (there && !IsStub(world))
        {
            if (InUse(world)) throw InUseError(world);
            var result = WorldCheck.Check(world);
            if (result.Verdict == Verdict.Unavailable) throw new IOException($"{world} can't be read right now: {result.Problems[0]}");
            bool untouched = IsSame(world, world + Old);
            if (result.Verdict == Verdict.Sound)
            {
                // Either the stub never took its place, or all of the old world was in its log. Someone may have played in it since then.
                if (untouched) ClearUp(world, before);
                else
                {
                    before?.Invoke();
                    File.Delete(world + New);
                    Finish(world, plan, before);
                }
                return Outcome.Cleared;
            }
            // SQLite has written the old log into the stub, or somebody has put something there. Not for the program to judge.
            if (!untouched && File.Exists(world + Old)) KeepUnknown(world, before);
        }
        if (File.Exists(world + New) && Sum(world + New) == plan.Sum)
        {
            Forward(world, plan, before);
            return Outcome.Done;
        }
        PutBack(world, before);
        return Outcome.PutBack;
    }

    /// <summary>From the complete note on. Every step can be there already.</summary>
    static void Forward(string world, Plan plan, Action? before)
    {
        if (File.Exists(world) && !IsStub(world) && !File.Exists(world + Old)) SetAside(world, before);
        PutStub(world, before);
        // Who has opened the old file in the last moment still writes to it.
        if (File.Exists(world + Old) && InUse(world + Old))
        {
            SafeFiles.Replace(world + Old, world);
            ClearUp(world, null);
            throw InUseError(world);
        }
        before?.Invoke();
        RemoveLog(world);
        before?.Invoke();
        SafeFiles.Replace(world + New, world);
        Finish(world, plan, before);
    }

    static void PutStub(string world, Action? before)
    {
        if (File.Exists(world) && IsStub(world)) return;
        before?.Invoke();
        using (var file = new FileStream(world + StubName, FileMode.Create, FileAccess.Write, FileShare.None, 0))
        {
            file.Write(stub);
            SafeFiles.Flush(file);
        }
        before?.Invoke();
        SafeFiles.Replace(world + StubName, world);
    }

    static void RemoveLog(string world)
    {
        File.Delete(world + Log);
        File.Delete(world + Index);
        SafeFiles.FlushFolderOf(world);
    }

    static void PutBack(string world, Action? before)
    {
        if (!File.Exists(world + Old))
        {
            if (File.Exists(world) && !IsStub(world))
            {
                ClearUp(world, before);
                return;
            }
            throw new IOException($"Neither the new world {world + New} nor the old one {world + Old} can be found");
        }
        if (!File.Exists(world) || !IsSame(world, world + Old))
        {
            PutStub(world, before);
            before?.Invoke();
            RemoveLog(world);
            before?.Invoke();
            if (File.Exists(world + Old + Log)) SafeFiles.Copy(world + Old + Log, world + Log);
            before?.Invoke();
            SafeFiles.Replace(world + Old, world);
        }
        ClearUp(world, before);
    }

    /// <summary>The log first: a second name for the world would hide that its log is still missing.</summary>
    static void SetAside(string world, Action? before)
    {
        if (Size(world + Log) > 0)
        {
            before?.Invoke();
            SafeFiles.Copy(world + Log, world + Old + Log);
        }
        if (!File.Exists(world)) return;
        before?.Invoke();
        SafeFiles.LinkOrCopy(world, world + Old);
    }

    static void KeepUnknown(string world, Action? before)
    {
        string name = world + Free(world, "unknown");
        before?.Invoke();
        if (Size(world + Log) > 0) SafeFiles.Copy(world + Log, name + Log);
        before?.Invoke();
        SafeFiles.LinkOrCopy(world, name);
    }

    static void Finish(string world, Plan plan, Action? before)
    {
        foreach (var part in new[] { Log, "" })
        {
            if (!File.Exists(world + Old + part)) continue;
            before?.Invoke();
            File.Move(world + Old + part, world + plan.Name + part, false);
            SafeFiles.FlushFolderOf(world);
        }
        before?.Invoke();
        RemoveNote(world);
    }

    /// <summary>For a world that is still the old one: only takes away what this has made beside it.</summary>
    static void ClearUp(string world, Action? before)
    {
        foreach (var part in new[] { Old, Old + Log, Old + SafeFiles.Unfinished, Old + Log + SafeFiles.Unfinished, New })
        {
            if (!File.Exists(world + part)) continue;
            before?.Invoke();
            File.Delete(world + part);
        }
        before?.Invoke();
        RemoveNote(world);
    }

    /// <summary>What was made for an exchange that hasn't begun.</summary>
    public static void RemovePrepared(string world)
    {
        foreach (var part in new[] { New, Work, Work + Log })
        foreach (var end in new[] { "", SafeFiles.Unfinished })
        foreach (var beside in new[] { "", Log, Index, "-journal" }) File.Delete(world + part + end + beside);
        File.Delete(world + Note + SafeFiles.Unfinished);
    }

    static void RemoveNote(string world)
    {
        foreach (var part in new[] { StubName, Old + Index }) File.Delete(world + part);
        RemovePrepared(world);
        // All others have to be gone for good before the note is.
        SafeFiles.FlushFolderOf(world);
        File.Delete(world + Note);
        SafeFiles.FlushFolderOf(world);
    }

    static void Write(string world, Plan plan)
    {
        string unfinished = world + Note + SafeFiles.Unfinished;
        using (var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 0))
        {
            file.Write(Encoding.UTF8.GetBytes($"{Title}\n{plan.Phase}\n{plan.Sum}\n{plan.Name}\nThis file belongs to MikeFix. Start its program again to finish.\n"));
            SafeFiles.Flush(file);
        }
        SafeFiles.Replace(unfinished, world + Note);
    }

    static Plan Read(string world)
    {
        var lines = File.ReadAllText(world + Note).Split('\n');
        if (lines is not [Title, Begun or Ready, { Length: 64 }, var name, ..] || !name.StartsWith('.') || name != Path.GetFileName(name)) throw new IOException($"{world + Note} can't be read. Don't delete anything beside the world");
        return new(lines[1], lines[2], name);
    }

    /// <summary>The first name that nothing has, neither a world nor its log.</summary>
    static string Free(string world, string name)
    {
        for (int number = 1; ; number++)
        {
            string free = $".{name}-{number}";
            if (!File.Exists(world + free) && !File.Exists(world + free + Log)) return free;
        }
    }

    static bool IsStub(string file) => Size(file) == stub.Length && File.ReadAllBytes(file).AsSpan().SequenceEqual(stub);

    static string Sum(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>Changes whenever something is written to the world or its log.</summary>
    public sealed record State(long World, DateTime Written, long Log, DateTime LogWritten);

    // Reading can leave an empty log behind, which says nothing.
    public static State StateOf(string world)
    {
        world = SafeFiles.Real(world);
        long log = Size(world + Log);
        return new(Size(world), File.GetLastWriteTimeUtc(world), log, log > 0 ? File.GetLastWriteTimeUtc(world + Log) : default);
    }

    static long Size(string file) => new FileInfo(file) is { Exists: true } info ? info.Length : 0;

    /// <summary>If both are the same file under two names, or have the same content.</summary>
    static bool IsSame(string one, string other) => File.Exists(one) && File.Exists(other) && Size(one) == Size(other) && Sum(one) == Sum(other);

    static IOException InUseError(string world) => new($"{Path.GetFileName(world)} is in use. Close the game or the server first");

    /// <summary>If the game, a server or anybody else has this world open. Each of them holds a lock on it, as long as they use a log.</summary>
    public static bool InUse(string world)
    {
        if (!File.Exists(world)) return false;
        try
        {
            using var connection = WorldCheck.Open(world, SqliteOpenMode.ReadWrite, 1);
            // Each by itself: with several in one command, an error of any but the first is lost without a word.
            foreach (var step in new[] { "pragma locking_mode=exclusive", "begin exclusive", "rollback" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = step;
                command.ExecuteNonQuery();
            }
            return false;
        }
        catch (SqliteException e)
        {
            // Everything else says that it is damaged or no world, and then nobody can have it open.
            return e.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED;
        }
    }

    /// <summary>So that the program doesn't do this twice at the same time.</summary>
    public static FileStream Alone(string world)
    {
        world = SafeFiles.Real(world);
        try
        {
            return new(world + LockName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException e)
        {
            throw new IOException($"The program is already at work on {Path.GetFileName(world)}, or can't write beside it: {e.Message}", e);
        }
    }
}
