using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using MikeFix.SmallWorlds.Outside;
using MikeFix.SmallWorlds.Packed;

namespace MikeFix.SmallWorlds;

/// <summary>
/// The worlds that conversions have left beside the one in use, and /smallworld cleanup, the only thing in the mod that deletes a world. It asks first, reads all
/// of the world in use, and only takes what belongs to it.
/// </summary>
/// <param name="id">Of the savegame that is open</param>
/// <param name="check">Reads all of the world that is open. Called on a thread of its own, because that can take minutes</param>
internal sealed partial class OldWorlds(string world, string id, Func<Result> check)
{
    /// <param name="Size">With its log</param>
    /// <param name="Kept">When it was put aside</param>
    /// <param name="WhyNot">Why it must not be deleted, or null</param>
    sealed record Old(string File, long Size, DateTime Kept, string? WhyNot)
    {
        public string Name => Path.GetFileName(File);
    }

    int busy;
    volatile bool ending;

    /// <summary>If the session is over. A check is given up then.</summary>
    internal bool IsEnding => ending;

    /// <summary>Waits until a check has let go of the world, for a moment.</summary>
    public void End()
    {
        ending = true;
        Running.Wait(TimeSpan.FromSeconds(10));
    }


    internal Task Running = Task.CompletedTask;

    [GeneratedRegex(@"^\.(before-mikefix|small)-[0-9]+\z")]
    private static partial Regex OldName();

    static readonly string[] beside = ["-wal", "-shm", "-journal"];

    /// <summary>If /smallworld is there. With small worlds switched off, only for who needs it: to turn a small world back, and to clean up after that.</summary>
    public static bool NeedCommands(string world, bool isSmall, MikeFixConfig config)
    {
        if (isSmall || config.SmallWorlds) return true;
        try { return Beside(world).Count > 0; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>All that have such a name. If they are of this world is not known yet.</summary>
    public static IReadOnlyList<string> Beside(string world)
    {
        string real = SafeFiles.Real(world), its = Path.GetFileName(real);
        return [.. Directory.GetFiles(Path.GetDirectoryName(real)!).Where(file => Path.GetFileName(file) is var name && name.StartsWith(its, StringComparison.Ordinal) && OldName().IsMatch(name[its.Length..])).Order(StringComparer.Ordinal)];
    }

    public static long SizeOf(string file) => Report.Size(file) + Report.Size(file + "-wal");

    /// <param name="word">What was typed behind the command</param>
    /// <param name="tell">Told once when it is done, on another thread</param>
    /// <returns>What to say at once</returns>
    public string Cleanup(string? word, Action<string> tell)
    {
        if (ending) return "Nothing was deleted: the world is being closed.";
        // Two at once would tell of files that the other has just deleted.
        if (Interlocked.Exchange(ref busy, 1) != 0) return "The world is being checked already. You are told when that is done.";
        bool goesOn = false;
        try
        {
            var all = Beside(world).Select(file => new Old(file, SizeOf(file), File.GetLastWriteTime(file), WhyNot(file))).ToList();
            var mine = all.Where(old => old.WhyNot == null).ToList();
            string others = string.Concat(all.Where(old => old.WhyNot != null).Select(old => $"\n- {old.Name} {old.WhyNot}, so it stays. If you don't need it, delete it yourself."));
            string name = Path.GetFileName(world);
            if (mine.Count == 0) return $"Nothing to delete: no old copy of {name} is kept beside it.{others}";
            if (!SmallWorldTalk.IsConfirmed(word)) return $"""
                Kept beside {name} from the times it was changed:{string.Concat(mine.Select(old => $"\n- {old.Name}, {Report.Readable(old.Size)}, from {old.Kept:yyyy-MM-dd HH:mm}"))}{others}
                They are of use only if something is wrong with {name}, and what was built since is not in them.
                /smallworld cleanup confirm reads and checks all of {name} first, and then deletes {(mine.Count == 1 ? "the old copy" : "these old copies")} for good ({Report.Readable(mine.Sum(old => old.Size))}). Backups are not touched.
                """;
            Running = Task.Run(() =>
            {
                string text;
                try { text = CheckAndDelete(name, mine); }
                catch (Exception e) { text = $"The cleanup went wrong: {e.Message}"; }
                finally { Volatile.Write(ref busy, 0); }
                // The server may be half gone by now, and nobody is left to be told.
                try { tell(text); }
                catch (Exception) { }
            });
            goesOn = true;
            return $"All of {name} is checked first, which can take minutes. You can play on, and are told when it is done.{others}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"Nothing was deleted: the folder of the world can't be read ({e.Message}).";
        }
        finally
        {
            if (!goesOn) Volatile.Write(ref busy, 0);
        }
    }

    string CheckAndDelete(string name, IReadOnlyList<Old> olds)
    {
        Result result;
        try { result = check(); }
        catch (Exception e) { result = new(Verdict.Unavailable, [e.Message]); }
        if (ending) result = new(Verdict.Unavailable, ["the world is being closed"]);
        if (result.Verdict != Verdict.Sound)
        {
            string why = SmallWorldStart.InWords(result.Problems);
            return result.Verdict == Verdict.Unavailable
                ? $"Nothing was deleted: {name} could not be checked now ({why})."
                : $"Nothing was deleted, because {name} is not sound: {why}. Keep the old copies, and make a copy of the world before you try anything.";
        }

        var gone = new List<Old>();
        string trouble = "";
        foreach (var old in olds)
        {
            try
            {
                // The world before its log: without the log it would look like a whole world, but an older one.
                SafeFiles.Delete(old.File);
                SafeFiles.FlushFolderOf(old.File);
                gone.Add(old);
                foreach (var end in beside) SafeFiles.Delete(old.File + end);
                SafeFiles.FlushFolderOf(old.File);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                trouble += $" {old.Name} could not be deleted completely: {e.Message}.";
            }
        }
        string done = gone.Count == 0 ? "" : $" {string.Join(" and ", gone.Select(old => old.Name))} {(gone.Count == 1 ? "is" : "are")} deleted, {Report.Readable(gone.Sum(old => old.Size))}.";
        return $"All of {name} is sound.{done}{trouble}";
    }

    /// <summary>If somebody deleted a world and made another one with its name, the old copy is all that is left of the first.</summary>
    string? WhyNot(string old)
    {
        const string unknown = "can't be read, and nobody knows if it is of this world";
        if (string.IsNullOrWhiteSpace(id)) return "may be of another world";
        try
        {
            // Reading it together with its log would leave files beside it. The number never changes, so the world file knows it.
            using var connection = WorldCheck.OpenWithoutLog(old);
            using var command = connection.CreateCommand();
            command.CommandText = "select data from gamedata where savegameid=1";
            if (command.ExecuteScalar() is not byte[] data) return unknown;
            return HasNumber(data) ? null : "is not of this world, only its name is the same";
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or InvalidOperationException or PackedDataException)
        {
            return unknown;
        }
    }

    /// <summary>If one of the fields is exactly the number of this savegame. The game writes it as a text of its own.</summary>
    bool HasNumber(byte[] game)
    {
        byte[] number = Encoding.UTF8.GetBytes(id);
        var reader = new ByteReader(game);
        while (!reader.AtEnd)
        {
            switch (reader.Varint(uint.MaxValue) & 7)
            {
                case 0: reader.Varint(); break;
                case 1: reader.Raw(8); break;
                case 2:
                    if (reader.Raw((int)reader.Varint(int.MaxValue)).SequenceEqual(number)) return true;
                    break;
                case 5: reader.Raw(4); break;
                default: throw new PackedDataException("Groups are not known");
            }
        }
        return false;
    }

    /// <summary>A normal world has no checksums. So this only finds what SQLite can find, while the game goes on.</summary>
    public static Result CheckNormal(string world, Func<bool> stop)
    {
        if (stop()) return new(Verdict.Unavailable, ["the world is being closed"]);
        try
        {
            using var connection = WorldCheck.Open(SafeFiles.Real(world), SqliteOpenMode.ReadOnly, stop: stop);
            using var command = connection.CreateCommand();
            command.CommandTimeout = 0;
            command.CommandText = "pragma journal_mode";
            // Without a log, the game couldn't save as long as this reads.
            if (command.ExecuteScalar() as string != "wal") return new(Verdict.Unavailable, ["the game could not save meanwhile"]);
            command.CommandText = "select count(*) from sqlite_master where name in ('gamedata', 'playerdata')";
            if (Convert.ToInt64(command.ExecuteScalar()) != 2) return new(Verdict.Damaged, ["tables are missing"]);
            command.CommandText = "pragma integrity_check(1)";
            string? found = command.ExecuteScalar() as string;
            if (stop()) return new(Verdict.Unavailable, ["the world is being closed"]);
            return found == "ok" ? new(Verdict.Sound, []) : new(Verdict.Damaged, [found ?? "nothing could be read"]);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return WorldCheck.Failed(e);
        }
    }
}
