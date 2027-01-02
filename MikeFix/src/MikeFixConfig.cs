using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MikeFix;

/// <summary>What a setting costs, which is how ModConfig/mikefix.json is sorted. One that fits two groups is in that of its biggest cost.</summary>
public enum Group
{
    /// <summary>Things are read or unpacked again when needed, or there is a short pause.</summary>
    SavesMemoryCostsCpu,
    /// <summary>Results are remembered instead of worked out again.</summary>
    SavesCpuCostsMemory,
    /// <summary>Finishes sooner because more cores are busy for a moment.</summary>
    UsesMoreCores,
    /// <summary>Leaves out work or copies nobody needs, at no real cost while playing.</summary>
    LessWork,
    /// <summary>Problems of the game and of mods.</summary>
    Fixes,
    /// <summary>Stopgaps for a mistake in the files of one mod. Each does nothing once that mod is fixed.</summary>
    ModRepairs,
    /// <summary>Changes how things look, for a higher frame rate.</summary>
    Graphics,
}

[AttributeUsage(AttributeTargets.Field)]
public sealed class GroupAttribute(Group group) : Attribute
{
    public Group Group { get; } = group;
}

/// <summary>
/// Stored in ModConfig/mikefix.json. Each feature can be switched off on its own,
/// so a problem can be traced to one feature by toggling it. Everything MikeFix changes needs a setting here.
/// </summary>
public class MikeFixConfig
{
    /// <summary>
    /// After the world has loaded, free the raw file bytes the client still holds for these
    /// asset categories. Unpatched assets are re-read from disk when needed; patched ones are kept.
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool UnloadClientAssetsAfterLoad = true;

    [Group(Group.SavesMemoryCostsCpu)]
    public string[] ClientAssetCategoriesToUnload = ["shapes", "blocktypes", "itemtypes", "entities", "patches", "recipes"];

    /// <summary>
    /// Run one compacting garbage collection a few seconds after the world has loaded, which
    /// returns load-time garbage and large-object fragmentation to the operating system.
    /// Causes one short pause.
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool CompactHeapAfterLoad = true;

    /// <summary>Same as above, shortly after leaving a world (at the main menu).</summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool CompactHeapAfterLeavingWorld = true;

    /// <summary>
    /// Drop block and item shapes once everything has been built from them. The game reads them again when
    /// needed. A mod that changes a shape while loading and expects to find it changed later would not.
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool UnloadShapesAfterLoad = true;

    /// <summary>
    /// Clutter in ruins, rubble and bookshelves keep a mesh of their own each, which is only needed while their chunk is being drawn.
    /// Drop it afterwards, and make it again from the one they share when the chunk is drawn the next time.
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool PutAwayClutterMeshes = true;

    /// <summary>
    /// Decode most sounds when they are first played instead of all of them after entering a world, and drop
    /// them again when they haven't been played for five minutes. Weather and block sounds always stay ready.
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool ReleaseUnusedSounds = true;

    /// <summary>Compress what only placing a structure needs once a structure of world generation has not been used for a minute, and bring it back when it is. The game keeps every one it has ever considered. The structures stay the same. Needs ScopeGlobalUnpatchAll.</summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool PackUnusedStructures = true;

    /// <summary>Give memory that was freed outside of .NET back to the system, after a clean-up and every five minutes. Only does something on Linux.</summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool ReturnFreedMemory = true;

    /// <summary>
    /// Video memory: the land is kept on the graphics card in pools of 10 MB or more, even for kinds of blocks of which there are only a few around. Let them start small, grow when needed,
    /// and shrink when they have been almost empty for ten seconds.
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool GrowMeshPools = false;

    /// <summary>
    /// Video memory: unloaded land leaves holes in those pools, which can make up half of them after some walking. Let the graphics card move the meshes in a pool together when that makes it
    /// half as large. Needs GrowMeshPools, and SSBOs (allowSSBOs in clientsettings.json, on by default).
    /// </summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool PackMeshPools = false;

    /// <summary>Video memory: don't keep the pictures for bloom and god rays while these effects are off.</summary>
    [Group(Group.SavesMemoryCostsCpu)]
    public bool SkipUnusedEffectBuffers = false;

    /// <summary>With optimizeRamMode 2, don't freeze for a memory clean-up at the moment the world is entered.</summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool SkipCompactionOnEntry = true;

    /// <summary>
    /// Look up which stacks fit each meal ingredient by item, instead of comparing every ingredient with
    /// every stack in the game. The handbook is empty until this is done.
    /// </summary>
    [Group(Group.SavesCpuCostsMemory)]
    [Ignorable("The handbook could show wrong ingredients.")]
    public bool SpeedUpHandbookRecipes = true;

    /// <summary>
    /// Look wildcard translations up by how they begin, instead of trying thousands of them for every
    /// block and item name. Speeds up the handbook the most, but also every other place that shows names.
    /// </summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool SpeedUpTranslations = true;

    /// <summary>
    /// Note once per world which stacks, recipes and creatures could be listed on which item's page, so
    /// opening a handbook page doesn't have to go through all of them.
    /// </summary>
    [Group(Group.SavesCpuCostsMemory)]
    [Ignorable("Pages of the handbook could miss entries.")]
    public bool NarrowHandbookPages = true;

    /// <summary>Use O(1) and prefix-indexed lookups in BlockList.Search and GameMain.SearchItems.</summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool SpeedUpBlockSearch = true;

    /// <summary>
    /// Remember what the next stage of a boat or waterwheel needs until the stage or the chosen wood or metal changes. The game goes through every block and item
    /// for it, about three times a second while an unfinished boat is in view.
    /// </summary>
    [Group(Group.SavesCpuCostsMemory)]
    [Ignorable("The help for building in stages could show the wrong materials.")]
    public bool RememberBuildingHelp = true;

    /// <summary>While generating new land, work out the ore veins of a column once instead of again for each of the 48 columns around it, and the noise of their outline once instead of for every vein. The land stays the same.</summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool RememberOreVeins = true;

    /// <summary>While generating new land, remember which columns a cave comes near, instead of following it again for each of the 120 columns around it, and only look at the blocks inside when digging it. The land stays the same.</summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool RememberCaves = true;

    /// <summary>
    /// Don't let the server's chunk thread keep a core busy while the chunks it has left can't be worked on. Off, because the
    /// garbage that thread makes also has .NET clean up more often: without it the game takes 0.6 to 0.9 GB more on average, and its rare clean-ups take longer.
    /// </summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool RestIdleChunkThread = false;

    /// <summary>
    /// Load block, item and entity types on all cores, and build each variant without first copying the
    /// JSON of all its siblings. Speeds up opening a world.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpTypeLoading = true;

    /// <summary>Create blocks and items that only use the game's own classes on all cores. Needs SpeedUpTypeLoading on the server.</summary>
    [Group(Group.UsesMoreCores)]
    public bool CreateInParallel = true;

    /// <summary>Avoid comparing every recipe with all others that use the same ingredient while loading.</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpRecipeLoading = true;

    /// <summary>Read block, item and entity shapes on all cores, and shelf shapes once instead of per variant.</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpShapeLoading = true;

    /// <summary>Parse the mods' JSON patches, and the files they change, on all cores.</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpJsonPatches = true;

    /// <summary>Describe blocks, items and recipes for the client on all cores. The client can't start loading before that is done.</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpAssetsPacket = true;

    /// <summary>Read the images of block, item and entity textures on eight threads instead of two.</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpAtlasImages = true;

    /// <summary>Skip mod icon decoding while loading a world, parallelize mod discovery/unpacking, and avoid redundant loading screen redraws.</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpModLoading = true;

    /// <summary>Cache repeated full-world scans and parallelize asset finalizers in slow mods (Food Shelves, Purposeful Storage, Posts and Beams, Butchering, A Culinary Artillery, Attribute Rendering Library).</summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpModLoadingHooks = true;

    /// <summary>Collect the blocks and light of new chunks, and find their visible faces, on several cores. Everything mods add to a chunk still happens on the game's thread.</summary>
    [Group(Group.UsesMoreCores)]
    public bool PrepareChunkMeshesInParallel = true;

    /// <summary>
    /// While generating new land, work out where there is rock, air and water on several cores, looking only at the landforms near a column, and write
    /// the blocks all at once instead of one by one. The land stays the same, also with Terra Prety 7.11.1. With another version of it, the game does this alone.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpTerrainGeneration = true;

    /// <summary>
    /// With Terra Prety 7.11.1: work out its maps of oceans, landforms and coasts on several cores, and each value once instead of up to a dozen times. The maps stay the same.
    /// Also keeps only the last 256 coast maps in memory; the mod keeps all of them. With another version of it, the mod does this alone.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpTerraPretyMaps = true;

    /// <summary>
    /// While generating new land, work out the maps of ores and rock layers that the game makes for each new region on several cores, and the larger ones of its other noise maps, too.
    /// The maps stay the same.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpMapRegionNoise = true;

    /// <summary>
    /// While generating new land, work out on several cores which kind of rock lies how deep, and change the blocks of a chunk all at once instead of one by one. The land stays the same.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpRockStrata = true;

    /// <summary>
    /// While generating new land, put soil, sand, lake beds and tall grass on it with less work: the noise for that is worked out on several cores, and nothing is worked out that isn't used. The land
    /// stays the same, also with Terra Prety 7.11.1. With another version of it, the game does this alone.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SpeedUpBlockLayers = true;

    /// <summary>Pack the map regions for the save file on all cores. The server stands still for that in every autosave.</summary>
    [Group(Group.UsesMoreCores)]
    public bool PackRegionsOnAllCores = true;

    /// <summary>For players, also on somebody else's server: share identical data in the background once the world is entered, not while loading. A dedicated server does it before it opens.</summary>
    [Group(Group.UsesMoreCores)]
    public bool ShareInBackground = true;

    /// <summary>Before saving, look every millisecond whether the server's other threads have stopped, not only every ten.</summary>
    [Group(Group.LessWork)]
    public bool NoticePauseSooner = true;

    /// <summary>
    /// Allows worlds to be made smaller, with the command /smallworld. Off: no world is, also not one that was to be made smaller at its next start. One that is small already opens either
    /// way, since the game can't open it without MikeFix, and can always be made a normal one again.
    /// </summary>
    [Group(Group.LessWork)]
    public bool SmallWorlds = false;

    /// <summary>On a Mac, small worlds have not been tested yet. Off: no world is made smaller there, and a small one stays closed, untouched.</summary>
    [Group(Group.LessWork)]
    public bool SmallWorldsOnMac = false;

    /// <summary>
    /// While a small world is open, keeps 64 MB beside it for the last saves, and tells players when the disk gets full. If it is full, that room is given up
    /// and the server stops. Off: saves wait in memory then, and the server stops after a minute.
    /// </summary>
    [Group(Group.LessWork)]
    public bool SmallWorldWatchDisk = true;

    /// <summary>
    /// Mods that read the save file themselves, such as GhostChunks, find the land of an open small world there as in a normal one. They can't change it. Off: the file stays locked for them, and what they
    /// do with it doesn't work.
    /// </summary>
    [Group(Group.LessWork)]
    public bool SmallWorldReadableByMods = true;

    /// <summary>
    /// Packs land that isn't in use while a small world is open, on a thread of its own. Off: what is saved from then on stays as large as the game makes it, until this is on again. What is
    /// packed already stays packed.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SmallWorldPackInBackground = true;

    /// <summary>
    /// Unpacks queued land of a small world on up to four threads ahead of time, so that it is ready when the game reads it. Off: each column is
    /// unpacked when the game reads it.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SmallWorldUnpackAhead = true;

    /// <summary>
    /// Makes a checked copy of an open small world every so often, on a thread of its own while the game goes on. Worlds in the format of the game are left to the game.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool SmallWorldBackups = true;

    /// <summary>Only if something has changed since the last one.</summary>
    [Group(Group.UsesMoreCores)]
    public int SmallWorldBackupEveryMinutes = 60;

    /// <summary>So many of the newest backups stay. The newest one always does.</summary>
    [Group(Group.UsesMoreCores)]
    public int SmallWorldBackupKeepNewest = 1;

    /// <summary>Besides those, the last backup of each of so many days with backups stays.</summary>
    [Group(Group.UsesMoreCores)]
    public int SmallWorldBackupKeepDays = 0;

    /// <summary>Best on another disk, and another one for each server. Empty: the folder MikeFix in the game's own folder for backups.</summary>
    [Group(Group.UsesMoreCores)]
    public string SmallWorldBackupFolder = "";

    /// <summary>
    /// The handbook behavior on every block and item builds its own hidden smelting inventory.
    /// Use one shared inventory per side instead.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareHandbookDummyInventory = true;

    /// <summary>
    /// Don't keep the line/column records Newtonsoft attaches to every parsed JSON value.
    /// They are only used in some error messages.
    /// </summary>
    [Group(Group.LessWork)]
    public bool StripJsonLineInfo = true;

    /// <summary>
    /// Shelf-style blocks (Display behavior) build identical selection boxes for every variant.
    /// Share them between variants that use the same shape.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareDisplaySelectionBoxes = true;

    /// <summary>
    /// Blocks and items whose attribute JSON is identical share one copy. Big saving, but a mod
    /// that edits one block's attributes at runtime would then edit all blocks sharing that copy.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareIdenticalCollectibleAttributes = true;

    /// <summary>
    /// Grid recipe input slots with identical content share one ingredient object, instead of
    /// one clone per slot per recipe. A mod that edits one recipe's ingredient at runtime would then
    /// edit every recipe sharing it.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareIdenticalRecipeIngredients = true;

    /// <summary>
    /// Grid recipes (mostly their outputs) and creative inventory stacks with identical attribute JSON
    /// share one copy of that JSON. The recipes and stacks themselves stay separate.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareIdenticalStackAttributes = true;

    /// <summary>Entity types with identical behavior configs (AI tasks, drops...) share one copy of each.</summary>
    [Group(Group.LessWork)]
    public bool ShareIdenticalEntityBehaviors = true;

    /// <summary>
    /// Creature types repeat the same animations. Let equal positions of a body part share one object. The
    /// keyframes themselves stay separate, since attaching gear to a creature changes them.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareIdenticalKeyframes = true;

    /// <summary>Blocks with equal sounds share one set of them, instead of one per block.</summary>
    [Group(Group.LessWork)]
    public bool ShareIdenticalBlockSounds = true;

    /// <summary>
    /// In singleplayer, let the server and the client use the same copy of equal JSON: attributes of blocks and
    /// items, creative inventory stacks and creature behaviors, each only if its own setting is on. A mod that
    /// edits one of them while playing would then change it for both.
    /// </summary>
    [Group(Group.LessWork)]
    public bool ShareBetweenServerAndClient = true;

    /// <summary>
    /// Free the space structures keep from being rotated.
    /// </summary>
    [Group(Group.LessWork)]
    public bool TrimStructureSchematics = true;

    /// <summary>Keep the icons of the mod list at 256 pixels at most once a world has loaded.</summary>
    [Group(Group.LessWork)]
    public bool ShrinkModIcons = true;

    /// <summary>
    /// Show the handbook's list as soon as the names are known and fill in the text used by its search
    /// afterwards, and show an item's page right away while its recipes and other sections are still added.
    /// </summary>
    [Group(Group.LessWork)]
    [Ignorable("Pages of the handbook could show mistakes or crash the game.")]
    public bool LoadHandbookLazily = true;

    /// <summary>Let the client do several short loading steps per drawn frame instead of one.</summary>
    [Group(Group.LessWork)]
    public bool SpeedUpLaunchTasks = true;

    /// <summary>Avoid string.Intern lock contention and redundant allocations when creating AssetLocations.</summary>
    [Group(Group.LessWork)]
    public bool SpeedUpAssetLocations = true;

    /// <summary>Tesselate and upload block and item inventory meshes on demand instead of all ~80,000 while loading.</summary>
    [Group(Group.LessWork)]
    public bool LazyInventoryMeshes = true;

    /// <summary>In singleplayer, load saved land around the player all at once instead of ring by ring. New land is still generated exactly as by the game.</summary>
    [Group(Group.LessWork)]
    public bool RequestSavedLandEarly = true;

    /// <summary>While generating new land, work out the light of a whole column at a time, instead of looking up each block and its neighbours one by one. The light stays the same.</summary>
    [Group(Group.LessWork)]
    public bool SpeedUpNewLandLight = true;

    /// <summary>When the game turns a structure to another direction, look up each kind of block in it once instead of every single block. The structures stay the same.</summary>
    [Group(Group.LessWork)]
    public bool RememberStructureBlocks = true;

    /// <summary>Turn chiselled blocks by a quarter without a matrix for each of their boxes. They look the same.</summary>
    [Group(Group.LessWork)]
    public bool FasterChiselledTurning = true;

    /// <summary>Let all handbook pages use one hidden inventory instead of one each.</summary>
    [Group(Group.LessWork)]
    public bool ShareHandbookPageInventory = true;

    /// <summary>Don't keep every text that was ever made of a piece of JSON until the game is closed.</summary>
    [Group(Group.LessWork)]
    public bool ForgetJsonTexts = true;

    /// <summary>When something is put into the crafting grid, don't compare each recipe that uses it with all others found so far.</summary>
    [Group(Group.LessWork)]
    [Ignorable("Crafting could offer a wrong recipe, or none.", BothSides = true)]
    public bool SpeedUpCrafting = true;

    /// <summary>Only ask the recipes that use the rarest item in the crafting grid, instead of all that use any of them. Needs SpeedUpCrafting.</summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool SearchByRarestItem = true;

    /// <summary>
    /// Compare the crafting grid with a compact index of the recipes, by pattern and ingredient, before asking a recipe itself. Needs SearchByRarestItem.
    /// </summary>
    [Group(Group.SavesCpuCostsMemory)]
    public bool IndexCraftingRecipes = true;

    /// <summary>Make that index on another core when a world has loaded, instead of at the first change of a crafting grid. Needs IndexCraftingRecipes.</summary>
    [Group(Group.UsesMoreCores)]
    public bool PrepareCraftingIndex = true;

    /// <summary>
    /// The game crashes with "Given pos contained NaN" when a player's motion is not a number. Stop the player
    /// for a moment instead, and log where the bad number may have come from.
    /// </summary>
    [Group(Group.Fixes)]
    public bool PreventInvalidMotionCrash = true;

    /// <summary>
    /// If a player's position suddenly is billions of blocks away, which has happened once, the game freezes for good. Put the player back where it was just before instead,
    /// and log what could show the cause.
    /// </summary>
    [Group(Group.Fixes)]
    public bool PreventAbsurdPositionFreeze = true;

    /// <summary>
    /// The game pauses the drawing of chunks for a moment while it notes many changed lights, and could lose the chunk it was about to draw: a hole in the land, or a chunk
    /// that doesn't show what was built there. Draw it after the pause.
    /// </summary>
    [Group(Group.Fixes)]
    public bool DrawChunksAfterPause = true;

    /// <summary>
    /// The graphics card reads shadows on land with 4 instead of 18 lookups per pixel, and not at all where a slope is darker than any shadow could be. Looks the same.
    /// Needs OpenGL 4, so it does nothing on a Mac.
    /// </summary>
    [Group(Group.LessWork)]
    public bool FasterShadowReads = false;

    /// <summary>The graphics card works out the tint of the climate once per face instead of in every pixel. Looks the same.</summary>
    [Group(Group.LessWork)]
    public bool LeanerChunkShaders = false;

    /// <summary>The graphics card no longer waits between two creatures because their poses are written to the same place. Looks the same.</summary>
    [Group(Group.LessWork)]
    public bool FasterAnimationUploads = false;

    /// <summary>
    /// Among trees, the game paints each pixel about twelve times. This draws only the depth of the leaves and plants nearby first, so that the graphics card can skip most of what
    /// ends up behind other leaves. Looks the same. Now and then, a few frames are timed with and without it, and the faster way is kept.
    /// </summary>
    [Group(Group.LessWork)]
    public bool DrawLeafDepthFirst = false;

    /// <summary>Chunks whose shadow can't fall on anything in view, such as most of those behind you, aren't drawn into the shadow pictures. Looks the same.</summary>
    [Group(Group.LessWork)]
    public bool SkipUnseenShadows = false;

    /// <summary>The pictures that shadows are read from show the land all around you. Only the part that something in view can be on is drawn. Looks the same.</summary>
    [Group(Group.LessWork)]
    public bool CropShadowPictures = false;

    /// <summary>
    /// Decode the sounds of creeks, waterfalls and beehives on the thread that finds them nearby. With "Optimize RAM" on its strongest level, the game decodes each on the
    /// main thread when it is first heard, and stands still for 10 to 50 ms.
    /// </summary>
    [Group(Group.UsesMoreCores)]
    public bool DecodeAmbientSoundsEarly = true;

    /// <summary>
    /// A recipe that needs a liquid of a mod that isn't there crashed the game as soon as the handbook drew it. Draw the container empty instead.
    /// </summary>
    [Group(Group.Fixes)]
    public bool PreventMissingLiquidCrash = true;

    /// <summary>
    /// The game crashes when the handbook page of an item can't be built, for example because one of its recipes names an item that doesn't exist. Show a message on that page instead.
    /// </summary>
    [Group(Group.Fixes)]
    public bool PreventBrokenPageCrash = true;

    /// <summary>
    /// For the search in the creative inventory, the game reads the descriptions of all items on another thread while mods are still loading. If a mod fills a list
    /// at that moment that its descriptions use, the game can crash, as seen with TraitRestrictions 1.2.0. Begin with it when all mods are done.
    /// </summary>
    [Group(Group.Fixes)]
    public bool PrepareCreativeSearchLater = true;

    /// <summary>
    /// Where another mod changes the code that a feature speeds up, most features leave that part to the game, so that the other mod works. Write
    /// that in the log, once per start of the game, with the setting, the mod and the method: it can explain why something is still slow.
    /// </summary>
    [Group(Group.Fixes)]
    public bool LogWhenSteppingAside = true;

    /// <summary>
    /// Some mods' changes were read and don't get in the way of the feature that speeds up the same code. Then both are used. This goes by the code itself: once an
    /// update of such a mod changes it, the feature makes way again. Off: features make way for every mod, checked or not.
    /// </summary>
    [Group(Group.Fixes)]
    public bool AcceptCheckedMods = true;

    /// <summary>
    /// Mods that features don't make way for, although nobody has checked whether both work together: "modid", or "modid:Setting" for a single feature. Only
    /// counts for crafting, the handbook and the help for building. The command "mikefix compat" lists the mods and adds them here. Read when a world is joined.
    /// </summary>
    [Group(Group.Fixes)]
    public string[] IgnorePatchesFrom = [];

    /// <summary>The commands "/mikefix compat" on the server and ".mikefix compat" on the client.</summary>
    [Group(Group.Fixes)]
    public bool CompatCommand = true;

    /// <summary>The commands "/mikefix config" on the server and ".mikefix config" on the client, which show these settings and change them in the file.</summary>
    [Group(Group.Fixes)]
    public bool ConfigCommand = true;

    /// <summary>The command ".mikefix benchmark" on the client: opens a window that times the parts of each frame for 10 minutes of play or longer, then says what made the long ones long and which settings could help, and can change those and put them back.</summary>
    [Group(Group.Fixes)]
    public bool BenchmarkCommand = true;

    /// <summary>
    /// When the window is closed in a singleplayer world, the game doesn't wait until the world is saved. Keep the
    /// window open until it is. Also when the computer is shut down or the user logs out; that no longer crashes the
    /// game either, on servers too.
    /// </summary>
    [Group(Group.Fixes)]
    public bool FinishSavingBeforeClosing = true;

    /// <summary>Free the music of the main menu once a world is entered and it has faded out.</summary>
    [Group(Group.Fixes)]
    public bool FreeMenuMusic = true;

    /// <summary>Free the chunks the server has just sent to a player, instead of keeping them until others are sent.</summary>
    [Group(Group.Fixes)]
    public bool FreeSentChunks = true;

    /// <summary>
    /// Shortly after a session closes, unsubscribe its mod systems from loggers that outlive it
    /// (vanilla ErrorReporter listens to the logger), so a lingering logger can't keep the whole
    /// closed session in memory.
    /// </summary>
    [Group(Group.Fixes)]
    public bool DetachOldLogWatchers = true;

    /// <summary>
    /// Many mods keep the API, world, a mod system or a dialog of the last session in a static
    /// field. A closed session stays in memory until every such field is overwritten. Shortly after
    /// a session closes, clear static fields in mod code that lead to that session. Mods set them
    /// again when the next world starts. Off, because it changes data of other mods: one that fills
    /// such a field only once per launch would miss it in the next world.
    /// </summary>
    [Group(Group.Fixes)]
    public bool ClearStaleStaticReferences = false;

    /// <summary>
    /// Some mods call Harmony's UnpatchAll() without an id when a world closes, which removes
    /// every mod's patches, not just theirs. Limit such calls to the calling mod's own patches.
    /// </summary>
    [Group(Group.Fixes)]
    public bool ScopeGlobalUnpatchAll = true;

    /// <summary>
    /// Mod ids the session cleanup never touches: their static fields are not cleared and their
    /// mod systems are not detached from loggers. For mods that hook deep into the engine and may
    /// keep the client in static fields on purpose (e.g. Komet).
    /// </summary>
    [Group(Group.Fixes)]
    public string[] LeaveAloneModIds = [];

    /// <summary>
    /// Two recipes for blasting powder of Expanded Matter 3.8.3 need plant debris, which Wildcraft: Fruits and Nuts switches off. They can't be crafted then, and
    /// without PreventBrokenPageCrash the handbook page of blasting powder crashes the game. Leaves these two out, but only while
    /// plant debris is switched off. The same recipes with rot stay. Changes only what is in memory, not the mod's file.
    /// </summary>
    [Group(Group.ModRepairs)]
    public bool RepairExpandedMatterRecipes = true;

    /// <summary>
    /// Draw the shadows of everything far away only in every nth frame. 1 is the game's own way, in every frame.
    /// 2 or 3 take work off the graphics card, but far moving shadows get less smooth, which shows below about 120 fps.
    /// Does nothing on the lowest shadow quality.
    /// </summary>
    [Group(Group.Graphics)]
    public int RedrawFarShadowsEvery = 1;
}

/// <summary>Reads and writes the settings file, which lists the settings under their group.</summary>
public static class ConfigStore
{
    static readonly FieldInfo[] settings = typeof(MikeFixConfig).GetFields(BindingFlags.Public | BindingFlags.Instance);

    /// <summary>Reads the file, or takes the defaults if there is none, and brings it up to date. The settings count even if that fails.</summary>
    /// <exception cref="Exception">The file can't be read or is not valid. It is left as it is.</exception>
    public static MikeFixConfig Load(string path, Action<Exception>? notWritten = null)
    {
        var before = File.Exists(path) ? File.ReadAllText(path) : null;
        bool withoutGroups = false;
        var config = before == null ? new MikeFixConfig() : Parse(before, out withoutGroups);
        var now = Format(config);
        if (now == before) return config;
        try { Write(path, now, withoutGroups); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notWritten?.Invoke(e); }
        return config;
    }

    static void Write(string path, string text, bool withoutGroups)
    {
        // Older builds only understand settings without groups, so keep a file they can read.
        if (withoutGroups && !File.Exists(path + ".old")) File.Copy(path, path + ".old");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // In one step, so that a crash or a full disk can't leave half a file.
        File.WriteAllText(path + ".new", text);
        File.Move(path + ".new", path, overwrite: true);
    }

    /// <summary>What the file says now, which may differ from the settings in use. The defaults if there is none.</summary>
    public static MikeFixConfig Read(string path)
    {
        lock (changing) return File.Exists(path) ? Parse(File.ReadAllText(path), out _) : new(); // on Windows a file can't be replaced while it is being read
    }

    /// <summary>Changes the file, not the settings in use. Whatever else was edited in it since the start stays.</summary>
    /// <exception cref="Exception">The file can't be read or written. It is left as it is.</exception>
    public static void Change(string path, Action<MikeFixConfig> change)
    {
        lock (changing) // in singleplayer, client and server have the command
        {
            bool withoutGroups = false;
            var config = File.Exists(path) ? Parse(File.ReadAllText(path), out withoutGroups) : new();
            change(config);
            Write(path, Format(config), withoutGroups);
        }
    }

    static readonly object changing = new();

    /// <summary>A setting counts in whichever group it stands. One outside of any, as all were before there were groups, goes first.</summary>
    public static MikeFixConfig Parse(string text, out bool withoutGroups)
    {
        var config = new MikeFixConfig();
        var file = JsonConvert.DeserializeObject<JObject>(text) ?? [];
        foreach (var group in file.PropertyValues().OfType<JObject>()) Take(group, config);
        withoutGroups = Take(file, config);
        return config;
    }

    static bool Take(JObject from, MikeFixConfig config)
    {
        bool any = false;
        foreach (var field in settings)
        {
            if (from.GetValue(field.Name, StringComparison.OrdinalIgnoreCase) is not { Type: not JTokenType.Null } value) continue;
            field.SetValue(config, value.ToObject(field.FieldType));
            any = true;
        }
        return any;
    }

    public static string Format(MikeFixConfig config)
    {
        var file = new JObject();
        foreach (var group in Enum.GetValues<Group>())
        {
            file[group.ToString()] = new JObject(settings.Where(f => f.GetCustomAttribute<GroupAttribute>()?.Group == group)
                .Select(f => new JProperty(f.Name, JToken.FromObject(f.GetValue(config)!))));
        }
        return file.ToString(Formatting.Indented);
    }
}
