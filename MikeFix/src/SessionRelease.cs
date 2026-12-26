using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Server;

namespace MikeFix;

/// <summary>
/// Lets a world session that has been left be garbage collected, by cutting the references that
/// outlive it. Works from this mod's own Start/Dispose, not from Harmony patches: some mods remove
/// every Harmony patch in the process when a world closes, so a patch cannot be relied on there.
///
/// Loggers can outlive a session (the client logger is process-wide; a mod's static field can
/// hold a server logger). The session's ModSystems subscribe to their EntryAdded event
/// (vanilla ErrorReporter does), which keeps the session alive through the logger.
///
/// This is done a few seconds after the server has stopped, so never while it still saves the world. A new session uses
/// new ModSystem instances, so nothing it uses is touched. The static fields of mods
/// (<see cref="StaticSweeper"/>) are shared with the next session, so clearing them ends for good as soon as one starts.
/// </summary>
internal sealed class SessionRelease
{
    const int DelayMs = 10_000;

    /// <summary>When to look again if a closed world is still in memory after the first clean-up.</summary>
    static readonly int[] retryAfterMs = [10_000, 30_000];

    /// <summary>Only with the mods' static fields cleared: otherwise it is most likely one of those that holds on to the world.</summary>
    internal static int[] Retries(MikeFixConfig config) => config.ClearStaleStaticReferences ? retryAfterMs : [];

    static int sessions, closing;

    /// <summary>The server in this process, if there is one: it saves the world after it has disposed the mods.</summary>
    static WeakReference<ServerMain>? localServer;

    public static void ServerStarted(ICoreAPI api) =>
        localServer = api.World is ServerMain server ? new WeakReference<ServerMain>(server) : null;

    static bool Stopped(WeakReference<ServerMain>? server) => server == null || !server.TryGetTarget(out var s) || s.DidExit();

    /// <summary>The clean-up empties static collections of mods, which their blocks may still need to be saved.</summary>
    internal static async Task WaitUntil(System.Func<bool> stopped, int pollMs, int thenMs)
    {
        while (!stopped()) await Task.Delay(pollMs);
        await Task.Delay(thenMs);
    }
    static readonly List<WeakReference> closedWorlds = [];

    /// <summary>Held while something of a mod is cleared.</summary>
    static readonly object clearing = new();

    /// <summary>Call when a side of a world starts. Once this returns, nothing is cleared for the one before any more.</summary>
    public static void Started()
    {
        lock (clearing) sessions++;
    }

    /// <summary>Clears something of a mod, unless another world has started since. False if one has.</summary>
    internal static bool ClearFor(int session, Action clear)
    {
        lock (clearing)
        {
            if (sessions != session) return false;
            clear();
            return true;
        }
    }

    internal static int Session => Volatile.Read(ref sessions);

    /// <summary>The server of this side's own world. By the time the client is left, another world may have started.</summary>
    WeakReference<ServerMain>? server;

    /// <summary>Call from Start.</summary>
    public void Capture(ICoreAPI api) => server = api.World is ServerMain own ? new(own) : localServer;

    /// <summary>Call from Dispose. Schedules the release, then (optionally) a heap compaction.</summary>
    public void Schedule(ICoreAPI api, ILogger log, bool compactAfter)
    {
        var side = api.Side;
        var sessionSystems = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var modAssemblies = new HashSet<Assembly>();
        var loggers = new List<ILogger>();
        try
        {
            var leaveAlone = new HashSet<string>(MF.Config.LeaveAloneModIds ?? [], StringComparer.OrdinalIgnoreCase);
            var systems = api.ModLoader.Systems.Where(s => !leaveAlone.Contains(s.Mod?.Info?.ModID ?? "")).ToList();
            foreach (var s in systems) sessionSystems.Add(s);
            sessionSystems.Add(api);
            if (api.World != null) sessionSystems.Add(api.World);
            if (MF.Config.ClearStaleStaticReferences)
            {
                foreach (var sys in systems) modAssemblies.Add(sys.GetType().Assembly);
                // An assembly shared with a left-alone mod is skipped too.
                foreach (var sys in api.ModLoader.Systems.Except(systems)) modAssemblies.Remove(sys.GetType().Assembly);
            }
            if (MF.Config.DetachOldLogWatchers)
            {
                if (api.World?.Logger != null) loggers.Add(api.World.Logger);
                foreach (var mod in api.ModLoader.Mods) if (mod?.Logger != null) loggers.Add(mod.Logger);
            }
        }
        catch (Exception e)
        {
            Log(log, l => l.Warning("[{0}] Could not list the closing session's systems: {1}", side, e.Message));
        }
        // The compaction log must not be the closing session's ModLogger (it holds that session).
        ILogger? compactLog = MF.MenuLog ?? (MenuLogger.ParentOf(log) is { } parent ? new MenuLogger(parent) : null);
        var pending = new Pending(sessionSystems, modAssemblies, loggers, log, side, Session);
        int session = Session;
        Interlocked.Increment(ref closing);
        var server = this.server;
        var retries = Retries(MF.Config);
        // Tracked until it is really gone, not only until nothing but a finalizer leads to it.
        if (api.World != null) lock (closedWorlds) closedWorlds.Add(new WeakReference(api.World, trackResurrection: true));

        Task.Run(async () =>
        {
            await WaitUntil(() => Stopped(server), 500, DelayMs);
            // Take the closed session's objects out of this closure, use them, then drop them, so
            // nothing here keeps that session alive while the heap is compacted below.
            var work = pending;
            pending = null;
            if (work == null) return;
            // Both sides get here at the same time, and look through the same mods.
            try { lock (releasing) Release(work); }
            finally { work.Drop(); }
            work = null;
            // The server and the client lead to each other, so nothing is freed before both have been released.
            if (Interlocked.Decrement(ref closing) > 0 || !compactAfter || compactLog == null) return;
            // Somebody who has gone straight into the next world must not be held up for seconds there. That one cleans up once it has loaded.
            if (Volatile.Read(ref sessions) != session) return;
            HeapCompactor.CompactFully("left world", compactLog);
            foreach (int wait in retries)
            {
                if (StillInMemory() == 0) return;
                await Task.Delay(wait);
                if (Volatile.Read(ref sessions) != session) return;
                HeapCompactor.CompactFully("left world, tried again", compactLog);
            }
            if (StillInMemory() is > 0 and var left) compactLog.Notification("{0} sides of closed worlds are still in memory", left);
        });
    }

    static int StillInMemory()
    {
        lock (closedWorlds)
        {
            closedWorlds.RemoveAll(w => !w.IsAlive);
            return closedWorlds.Count;
        }
    }

    /// <summary>Everything the delayed release needs from the closed session.</summary>
    sealed class Pending(HashSet<object> sessionSystems, HashSet<Assembly> modAssemblies, List<ILogger> loggers, ILogger? log, EnumAppSide side, int session)
    {
        public HashSet<object> SessionSystems = sessionSystems;
        public HashSet<Assembly> ModAssemblies = modAssemblies;
        public List<ILogger> Loggers = loggers;
        public ILogger? Log = log;
        public readonly EnumAppSide Side = side;
        public readonly int Session = session;

        public void Drop()
        {
            SessionSystems.Clear();
            ModAssemblies.Clear();
            Loggers.Clear();
            Log = null;
        }
    }

    static readonly object releasing = new();

    static void Release(Pending work)
    {
        var log = work.Log!;
        var side = work.Side;
        int watchers = 0;
        foreach (var logger in work.Loggers.Distinct())
        {
            try { watchers += DetachWatchers(logger, work.SessionSystems); }
            catch (Exception e) { Log(log, l => l.Warning("Could not detach log watchers: {0}", e.Message)); }
        }
        var cleared = new List<string>();
        long sweepMs = 0;
        if (work.ModAssemblies.Count > 0)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { StaticSweeper.Sweep(work.ModAssemblies, work.SessionSystems, cleared, clear => ClearFor(work.Session, clear)); }
            catch (Exception e) { Log(log, l => l.Warning("Static field cleanup failed: {0}", e)); }
            sweepMs = sw.ElapsedMilliseconds;
        }
        Log(log, l => l.Notification("[{0}] Released the closed world session: detached {1} log watchers, cleared {2} static fields (searched in {3} ms)",
            side, watchers, cleared.Count, sweepMs));
        if (cleared.Count > 0) Log(log, l => l.Notification("[{0}] Cleared static fields: {1}", side, string.Join(", ", cleared)));
    }

    static readonly FieldInfo? entryAddedField = typeof(LoggerBase).GetField("EntryAdded", BindingFlags.NonPublic | BindingFlags.Instance);

    static int DetachWatchers(ILogger logger, HashSet<object> sessionSystems)
    {
        if (logger is not LoggerBase || entryAddedField?.GetValue(logger) is not Delegate list) return 0;
        int n = 0;
        foreach (var d in list.GetInvocationList())
        {
            if (d.Target != null && sessionSystems.Contains(d.Target) && d is LogEntryDelegate watcher)
            {
                logger.EntryAdded -= watcher;
                n++;
            }
        }
        return n;
    }

    /// <summary>The closing session's logger may already be disposed; prefer the client's, never throw.</summary>
    static void Log(ILogger fallback, Action<ILogger> write)
    {
        try { write(MF.MenuLog ?? fallback); } catch { }
    }
}

/// <summary>
/// Clears static fields in mod assemblies that still lead to a closed session: its API, world or
/// one of its mod systems. Each static field's value is searched breadth-first through instance
/// fields, arrays and delegates (e.g. a static WorldInteraction[] whose matcher lambda captured the
/// API, or a static ModLogger whose mod container lists the session's systems).
/// What is cleared: a collection loses only the entries that lead to the session, since a mod may fill it once for all
/// worlds. One that single entries can't be taken out of is emptied if all of them do. A delegate loses only the handlers
/// that lead to the session, anything else is set to null.
/// Types whose static constructor hasn't run are left alone: they hold nothing yet, and it might fail without a world.
/// Vanilla assemblies, this mod, mods in LeaveAloneModIds and constant fields are left alone;
/// readonly fields are only emptied when they hold a collection.
/// The search never enters process-wide engine objects (screen manager, platform, client logger),
/// so a mod's static reference to one of those is never cleared.
/// </summary>
internal static class StaticSweeper
{
    static readonly HashSet<string> skipAssemblies = ["VSSurvivalMod", "VSEssentials", "VSCreativeMod", "MikeFix"];

    /// <summary>Process-wide engine objects: never searched through and never cleared.</summary>
    static readonly string[] stopTypeNames =
    [
        "Vintagestory.Client.ScreenManager",
        "Vintagestory.Client.NoObf.ClientPlatformAbstract",
        "Vintagestory.Client.ClientProgram",
        "Vintagestory.ClientLogger",
    ];

    const int MaxDepth = 12;
    const int MaxObjectsPerField = 200_000;
    const int MaxRounds = 3;
    static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(30);

    const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
    const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <param name="clear">Does what it is given, or returns false if nothing may be cleared any more.</param>
    public static void Sweep(IEnumerable<Assembly> assemblies, HashSet<object> session, List<string> cleared, System.Func<Action, bool> clear)
    {
        var search = new Search(session);
        var roots = RootFields(assemblies);
        // Two static fields can share one path to the session: after the first is cleared the
        // second is found on the next round.
        for (int round = 0; round < MaxRounds && !search.OutOfTime; round++)
        {
            int before = cleared.Count;
            foreach (var f in roots)
            {
                if (search.OutOfTime) break;
                bool goOn = true;
                try
                {
                    if (StaticConstructors.MayHaveRun(f.DeclaringType!)) goOn = SweepField(f, search, cleared, clear);
                }
                catch { }
                if (!goOn)
                {
                    cleared.Add("(stopped, because another world is starting)");
                    return;
                }
            }
            if (cleared.Count == before) break;
        }
        if (search.OutOfTime) cleared.Add($"(stopped after {TimeBudget.TotalSeconds:0} s, search incomplete)");
    }

    static List<FieldInfo> RootFields(IEnumerable<Assembly> assemblies)
    {
        var roots = new List<FieldInfo>();
        foreach (var asm in assemblies)
        {
            if (asm.IsDynamic || skipAssemblies.Contains(asm.GetName().Name ?? "")) continue;
            Type?[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types; }
            catch { continue; }
            foreach (var type in types)
            {
                // Any reflection call here can throw when a type refers to an optional mod that
                // isn't installed (e.g. a ConfigLib integration); skip that type or field only.
                try
                {
                    if (type == null || type.ContainsGenericParameters) continue;
                    foreach (var f in type.GetFields(StaticFields))
                    {
                        try
                        {
                            if (f.IsLiteral || f.FieldType.IsValueType || f.FieldType.IsPointer || f.FieldType == typeof(string)) continue;
                            roots.Add(f);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        return roots;
    }

    /// <summary>False if nothing may be cleared any more.</summary>
    static bool SweepField(FieldInfo f, Search search, List<string> cleared, System.Func<Action, bool> clear)
    {
        var value = f.GetValue(null);
        if (value == null || search.IsStop(value)) return true;
        string name = $"{f.DeclaringType?.FullName}.{f.Name}";

        if (value is Delegate d)
        {
            if (f.IsInitOnly) return true;
            var old = d.GetInvocationList().Where(h => h.Target != null && search.Reaches(h.Target) >= 0).ToList();
            if (old.Count == 0) return true;
            return clear(() =>
            {
                // Read again: one may have been added during the search.
                f.SetValue(null, old.Aggregate((Delegate?)f.GetValue(null), Delegate.Remove));
                cleared.Add($"{name} (handlers)");
            });
        }

        if (value is not Array && ClearMethod(value.GetType()) is { } empty)
        {
            if (search.Reaches(value) < 0) return true;
            int all = 0;
            var old = new List<object>();
            // A dictionary gives pairs here.
            foreach (var entry in (IEnumerable)value)
            {
                all++;
                if (entry != null && search.Reaches(entry) >= 0) old.Add(entry);
            }
            if (old.Count == 0 || Remover(value) is null && old.Count < all) return true;
            return clear(() =>
            {
                if (old.Count == all) empty.Invoke(value, null);
                else foreach (var entry in old) Remover(value)!(entry);
                cleared.Add($"{name} ({old.Count} of {all} entries)");
            });
        }

        if (f.IsInitOnly) return true;
        int depth = search.Reaches(value);
        if (depth < 0) return true;
        return clear(() =>
        {
            if (!ReferenceEquals(f.GetValue(null), value)) return; // set anew during the search
            f.SetValue(null, null);
            cleared.Add(depth == 0 ? name : $"{name} (depth {depth})");
        });
    }

    /// <summary>What takes one entry out of this collection, or null if that can't be done.</summary>
    static Action<object>? Remover(object collection)
    {
        if (collection is IDictionary dictionary)
        {
            return dictionary.IsReadOnly ? null : entry => dictionary.Remove(entry.GetType().GetProperty("Key")!.GetValue(entry)!);
        }
        if (collection is IList list)
        {
            return list.IsReadOnly || list.IsFixedSize ? null : entry =>
            {
                // Itself, not one that is merely equal to it.
                for (int i = 0; i < list.Count; i++)
                {
                    if (!ReferenceEquals(list[i], entry)) continue;
                    list.RemoveAt(i);
                    return;
                }
                list.Remove(entry);
            };
        }
        foreach (var type in collection.GetType().GetInterfaces())
        {
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(ICollection<>)) continue;
            var remove = type.GetMethod("Remove")!;
            return entry => remove.Invoke(collection, [entry]);
        }
        return null;
    }

    static readonly Dictionary<Type, MethodInfo?> clearMethods = [];

    /// <summary>A public parameterless Clear() on a mutable collection, or null.</summary>
    static MethodInfo? ClearMethod(Type t)
    {
        if (clearMethods.TryGetValue(t, out var m)) return m;
        m = null;
        if (typeof(IEnumerable).IsAssignableFrom(t) && !t.IsArray)
        {
            m = t.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public, Type.EmptyTypes);
            if (m != null && m.ReturnType != typeof(void)) m = null;
        }
        clearMethods[t] = m;
        return m;
    }

    /// <summary>
    /// Breadth-first reachability from an object to the session set. Objects whose search finished
    /// without hitting a limit are remembered as clean, so later fields that share them are fast.
    /// </summary>
    sealed class Search(HashSet<object> session)
    {
        readonly HashSet<object> clean = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<Type, FieldInfo[]> fieldCache = [];
        readonly Dictionary<Type, bool> stopCache = [];
        readonly Type?[] stopTypes = stopTypeNames.Select(FindType).ToArray();
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();

        public bool OutOfTime => clock.Elapsed > TimeBudget;

        /// <summary>Depth at which the session was reached (0 = the object itself), or -1.</summary>
        public int Reaches(object start)
        {
            if (session.Contains(start)) return 0;
            if (clean.Contains(start) || IsStop(start)) return -1;
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance) { start };
            var level = new List<object> { start };
            bool truncated = false;
            for (int depth = 1; level.Count > 0; depth++)
            {
                if (depth > MaxDepth || seen.Count > MaxObjectsPerField || OutOfTime) { truncated = true; break; }
                var next = new List<object>();
                int hit = -1;
                foreach (var o in level)
                {
                    Expand(o, child =>
                    {
                        if (hit >= 0 || child == null) return;
                        if (session.Contains(child)) { hit = depth; return; }
                        if (clean.Contains(child) || IsStop(child) || !seen.Add(child)) return;
                        next.Add(child);
                    });
                    if (hit >= 0) return hit;
                }
                level = next;
            }
            if (!truncated) clean.UnionWith(seen);
            return -1;
        }

        /// <summary>Calls visit for every reference-type object directly held by o (value types are opened inline).</summary>
        void Expand(object o, Action<object?> visit)
        {
            var t = o.GetType();
            if (o is Array arr)
            {
                var et = t.GetElementType()!;
                if (et.IsPrimitive || et.IsEnum || et.IsPointer || et == typeof(string)) return;
                foreach (var e in arr)
                {
                    if (e == null) continue;
                    if (e.GetType().IsValueType) ExpandValue(e, visit, 0); else visit(e);
                }
                return;
            }
            foreach (var f in Fields(t))
            {
                object? v;
                try { v = f.GetValue(o); } catch { continue; }
                if (v == null) continue;
                if (v.GetType().IsValueType) ExpandValue(v, visit, 0); else visit(v);
            }
        }

        void ExpandValue(object boxed, Action<object?> visit, int nesting)
        {
            if (nesting > 4) return;
            foreach (var f in Fields(boxed.GetType()))
            {
                object? v;
                try { v = f.GetValue(boxed); } catch { continue; }
                if (v == null) continue;
                if (v.GetType().IsValueType) ExpandValue(v, visit, nesting + 1); else visit(v);
            }
        }

        /// <summary>Reference-holding instance fields of t and its base types.</summary>
        FieldInfo[] Fields(Type t)
        {
            if (fieldCache.TryGetValue(t, out var fs)) return fs;
            var list = new List<FieldInfo>();
            if (!Skip(t))
            {
                for (var bt = t; bt != null && bt != typeof(object); bt = bt.BaseType)
                {
                    FieldInfo[] declared;
                    try { declared = bt.GetFields(InstanceFields); } catch { continue; }
                    foreach (var f in declared)
                    {
                        try
                        {
                            var ft = f.FieldType;
                            if (ft.IsPrimitive || ft.IsEnum || ft.IsPointer || ft == typeof(string) || ft.IsByRefLike) continue;
                            list.Add(f);
                        }
                        catch { }
                    }
                }
            }
            return fieldCache[t] = [.. list];
        }

        /// <summary>Types whose contents can't lead to a session: strings, reflection and threading internals.</summary>
        static bool Skip(Type t) =>
            t == typeof(string) || typeof(MemberInfo).IsAssignableFrom(t) || typeof(Assembly).IsAssignableFrom(t) ||
            typeof(Module).IsAssignableFrom(t) || typeof(System.Threading.Thread).IsAssignableFrom(t) ||
            t.Namespace?.StartsWith("System.Reflection") == true;

        public bool IsStop(object o)
        {
            var t = o.GetType();
            if (stopCache.TryGetValue(t, out var stop)) return stop;
            stop = stopTypes.Any(s => s != null && s.IsAssignableFrom(t));
            return stopCache[t] = stop;
        }

        static Type? FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { if (asm.GetType(fullName) is { } t) return t; } catch { }
            }
            return null;
        }
    }
}

/// <summary>Reading a static field runs the static constructor of its type, if that hasn't happened yet. This tells whether it has.</summary>
internal static class StaticConstructors
{
    static class Ran { public static readonly object Value = new(); }
    static class NotRan { public static readonly object Value = new(); }

    /// <summary>What .NET itself notes about a type. Null if this version of it keeps that differently.</summary>
    static readonly System.Func<IntPtr, bool>? hasRun = Find();

    static System.Func<IntPtr, bool>? Find()
    {
        try
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var table = typeof(object).Assembly.GetType("System.Runtime.CompilerServices.MethodTable")!;
            var auxiliary = table.GetField("AuxiliaryData", any)!;
            var inited = auxiliary.FieldType.GetElementType()!.GetProperty("IsClassInited", any)!.GetMethod!;
            var method = new DynamicMethod("mikefix_hasRun", typeof(bool), [typeof(IntPtr)], typeof(object).Module, skipVisibility: true);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, auxiliary);
            il.Emit(OpCodes.Call, inited);
            il.Emit(OpCodes.Ret);
            var found = method.CreateDelegate<System.Func<IntPtr, bool>>();
            GC.KeepAlive(Ran.Value);
            return found(typeof(Ran).TypeHandle.Value) && !found(typeof(NotRan).TypeHandle.Value) ? found : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>If in doubt, false for a type that has a static constructor.</summary>
    public static bool MayHaveRun(Type type) => type.TypeInitializer == null || hasRun?.Invoke(type.TypeHandle.Value) == true;
}

/// <summary>
/// Harmony's instance method UnpatchAll(string harmonyID = null) removes EVERY mod's patches when
/// called without an id. Some mods call it that way in Dispose meaning "remove mine" (seen in
/// FromGoldenCombs and OverhaulLib Legacy Compat), which silently breaks every mod that patches
/// once per game launch after a world is left. Scope such calls to the caller's own id.
/// </summary>
internal static class ScopedUnpatchAll
{
    public static void Apply(Harmony harmony)
    {
        var target = AccessTools.Method(typeof(Harmony), nameof(Harmony.UnpatchAll), [typeof(string)])
            ?? throw new MissingMethodException("Harmony.UnpatchAll(string)");
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(ScopedUnpatchAll), nameof(Prefix)));
    }

    /// <summary>Whether a mod's UnpatchAll() can't take our patches away.</summary>
    public static bool IsOn => MF.Config.ScopeGlobalUnpatchAll
        && Harmony.GetPatchInfo(AccessTools.Method(typeof(Harmony), nameof(Harmony.UnpatchAll), [typeof(string)]))?.Prefixes.Any(p => p.PatchMethod.DeclaringType == typeof(ScopedUnpatchAll)) == true;

    static void Prefix(Harmony __instance, ref string harmonyID)
    {
        if (harmonyID != null || !MF.Config.ScopeGlobalUnpatchAll) return;
        harmonyID = __instance.Id;
        try { MF.MenuLog?.Notification("Limited '{0}' UnpatchAll() to its own patches (without an id it removes every mod's patches)", __instance.Id); } catch { }
    }
}
