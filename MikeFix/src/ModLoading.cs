using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Util;
using Vintagestory.Client;
using Vintagestory.Common;
using Vintagestory.GameContent;

namespace MikeFix;

/// <summary>
/// Speeds up mod discovery/unpacking during world loading and avoids redundant loading-screen text redraws:
/// - Skips decoding modicon.png bitmaps when loading mods for a world (icons are only shown in the main-menu mod manager).
/// - Parallelizes LoadModInfos and Unpack across cores, and caches ZIP SHA-1 hashes by (path, mtime, length) so the
///   singleplayer client does not re-hash ~200 MB of mod zips the server just hashed.
/// - Avoids re-rasterizing the connecting screen's Cairo text texture every frame when the text has not changed.
/// </summary>
internal static class ModLoadingPatch
{
    static readonly ConcurrentDictionary<(string Path, long Ticks, long Length, string UnpackPath), string> unpackFolderCache = new();

    [ThreadStatic] static bool skipIcons;

    static readonly MethodInfo loadModInfo = AccessTools.Method(typeof(ModContainer), nameof(ModContainer.LoadModInfo));
    static readonly MethodInfo unpack = AccessTools.Method(typeof(ModContainer), nameof(ModContainer.Unpack));
    static readonly MethodInfo setNewText = AccessTools.Method(typeof(GuiElementDynamicText), nameof(GuiElementDynamicText.SetNewText),
        [typeof(string), typeof(bool), typeof(bool), typeof(bool)]);

    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ModLoader), nameof(ModLoader.LoadModInfos)),
            prefix: Mine(nameof(LoadModInfosPrefix)));
        harmony.Patch(loadModInfo,
            transpiler: Mine(nameof(SkipIconTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(ModLoader), nameof(ModLoader.LoadMods), [typeof(List<ModContainer>), typeof(IEnumerable<string>)]),
            prefix: Mine(nameof(LoadModsPrefix)));
        harmony.Patch(unpack,
            prefix: Mine(nameof(UnpackPrefix)), finalizer: Mine(nameof(OneAtATimeFinalizer)));
        harmony.Patch(AccessTools.Method(typeof(Lang), nameof(Lang.PreLoadModWorldConfig)),
            prefix: Mine(nameof(OneAtATimePrefix)), finalizer: Mine(nameof(OneAtATimeFinalizer)));
        harmony.Patch(AccessTools.PropertyGetter(typeof(ModLoader), nameof(ModLoader.Systems)),
            prefix: Mine(nameof(SystemsPrefix)));
        var connectScreen = AccessTools.TypeByName("Vintagestory.Client.GuiScreenConnectingToServer");
        if (connectScreen != null)
            harmony.Patch(AccessTools.Method(connectScreen, "updateScreenUI"),
                transpiler: Mine(nameof(ConnectScreenTextTranspiler)));
        harmony.Patch(AccessTools.Method(typeof(ModSystemBoatingSoundAndRatlineStamina), "Event_LevelFinalize"),
            prefix: Mine(nameof(DeferBoatSoundsPrefix)));
        harmony.Patch(AccessTools.Method(typeof(ModSystemBoatingSoundAndRatlineStamina), nameof(ModSystemBoatingSoundAndRatlineStamina.NowInMotion)),
            prefix: Mine(nameof(EnsureBoatSoundsPrefix)));
    }

    static readonly AccessTools.FieldRef<ModSystemBoatingSoundAndRatlineStamina, ICoreClientAPI?> boatCapiOf =
        AccessTools.FieldRefAccess<ModSystemBoatingSoundAndRatlineStamina, ICoreClientAPI?>("capi");
    static readonly Action<ModSystemBoatingSoundAndRatlineStamina> boatLevelFinalize =
        AccessTools.MethodDelegate<Action<ModSystemBoatingSoundAndRatlineStamina>>(AccessTools.Method(typeof(ModSystemBoatingSoundAndRatlineStamina), "Event_LevelFinalize"));
    [ThreadStatic] static bool loadingBoatSounds;

    /// <summary>
    /// ModSystemBoatingSoundAndRatlineStamina decodes raft-moving.ogg and raft-idle.ogg synchronously on the
    /// main thread during LevelFinalize, contending on csvorbis's global lock with background sound loading.
    /// Defer it until shortly after entering the world (or immediately if the player is already on a boat).
    /// </summary>
    static bool DeferBoatSoundsPrefix(ModSystemBoatingSoundAndRatlineStamina __instance)
    {
        if (loadingBoatSounds || !MF.Config.SpeedUpModLoading) return true;
        var capi = boatCapiOf(__instance);
        if (capi == null) return true;
        capi.Event.RegisterCallback(_ => EnsureBoatSounds(__instance), 3000);
        return false;
    }

    static void EnsureBoatSoundsPrefix(ModSystemBoatingSoundAndRatlineStamina __instance)
    {
        if (__instance.idleSound == null || __instance.travelSound == null) EnsureBoatSounds(__instance);
    }

    static void EnsureBoatSounds(ModSystemBoatingSoundAndRatlineStamina system)
    {
        if (system.idleSound != null && system.travelSound != null) return;
        loadingBoatSounds = true;
        try { boatLevelFinalize(system); }
        finally { loadingBoatSounds = false; }
    }

    static HarmonyMethod Mine(string name) => new(typeof(ModLoadingPatch), name);

    /// <summary>Avoid wrapping enabledSystems in a LINQ Select iterator on every GetModSystem&lt;T&gt;() call.</summary>
    static bool SystemsPrefix(List<ModSystem> ___enabledSystems, ref IEnumerable<ModSystem> __result)
    {
        if (!MF.Config.SpeedUpModLoading) return true;
        __result = ___enabledSystems;
        return false;
    }

    static readonly System.Func<ModLoader, List<ModContainer>> collectMods =
        AccessTools.MethodDelegate<System.Func<ModLoader, List<ModContainer>>>(AccessTools.Method(typeof(ModLoader), "CollectMods"));

    static bool LoadModInfosPrefix(ModLoader __instance, ICoreAPI? ___api, ModCompilationContext ___compilationContext, ref List<ModContainer> __result)
    {
        if (!MF.Config.SpeedUpModLoading) return true;
        var list = collectMods(__instance);
        bool inWorld = ___api != null;
        using var loader = new ModAssemblyLoader(__instance.ModSearchPaths, list);

        // ZIP/Folder mods only read their own files and never touch the compilation context or assembly loader.
        var parallel = new List<ModContainer>(list.Count);
        var serial = new List<ModContainer>();
        foreach (var mod in list)
        {
            if (mod.SourceType is EnumModSourceType.ZIP or EnumModSourceType.Folder) parallel.Add(mod);
            else serial.Add(mod);
        }

        Threads.For(parallel.Count, i =>
        {
            bool prev = skipIcons;
            skipIcons = inWorld;
            try { parallel[i].LoadModInfo(___compilationContext, loader); }
            finally { skipIcons = prev; }
        }, () =>
        {
            bool prev = skipIcons;
            skipIcons = inWorld;
            try { foreach (var mod in serial) mod.LoadModInfo(___compilationContext, loader); }
            finally { skipIcons = prev; }
        });

        __result = list;
        return false;
    }

    /// <summary>Replace `new BitmapExternal(file)` in LoadModInfo with a helper that returns null when icons aren't needed. Those of zips are still decoded.</summary>
    static IEnumerable<CodeInstruction> SkipIconTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var ctorFile = AccessTools.Constructor(typeof(BitmapExternal), [typeof(string), typeof(ILogger)]);
        var replFile = AccessTools.Method(typeof(ModLoadingPatch), nameof(CreateIconFromFile));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (ins.opcode == OpCodes.Newobj && Equals(ins.operand, ctorFile))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, replFile).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced == 0) throw new InvalidOperationException("no BitmapExternal constructor calls found in LoadModInfo");
    }

    static BitmapExternal? CreateIconFromFile(string path, ILogger logger) =>
        skipIcons ? null : new BitmapExternal(path, logger);

    /// <summary>Pre-compute ZIP unpack folders in parallel before ModLoader.LoadMods runs Unpack sequentially.</summary>
    static void LoadModsPrefix(ModLoader __instance, ICoreAPI? ___api, List<ModContainer> mods)
    {
        if (___api != null) SessionRelease.Started(); // before any mod's own code runs for the new world
        if (!MF.Config.SpeedUpModLoading || mods == null) return;
        var zips = mods.Where(m => m.Enabled && m.SourceType == EnumModSourceType.ZIP && m.SourceFiles.Count == 0 && m.AssemblyFiles.Count == 0).ToArray();
        if (zips.Length <= 1) return;
        string unpackPath = __instance.UnpackPath;
        Threads.For(zips.Length, i => ResolveZipFolder(zips[i], unpackPath));
    }

    static readonly AccessTools.FieldRef<ModContainer, string?> folderPathOf =
        AccessTools.FieldRefAccess<ModContainer, string?>("<FolderPath>k__BackingField");

    static string? ResolveZipFolder(ModContainer mod, string unpackPath)
    {
        try
        {
            var info = new FileInfo(mod.SourcePath);
            if (!info.Exists) return null;
            var key = (mod.SourcePath, info.LastWriteTimeUtc.Ticks, info.Length, unpackPath);
            if (unpackFolderCache.TryGetValue(key, out var cached) && Directory.Exists(cached)) return cached;

            using var sha1 = SHA1.Create();
            using var stream = File.OpenRead(mod.SourcePath);
            byte[] hash = sha1.ComputeHash(stream);
            var sb = new StringBuilder(12);
            for (int i = 0; i < 6 && i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            string folder = Path.Combine(unpackPath, mod.FileName + "_" + sb);
            if (Directory.Exists(folder)) unpackFolderCache[key] = folder;
            return folder;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// When a ZIP mod's unpacked folder is already cached and present on disk, set FolderPath and scan files
    /// directly without re-reading and SHA1-hashing the whole ZIP again.
    /// </summary>
    static bool UnpackPrefix(ModContainer __instance, string unpackPath, out bool __state)
    {
        __state = false;
        if (SetUnpacked(__instance, unpackPath)) return false;
        OneAtATimePrefix(out __state);
        return true;
    }

    static readonly object oneAtATime = new();

    /// <summary>
    /// For what the game does while it reads a mod that has a worldconfig.json: it works out the name of the folder with one hasher for
    /// all mods and adds texts to one table, as it reads them one after the other. Two at once could make a mod fail to load.
    /// </summary>
    static void OneAtATimePrefix(out bool __state)
    {
        __state = false;
        Monitor.Enter(oneAtATime, ref __state);
    }

    static void OneAtATimeFinalizer(bool __state)
    {
        if (__state) Monitor.Exit(oneAtATime);
    }

    /// <summary>False if the game has to do it.</summary>
    static bool SetUnpacked(ModContainer __instance, string unpackPath)
    {
        if (!MF.Config.SpeedUpModLoading || !__instance.Enabled || __instance.SourceFiles.Count > 0 || __instance.AssemblyFiles.Count > 0)
            return false;
        if (__instance.SourceType != EnumModSourceType.ZIP) return false;

        var info = new FileInfo(__instance.SourcePath);
        if (!info.Exists) return false;
        var key = (__instance.SourcePath, info.LastWriteTimeUtc.Ticks, info.Length, unpackPath);
        if (!unpackFolderCache.TryGetValue(key, out var folder) || !Directory.Exists(folder))
        {
            // Compute hash once and remember if already unpacked on disk; otherwise let vanilla extract it.
            folder = ResolveZipFolder(__instance, unpackPath);
            if (folder == null || !Directory.Exists(folder)) return false;
        }

        if (HasMisplacedCode(folder)) return false;

        folderPathOf(__instance) = folder;
        // Scan only root-level DLLs and src/*.cs (matching vanilla Unpack's EnumerateModFiles logic without touching assets/).
        string ignorePath = Path.Combine(folder, ".ignore");
        IgnoreFile? ignore = File.Exists(ignorePath) ? new IgnoreFile(ignorePath, folder) : null;
        ScanModRoot(__instance, folder, ignore);
        return true;
    }

    /// <summary>The game refuses a mod with code in other folders than these. Then it should say so itself. Assets are left out: that is most of the files.</summary>
    internal static bool HasMisplacedCode(string folder) => Directory.EnumerateDirectories(folder)
        .Where(d => Path.GetFileName(d) is not ("assets" or "src" or "native" or ".git"))
        .SelectMany(ModContainer.EnumerateModFiles)
        .Any(f => Path.GetExtension(f).ToLowerInvariant() is ".cs" or ".dll");

    static void ScanModRoot(ModContainer mod, string folder, IgnoreFile? ignore)
    {
        foreach (string file in Directory.EnumerateFiles(folder))
        {
            if (ignore != null && !ignore.Available(file)) continue;
            string ext = Path.GetExtension(file);
            if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)) mod.AssemblyFiles.Add(file);
            else if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase))
            {
                mod.Logger.Error("File '{0}' is not in the 'src/' subfolder.", Path.GetFileName(file));
                mod.SetError(ModError.Loading);
                return;
            }
        }
        string srcDir = Path.Combine(folder, "src");
        if (Directory.Exists(srcDir))
        {
            foreach (string file in ModContainer.EnumerateModFiles(srcDir))
            {
                if (ignore != null && !ignore.Available(file)) continue;
                string ext = Path.GetExtension(file);
                if (ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)) mod.SourceFiles.Add(file);
                else if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    mod.Logger.Error("File '{0}' is not in the mod's root folder. Won't load this mod. If you need to ship unmanaged dlls, put them in the native/ folder.", Path.GetFileName(file));
                    mod.SetError(ModError.Loading);
                    return;
                }
            }
        }
    }

    /// <summary>Skip Cairo text re-rendering in GuiScreenConnectingToServer.updateScreenUI when text didn't change.</summary>
    static IEnumerable<CodeInstruction> ConnectScreenTextTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var replacement = AccessTools.Method(typeof(ModLoadingPatch), nameof(SetNewTextIfChanged));
        int replaced = 0;
        foreach (var ins in instructions)
        {
            if (Equals(ins.operand, setNewText))
            {
                replaced++;
                yield return new CodeInstruction(OpCodes.Call, replacement).WithLabels(ins.labels).WithBlocks(ins.blocks);
            }
            else yield return ins;
        }
        if (replaced == 0) throw new InvalidOperationException("no SetNewText call found in updateScreenUI");
    }

    static void SetNewTextIfChanged(GuiElementDynamicText element, string text, bool autoHeight, bool forceRedraw, bool async)
    {
        if (MF.Config.SpeedUpModLoading && !forceRedraw && string.Equals(element.GetText(), text, StringComparison.Ordinal)) return;
        element.SetNewText(text, autoHeight, forceRedraw, async);
    }
}
