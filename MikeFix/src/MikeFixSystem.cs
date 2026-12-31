using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace MikeFix;

internal static class MF
{
    public static MikeFixConfig Config = new();

    /// <summary>
    /// Logs at the main menu, after a world has closed. Must not be the mod's own logger: a
    /// ModLogger holds its ModContainer, which lists that session's mod systems, so a static
    /// reference to it would keep the whole closed client session in memory.
    /// </summary>
    public static ILogger? MenuLog;
}

/// <summary>Adds this mod's prefix and writes to the process-wide client logger, which outlives sessions.</summary>
internal sealed class MenuLogger(ILogger processLogger) : LoggerBase
{
    protected override void LogImpl(EnumLogType logType, string format, params object[] args)
    {
        processLogger.Log(logType, "[mikefix] " + format, args);
    }

    /// <summary>The parent of a ModLogger (the client logger), or null if this isn't one.</summary>
    public static ILogger? ParentOf(ILogger modLogger)
    {
        try { return modLogger.GetType().GetProperty("Parent")?.GetValue(modLogger) as ILogger; }
        catch { return null; }
    }
}

public class MikeFixSystem : ModSystem
{
    const string ConfigFile = "mikefix.json";

    static readonly object patchLock = new();
    static Harmony? harmony;

    // Run StartPre before every other mod, so the patches are in place before assets are parsed.
    public override double ExecuteOrder() => 0;

    public override void StartPre(ICoreAPI api)
    {
        try
        {
            // In singleplayer both sides come through here, maybe at the same time.
            lock (patchLock) MF.Config = ConfigStore.Load(Path.Combine(GamePaths.ModConfig, ConfigFile),
                e => Mod.Logger.Warning("Could not write {0}, but its settings are used: {1}", ConfigFile, e.Message));
        }
        catch (Exception e)
        {
            Mod.Logger.Error("Could not read {0}, using defaults: {1}", ConfigFile, e.Message);
            MF.Config = new MikeFixConfig();
        }

        // In singleplayer the server comes through here too, and what it finds while loading is to be kept.
        if (api.Side == EnumAppSide.Server || api is ICoreClientAPI { IsSinglePlayer: false }) OtherMods.WorldStarts(api);
        else OtherMods.ClientJoins(api);
        if (api.Side == EnumAppSide.Client) PageLists.WorldStarts();
        SessionRelease.Started();
        if (api.Side == EnumAppSide.Client) SoundMemoryPatch.WorldStarts();

        // Before anything reads land: the game can't read a small world.
        if (api is ICoreServerAPI server) SmallWorlds.SmallWorldStart.Begin(server, Mod.Logger);

        bool dedicated = api is ICoreServerAPI { Server.IsDedicated: true };
        // The mod assembly is loaded once per process but StartPre runs per side and per session.
        lock (patchLock)
        {
            if (harmony == null)
            {
                harmony = new Harmony(Mod.Info.ModID);
                Patches.ApplyAll(harmony, Mod.Logger, dedicated);
            }
            else if (!Patches.AnyApplied(harmony))
            {
                // Another mod called UnpatchAll() without an id after the last world closed.
                Mod.Logger.Notification("Another mod removed every Harmony patch when the last world closed; re-applying ours");
                Patches.ApplyAll(harmony, Mod.Logger, dedicated);
            }
        }
    }

    readonly SessionRelease release = new();

    public override void Start(ICoreAPI api)
    {
        this.api = api;
        release.Capture(api);
    }

    public override void StartServerSide(ICoreServerAPI sapi)
    {
        CompatCommands.Add(sapi, Path.Combine(GamePaths.ModConfig, ConfigFile));
        ConfigCommands.Add(sapi, Path.Combine(GamePaths.ModConfig, ConfigFile));
        SessionRelease.ServerStarted(sapi);
        sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () =>
        {
            if (sapi.Server.IsDedicated || !MF.Config.ShareInBackground) AfterLoad(sapi);
            else sapi.Event.PlayerNowPlaying += ShareOnce;
            if (sapi.Server.IsDedicated && MF.Config.CompressJoinPacket)
            {
                JoinPacketPatch.StoreWhenBuilt(sapi, Mod.Logger, TimeSpan.FromSeconds(15));
            }
            if (Patches.IsOn(StructurePacking.Name)) packing = StructurePacking.Start(sapi, Mod.Logger);
            if (sapi.Server.IsDedicated) WarnOfMistakes();
            if (sapi.Server.IsDedicated) sapi.Event.RegisterGameTickListener(_ => StepAside.Write(Mod.Logger), StepAside.EveryMs); // in singleplayer, the client writes them all
            if (sapi.Server.IsDedicated) sapi.Event.RegisterGameTickListener(_ => FreedMemory.ReturnInBackground(Mod.Logger), FreedMemory.EveryMs);
            // In singleplayer the client compacts once both sides are loaded.
            if (sapi.Server.IsDedicated && MF.Config.CompactHeapAfterLoad)
            {
                HeapCompactor.Compact("server ready", Mod.Logger);
            }
        });
        if (!sapi.Server.IsDedicated && MF.Config.CompressJoinPacket) sapi.Event.PlayerNowPlaying += StoreJoinPacketOnce;

        void ShareOnce(IServerPlayer player)
        {
            sapi.Event.PlayerNowPlaying -= ShareOnce;
            AfterLoadInBackground(sapi);
        }

        // The local client reads the packet object while it loads, so wait until it is in the world.
        void StoreJoinPacketOnce(IServerPlayer player)
        {
            sapi.Event.PlayerNowPlaying -= StoreJoinPacketOnce;
            Task.Run(() => JoinPacketPatch.StoreWhenBuilt(sapi, Mod.Logger, TimeSpan.FromSeconds(15)));
        }
    }

    void WarnOfMistakes()
    {
        foreach (var mistake in OtherMods.Mistakes(MF.Config.IgnorePatchesFrom)) Mod.Logger.Warning("{0}", mistake);
    }

    public override void StartClientSide(ICoreClientAPI capi)
    {
        CompatCommands.Add(capi, Path.Combine(GamePaths.ModConfig, ConfigFile));
        ConfigCommands.Add(capi, Path.Combine(GamePaths.ModConfig, ConfigFile));
        capi.Event.LevelFinalize += WarnOfMistakes;
        if (MF.MenuLog == null && MenuLogger.ParentOf(Mod.Logger) is { } processLogger) MF.MenuLog = new MenuLogger(processLogger);
        lock (patchLock) HandbookPatch.ApplyToCulinaryArtillery(harmony!, capi, Mod.Logger);
        capi.Event.RegisterGameTickListener(_ => StepAside.Write(Mod.Logger), StepAside.EveryMs);
        capi.Event.RegisterGameTickListener(_ => SoundMemoryPatch.ReleaseUnused(), 60_000);
        capi.Event.RegisterGameTickListener(_ => FreedMemory.ReturnInBackground(Mod.Logger), FreedMemory.EveryMs);
        capi.Event.LeaveWorld += LazyPages.Stop; // a page still being built would keep the closed world in memory
        capi.Event.LevelFinalize += () =>
        {
            if (MF.Config.ShareInBackground) AfterLoadInBackground(capi);
            else AfterLoad(capi);
            capi.Event.RegisterCallback(FreeMenuMusic, 30_000);
            if (MF.Config.UnloadClientAssetsAfterLoad) AssetUnloader.Run(capi, Mod.Logger);
            if (MF.Config.CompactHeapAfterLoad)
            {
                capi.Event.RegisterCallback(CompactWhenShared, 5000);
            }
        };

        void FreeMenuMusic(float dt)
        {
            if (!MenuMusic.Free()) capi.Event.RegisterCallback(FreeMenuMusic, 10_000);
        }

        void CompactWhenShared(float dt)
        {
            if (Volatile.Read(ref sharing) > 0 || CreativeSearchPatch.Running) capi.Event.RegisterCallback(CompactWhenShared, 1000);
            else HeapCompactor.Compact("world loaded", Mod.Logger);
        }
    }

    /// <summary>How many sides are still being worked on in the background.</summary>
    static int sharing;

    /// <summary>
    /// The passes only read what they compare, and then point to an equal object instead, so the game can go
    /// on using either. If something is changed while it is being read, the rest of the pass is skipped.
    /// </summary>
    void AfterLoadInBackground(ICoreAPI api)
    {
        Interlocked.Increment(ref sharing);
        var thread = new Thread(() =>
        {
            try { AfterLoad(api); }
            catch (Exception e) { Mod.Logger.Warning("[{0}] Stopped sharing identical data: {1}", api.Side, e.Message); }
            finally { Interlocked.Decrement(ref sharing); }
        }) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "mikefix-sharing" };
        thread.Start();
    }

    void AfterLoad(ICoreAPI api)
    {
        ShapeLoadingPatch.Forget(api);
        ObjectCreationPatch.Forget();
        if (MF.Config.ShareIdenticalCollectibleAttributes) Step("attributes", () => AttributeSharing.Run(api, Mod.Logger));
        if (MF.Config.StripJsonLineInfo) Step("JSON line info", () => LineInfoStripper.StripCollectibles(api, Mod.Logger));
        if (MF.Config.ShareDisplaySelectionBoxes) Step("display boxes", () => DisplayBoxSharing.Run(api, Mod.Logger));
        if (MF.Config.ShareIdenticalStackAttributes) Step("stack attributes", () => StackAttributeSharing.Run(api, Mod.Logger));
        if (MF.Config.ShareIdenticalEntityBehaviors) Step("entity behaviors", () => EntityBehaviorSharing.Run(api, Mod.Logger));
        if (MF.Config.ShareIdenticalRecipeIngredients) Step("recipe ingredients", () => RecipeIngredientSharing.Run(api, Mod.Logger));
        // After the last step that changes recipes. In a Step, because if the search doesn't fit this version of the game, even calling it throws.
        if (MF.Config.PrepareCraftingIndex && Patches.IsOn(CraftingSearchPatch.Name) && !closed) Step("crafting index", () => CraftingSearchPatch.Prepare(api.World, part => api.Event.EnqueueMainThreadTask(() => { if (!closed) part(); }, "mikefix-crafting"),
            part => new Thread(() => part()) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "mikefix-crafting" }.Start()));
        if (MF.Config.ShrinkModIcons) Step("mod icons", () => ModIcons.Shrink(ModIcons.Collect(api), a => api.Event.EnqueueMainThreadTask(a, "mikefix-modicons"), Mod.Logger));
        // Leaving the world while this ran has already told the other side not to wait.
        bool expectOther = api is ICoreClientAPI capi ? capi.IsSinglePlayer : api is ICoreServerAPI { Server.IsDedicated: false };
        if (!closed) BothSides.Ready(api, expectOther, Mod.Logger, Step);
        if (closed) BothSides.Forget(api);

        void Step(string what, Action run)
        {
            try { run(); }
            catch (Exception e) { Mod.Logger.Warning("[{0}] Skipped {1}: {2}", api.Side, what, e); }
        }
    }

    public override void Dispose()
    {
        closed = true;
        packing?.Stop();
        ObjectCreationPatch.Forget(); // if loading was cancelled, some are left
        if (api != null)
        {
            BothSides.Forget(api);
            bool dedicated = api is ICoreServerAPI sapi && sapi.Server.IsDedicated;
            if (!dedicated)
            {
                release.Schedule(api, Mod.Logger, MF.Config.CompactHeapAfterLeavingWorld);
            }
        }
        base.Dispose();
    }

    ICoreAPI? api;
    volatile bool closed;
    StructurePacking? packing;
}
