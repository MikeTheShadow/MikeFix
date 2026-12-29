using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace MikeFix.SmallWorlds;

/// <param name="Number">Goes up with each backup. Only this says which one is newer: clocks can be wrong</param>
internal sealed record BackupName(long Number, DateTime Written)
{
    const string Time = "yyyy-MM-dd_HH-mm-ss", End = ".vcdbs";

    public string File => Number.ToString("000000", CultureInfo.InvariantCulture) + "_" + Written.ToString(Time, CultureInfo.InvariantCulture) + End;

    /// <summary>Null for every name that isn't exactly one of these, so that files of the player are left alone.</summary>
    public static BackupName? Of(string file)
    {
        int space = file.IndexOf('_');
        if (space < 0 || !file.EndsWith(End, StringComparison.Ordinal)
            || !long.TryParse(file.AsSpan(0, space), NumberStyles.None, CultureInfo.InvariantCulture, out long number)
            || !DateTime.TryParseExact(file[(space + 1)..^End.Length], Time, CultureInfo.InvariantCulture, DateTimeStyles.None, out var written)) return null;
        var name = new BackupName(number, written);
        return name.File == file ? name : null;
    }
}

internal static class BackupRules
{
    /// <summary>
    /// What isn't needed any more. The newest always stays. Of each day the last one is meant, and the days count in the order in which their backups were
    /// made. So a clock that is wrong once can push out one day at most.
    /// </summary>
    public static IReadOnlyList<BackupName> ToDelete(IReadOnlyList<BackupName> all, int newest, int days)
    {
        var ordered = all.OrderByDescending(backup => backup.Number).ToList();
        var keep = ordered.Take(Math.Max(1, newest)).ToHashSet();
        keep.UnionWith(ordered.DistinctBy(backup => backup.Written.Date).Take(Math.Max(0, days)));
        return [.. ordered.Where(backup => !keep.Contains(backup))];
    }
}

/// <param name="Folder">Empty for the one beside the game's own backups</param>
internal sealed record BackupSettings(int EveryMinutes, int KeepNewest, int KeepDays, string Folder);

internal sealed record Backup(string File, BackupName Name);

/// <summary>
/// Where backups are. Each world has a folder of its own, named after it and its number, with the path of the world written down in it: a copy of the
/// world elsewhere has the same number, but gets another folder, so that neither deletes what the other has made.
/// </summary>
internal static class BackupFolders
{
    const string Owner = "world.txt", Marker = "MikeFix-backups.txt", Known = "folders.txt";

    static StringComparer Paths => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    /// <summary>Finds or makes the folder for a world.</summary>
    /// <exception cref="IOException">Also if a chosen folder was used before and is empty now: then its disk isn't there</exception>
    public static string Open(string standard, string chosen, string world, byte[] number)
    {
        string root = standard;
        if (chosen.Trim() is { Length: > 0 } other)
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(other, standard));
            string known = Path.Combine(standard, Known), marker = Path.Combine(root, Marker);
            if (!File.Exists(marker))
            {
                if (Lines(known).Contains(root, Paths)) throw new IOException($"{root} is not what it was: {Marker} is missing in it. Is its disk connected? If you have emptied the folder yourself, take its line out of {known}");
                Directory.CreateDirectory(root);
                Write(marker, "Backups of small worlds by MikeFix. Without this file, no backup is put here: it shows that the disk is connected.");
            }
            if (!Lines(known).Contains(root, Paths))
            {
                Directory.CreateDirectory(standard);
                Write(known, string.Join('\n', Lines(known).Append(root)));
            }
        }
        string name = Path.GetFileNameWithoutExtension(world) + "-" + Short(number);
        for (int i = 1; ; i++)
        {
            string folder = Path.Combine(root, i == 1 ? name : $"{name}-{i}"), owner = Path.Combine(folder, Owner);
            if (Lines(owner).FirstOrDefault() is { } theirs)
            {
                if (Paths.Equals(theirs, world)) return folder;
                continue;
            }
            if (Directory.Exists(folder) && All(folder).Any()) continue;
            Directory.CreateDirectory(folder);
            SafeFiles.FlushFolderOf(folder);
            SafeFiles.FlushFolderOf(root);
            Write(owner, world);
            return folder;
        }
    }

    public static IEnumerable<Backup> All(string folder) =>
        Directory.EnumerateFiles(folder).Select(file => (file, name: BackupName.Of(Path.GetFileName(file)))).Where(backup => backup.name != null).Select(backup => new Backup(backup.file, backup.name!));

    /// <summary>
    /// All backups of a world, also of its copies elsewhere, the newest first. Works as well if the world can't be read any more. In one folder their numbers
    /// say which is newer; only between folders it is the time.
    /// </summary>
    /// <param name="standards">Where they are if no folder was chosen. The chosen ones are written down there</param>
    public static IReadOnlyList<Backup> Of(string world, params string[] standards)
    {
        world = SafeFiles.Real(world);
        string? number = NumberOf(world) is { } bytes ? Short(bytes) : null;
        var found = new List<List<Backup>>();
        foreach (var root in standards.SelectMany(standard => Lines(Path.Combine(standard, Known)).Append(standard)).Distinct(Paths))
        {
            string[] folders = [];
            try { folders = Directory.Exists(root) ? Directory.GetDirectories(root) : []; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            foreach (var folder in folders)
            {
                // Several servers can share a disk, and not each may read what belongs to the others.
                try
                {
                    if (Lines(Path.Combine(folder, Owner)).FirstOrDefault() is not { } owner) continue;
                    if (Paths.Equals(owner, world) || number != null && Path.GetFileName(folder).Contains("-" + number, StringComparison.Ordinal)) found.Add([.. All(folder).OrderByDescending(backup => backup.Name.Number)]);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return [.. found.Where(folder => folder.Count > 0).OrderByDescending(folder => folder[0].Name.Written).SelectMany(folder => folder)];
    }

    /// <summary>The number that all copies of a world share, or null if it can't be read. Reads the world file without its log first, so a bad log can't hide the world's backups.</summary>
    public static byte[]? NumberOf(string world) => AskWithoutLog(world, "select world from mf_state") as byte[] ?? Ask(world, "select world from mf_state") as byte[];

    /// <summary>Two copies with the same total have the same content.</summary>
    public static long? TotalOf(string world) => Ask(world, "select total from mf_state") as long?;

    static object? Ask(string world, string question) => Ask(() => WorldCheck.Open(world, SqliteOpenMode.ReadOnly, 1), question);

    static object? AskWithoutLog(string world, string question) => Ask(() => WorldCheck.OpenWithoutLog(world), question);

    static object? Ask(Func<SqliteConnection> open, string question)
    {
        try
        {
            using var connection = open();
            using var command = connection.CreateCommand();
            command.CommandText = question;
            return command.ExecuteScalar();
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static string Short(byte[] number) => Convert.ToHexString(number, 0, 6).ToLowerInvariant();

    static string[] Lines(string file) => File.Exists(file) ? File.ReadAllText(file).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];

    static void Write(string file, string text)
    {
        File.WriteAllText(file + SafeFiles.Unfinished, text + "\n");
        SafeFiles.Flush(file + SafeFiles.Unfinished);
        SafeFiles.Replace(file + SafeFiles.Unfinished, file);
    }
}

/// <summary>
/// Makes a backup of the open world every so often, on a thread of its own, while the game goes on. Whatever goes wrong with it, the game isn't stopped, and
/// nothing older is deleted.
/// </summary>
/// <param name="standard">Where backups go if no folder is chosen</param>
/// <param name="clock">Milliseconds, never set back. The time of day is only used for names</param>
/// <param name="warn">Told when there is no backup, and why</param>
internal sealed class Backups(WorldStore store, BackupSettings settings, string standard, Func<long> clock, Func<DateTime> now, Action<string> warn, Action<string> note)
{
    public const long RoomToLeave = 512L << 20;
    const long AfterStart = 60_000, Pause = 2_000, LongestWait = 30_000, TooLong = 3_600_000;

    long due = clock() + AfterStart, wanted = -1, saved = -1, own, started;
    bool compared, othersWrite, toldTooLong;
    volatile bool stopped;
    Task running = Task.CompletedTask;

    /// <summary>How much is free on the disk of this folder.</summary>
    public Func<string, long> Room = folder => SafeFiles.FreeSpace(folder) ?? long.MaxValue;

    /// <summary>Starts a backup if it's time, something has changed, and the game isn't in the middle of saving.</summary>
    public void Tick()
    {
        long time = clock();
        if (stopped) return;
        if (!running.IsCompleted)
        {
            if (time - started < TooLong || toldTooLong) return;
            toldTooLong = true;
            warn("The backup has been at work for an hour now. Until it is done, there are no others. Does the disk for the backups still answer?");
            return;
        }
        if (time < due || store.Steps == saved) return;
        if (wanted < 0) wanted = time;
        if (store.State != Trouble.None || store.Unsaved > 0) return;
        if (time - store.LastSave < Pause && time - wanted < LongestWait) return;
        wanted = -1;
        started = time;
        toldTooLong = false;
        running = Task.Run(Run);
    }

    /// <summary>For the end of the session. What isn't finished by now is given up: the world itself is more important.</summary>
    public void Stop() => stopped = true;

    public void Wait() => running.Wait();

    void Run()
    {
        try
        {
            long steps = store.Steps;
            string folder = BackupFolders.Open(standard, settings.Folder, store.Path, store.Number);
            using var alone = new FileStream(Path.Combine(folder, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
            // Left behind by a power cut.
            foreach (var file in Directory.GetFiles(folder, "*" + SafeFiles.Unfinished + "*").Concat(Directory.GetFiles(folder, "*" + SafeFiles.Mark + "*"))) SafeFiles.Delete(file);
            var all = BackupFolders.All(folder).Select(backup => backup.Name).ToList();
            var last = all.MaxBy(name => name.Number);

            // Only a sound one saves the work of making another.
            if (!compared && last != null && Path.Combine(folder, last.File) is var newest && BackupFolders.TotalOf(newest) == store.Total && WorldCheck.Check(newest, () => stopped).Verdict == Verdict.Sound)
            {
                compared = true;
                saved = steps;
                return;
            }
            compared = true;
            if (own > 0 && last?.Number > own && !othersWrite)
            {
                othersWrite = true;
                warn($"Another server puts backups of a copy of this world into {folder}. From now on nothing is deleted there. Give each its own folder");
            }
            long need = new FileInfo(store.Path).Length + store.LogSize + RoomToLeave, room = Room(folder);
            if (room < need) throw new IOException($"there is not enough room in {folder}: {need >> 20} MB are needed, {room >> 20} MB are free");

            var made = new BackupName((last?.Number ?? 0) + 1, now());
            store.CopyTo(Path.Combine(folder, made.File), () => stopped);
            own = made.Number;
            saved = steps;
            note($"Backup {made.File} is made and checked");
            if (othersWrite) return;
            foreach (var old in BackupRules.ToDelete([.. all, made], settings.KeepNewest, settings.KeepDays))
            {
                try { Delete(Path.Combine(folder, old.File)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { warn($"Could not delete the old backup {old.File} in {folder}: {e.Message}"); }
            }
        }
        catch (Exception e)
        {
            // An exception on this thread must not reach the game. If the world itself is damaged, the store has said so.
            if (!stopped) warn($"There is no new backup of the world: {e.Message}");
        }
        finally
        {
            due = clock() + Math.Max(1, settings.EveryMinutes) * 60_000L;
        }
    }

    static void Delete(string backup)
    {
        // Somebody has opened the backup itself as a world, and saved something.
        if (new FileInfo(backup + "-wal") is { Exists: true, Length: > 0 }) return;
        foreach (var end in new[] { "", "-wal", "-shm" }) SafeFiles.Delete(backup + end);
    }
}
