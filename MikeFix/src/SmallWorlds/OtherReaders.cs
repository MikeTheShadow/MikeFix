using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;

namespace MikeFix.SmallWorlds;

/// <summary>
/// Some mods read the save file themselves, with a connection of their own. In a small world they would only find locked tables. While one is open, each connection to it that isn't ours is given
/// tables that look like the game's (<see cref="RecordTables"/>). If that doesn't work, or another mod removes the patch, they stay locked.
/// </summary>
internal sealed class OtherReaders : IDisposable
{
    const string Id = "mikefix.small-world-readers";

    static readonly object gate = new();
    /// <summary>By their file, which Windows and macOS find with other capitals as well.</summary>
    static readonly Dictionary<string, OtherReaders> open = new(RecordTables.Files);

    readonly WorldStore store;
    readonly ILogger log;
    readonly HashSet<string> told = [];

    OtherReaders(WorldStore store, ILogger log) => (this.store, this.log) = (store, log);

    /// <summary>From now on, until it is disposed. Null if it isn't possible, which the log says.</summary>
    public static OtherReaders? Start(WorldStore store, ILogger log)
    {
        var readers = new OtherReaders(store, log);
        try
        {
            lock (gate)
            {
                if (open.Count == 0) new Harmony(Id).Patch(AccessTools.Method(typeof(SqliteConnection), nameof(SqliteConnection.Open)), postfix: new HarmonyMethod(typeof(OtherReaders), nameof(Opened)));
                RecordTables.Add(store);
                open[store.Path] = readers;
            }
            return readers;
        }
        catch (Exception e)
        {
            RecordTables.Remove(store);
            log.Warning("Other mods can't read the small world: {0}", e.Message);
            return null;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            RecordTables.Remove(store);
            if (open.GetValueOrDefault(store.Path) != this) return;
            open.Remove(store.Path);
            if (open.Count == 0) new Harmony(Id).UnpatchAll(Id);
        }
        // .NET keeps connections for later, with our tables in them. A normal world of the same name would then look closed.
        SqliteConnection.ClearAllPools();
    }

    /// <summary>After any connection of the game or a mod was opened. Nothing may be thrown here: that mod knows nothing about it.</summary>
    internal static void Opened(SqliteConnection __instance)
    {
        if (WorldCheck.IsOurs) return;
        OtherReaders? readers = null;
        try
        {
            string source = __instance.DataSource;
            if (string.IsNullOrEmpty(source)) return;
            string path = SafeFiles.Real(source);
            lock (gate) readers = open.GetValueOrDefault(path);
            if (readers == null) return;
            RecordTables.GiveTo(__instance, readers.store.Path);
            readers.Say("Lets {0} read the small world", Caller());
        }
        catch (Exception e)
        {
            try { readers?.Say("The small world stays locked for {0}: {1}", Caller(), e.Message); }
            catch (Exception) { }
        }
    }

    /// <summary>Each line once in a world.</summary>
    void Say(string text, params object[] what)
    {
        lock (told) if (!told.Add(text + string.Join('\n', what))) return;
        log.Notification(text, what);
    }

    static string Caller() => new StackTrace().GetFrames().Select(frame => frame.GetMethod()?.DeclaringType?.Assembly)
        .FirstOrDefault(from => from != null && !from.IsDynamic && from != typeof(OtherReaders).Assembly && from != typeof(SqliteConnection).Assembly && from != typeof(Harmony).Assembly
            && from.GetName().Name is { } name && !name.StartsWith("System", StringComparison.Ordinal) && !name.StartsWith("MonoMod", StringComparison.Ordinal))?.GetName().Name ?? "another mod";
}
