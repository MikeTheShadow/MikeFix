# MikeFix

A mod that fixes a lot of issues that start to appear in larger modpacks and long playthrus, for Vintage Story 1.23 (mod id `mikefix`,
formerly "Data Compaction"). It lowers memory use, makes loading, the handbook, crafting and saving faster, and prevents some crashes.
Every feature can be switched off in `ModConfig/mikefix.json` or with the command `.mikefix config`. Nothing is required on the other
side: the host and each player can install it independently. On a server without MikeFix, everything marked "Client" or "Both" works for you.
Crafting is the exception: with a big mod pack the server freezes in its own slow search, so there it needs MikeFix as well.

## Features

`ModConfig/mikefix.json` sorts the settings by what they cost. One that fits two groups is in that of its biggest cost.
A setting also counts in another group or outside of any, so files from older builds keep working: they are sorted when a
world starts, and the old one is kept as `mikefix.json.old`.

### `SavesMemoryCostsCpu`

Uses less memory. In return, things are read or unpacked again when they are needed, or there is a short pause.

| Config key | What it does | Where it helps |
|---|---|---|
| `UnloadClientAssetsAfterLoad` | Frees raw file bytes of unpatched assets in `ClientAssetCategoriesToUnload`; the game re-reads them on demand. | Client |
| `CompactHeapAfterLoad` / `CompactHeapAfterLeavingWorld` | One compacting garbage collection 5 s after entering a world / at the menu. In the measured pack a pause of 5.3 s that frees 6.7 GB (1.3 s when started with `tools/start-fast.sh`). | Both |
| `UnloadShapesAfterLoad` | Drops block and item shapes once everything has been built from them; the game reads them again when needed. Turn it off if a mod's block or item looks wrong or crashes when drawn. | Client |
| `PutAwayClutterMeshes` | Each piece of clutter in ruins, rubble and each bookshelf keeps a mesh of its own, though it is only needed while its chunk is being drawn. Drops it afterwards, and makes the same one again when the chunk is drawn the next time. | Client, near ruins |
| `ReleaseUnusedSounds` | Decodes most sounds when first played instead of all of them after entering a world, and drops those not played for five minutes. | Client |
| `PackUnusedStructures` | The server keeps every structure it has ever considered for a place unpacked, in each direction. Compresses the contents of those not used for a minute, and brings them back when they are needed. Sizes, entrances and connectors stay, so choosing a place works as before. The structures themselves are the same. Only together with `ScopeGlobalUnpatchAll`. |
| `GrowMeshPools` | Off by default. Video memory: the game keeps the land on the graphics card in pools of 10 MB or more, one at least for every kind of block, and keeps them when they are empty. Here they start small, grow when needed, and shrink when they have been almost empty for ten seconds. | Client |
| `PackMeshPools` | Off by default. Video memory: unloaded land leaves holes in those pools, which can make up half of them after some walking. Lets the graphics card move the meshes in a pool together when that makes it half as large. Needs `GrowMeshPools`, and `allowSSBOs` in `clientsettings.json` (on by default). | Client |
| `SkipUnusedEffectBuffers` | Off by default. Video memory: doesn't keep the pictures for bloom and god rays while these effects are off. | Client |
| `ReturnFreedMemory` | Linux only: gives memory that libraries outside of .NET have freed back to the system, after a clean-up and every five minutes. Linux otherwise leaves it with the game. |

### `SavesCpuCostsMemory`

Saves processor time by remembering results, which takes some memory.

| Config key | What it does | Where it helps |
|---|---|---|
| `RememberOreVeins` | New land: works out the ore veins that start in a column once instead of again for each of the 48 columns around it, and the noise of their outline once per place instead of once per vein. Same veins. | Server/host |
| `RememberCaves` | New land: remembers which columns a cave comes near instead of following it again for each of the 120 columns around it, and only looks at the blocks inside when digging. Same caves. | Server/host |
| `RestIdleChunkThread` | Lets the server's chunk thread sleep while it has nothing it can do, instead of keeping a core busy. Off by default: in singleplayer the game then took 0.6 to 0.9 GB more memory on average, and the longest stutters got longer. Worth a try on a server. | Server/host |
| `SpeedUpHandbookRecipes` | The handbook stays empty until every page is built, and with a big pack most of that time went into comparing each meal, pie and mixing-recipe ingredient with every stack in the game (also in A Culinary Artillery's copy of that code). Looks the candidates up by item instead; the game's own check still decides. Also stops two freezes: scrolling past two recipes from different mods that use the same recipe code, and opening an item that is listed for a meal it can never be part of (egg yolk in a vegetable stew). | Client |
| `SpeedUpTranslations` | Every block and item name without an entry of its own was compared with thousands of wildcard entries (`block-door-*`), twice. That was most of the handbook's load time. Looks them up by how they begin instead. | Both |
| `NarrowHandbookPages` | Opening an item's page went through every stack about five times, and through every grid recipe and creature. Notes once per world what each of them could be listed for (a few milliseconds per tick after the handbook has loaded), so the game's own code only has to check those. Also stops pages with thousands of uses (hammer, rope, shelves) from comparing everything they list with everything else. | Client |
| `SpeedUpBlockSearch` | Replaces O(N) linear scans in `BlockList.Search` and `SearchItems` with O(1) exact lookups and prefix-indexed wildcard searches. | Both, loading a world |
| `SearchByRarestItem` | A recipe has to use everything in the crafting grid. So this only asks the recipes that use the item with the fewest of them, and leaves out those with a pattern of another shape. The game asks every recipe that uses any of the items. If a mod changes how recipes are matched, the game's own search decides. Remembers which recipes go by items alone and which ingredients an item can be. Needs `SpeedUpCrafting`. | Both, crafting |
| `IndexCraftingRecipes` | Keeps the grid recipes in a compact table by ingredient and pattern (8 MB on each side with 135,000 recipes), and compares the crafting grid with that first. Usually only two or three recipes are then asked themselves, instead of hundreds. Which recipe is made stays the same. Needs `SearchByRarestItem`. | Both, crafting |
| `RememberBuildingHelp` | Looking at an unfinished boat made the game go through every block and item for each material of the next stage, about three times a second (9 to 25 ms each time in the measured pack). Remembers the answer until the stage or the chosen wood or metal changes. Also for waterwheels, where the game asks less often. Same help. | Client, building in stages |
| `SkipCompactionOnEntry` | With `optimizeRamMode` 2 the game stopped for seconds to compact its memory right when the world was entered. | Client |

### `UsesMoreCores`

Finishes sooner because more cores are busy for a moment, mostly while a world loads.

| Config key | What it does | Where it helps |
|---|---|---|
| `PrepareChunkMeshesInParallel` | Up to four helper threads read chunks and find their visible faces before the game's own thread builds the meshes. Steps aside if another mod patches those steps. | Client |
| `SpeedUpTypeLoading` | Reads block, item and entity type files on all cores, and builds each variant without first copying the JSON of all its siblings. Large types are spread over several threads; the game used one thread per type. | Server/host, loading a world |
| `CreateInParallel` | Creates blocks and items on all cores. The compiled code of each mod's class and behavior is read first: if creating one could touch anything shared with others, or another mod has patched it, those blocks are still created one after the other. | Both, loading a world |
| `SpeedUpRecipeLoading` | Works out the grid recipes' variants on all cores, finds wildcard ingredients in one text of all codes, and notes which recipes use an ingredient without comparing each with all others. The client reads the recipes while its textures load. | Both, loading a world |
| `SpeedUpAssetsPacket` | Before the client can start loading it needs the server's description of every block, item and recipe. Makes that on all cores, without the game's pauses in between. | Server/host, loading a world |
| `SpeedUpShapeLoading` | Reads block, item, entity and attribute-block shapes on all cores, collects block shapes in parallel, skips synchronous disk reads on wildcard texture/shape lookups, and caches shelf shapes, display selection boxes and fruit-tree shapes instead of rebuilding them per variant. | Both, loading a world |
| `SpeedUpAtlasImages` | Reads texture atlas images and computes average/random particle colors on all helper cores instead of one or two threads. | Client, loading a world |
| `SpeedUpModLoading` | Skips decoding the icons of unzipped mods while loading a world, parallelizes mod info/unpacking and caches ZIP hashes in singleplayer, avoids redundant loading-screen Cairo redraws, and defers boating OGG sound decoding out of `LevelFinalize`. | Both, loading a world |
| `SpeedUpModLoadingHooks` | Caches repeated full-world collectible scans and parallelizes asset finalizers in expensive mods (Food Shelves, Purposeful Storage, Posts and Beams, Butchering, More Piles, Sammiches, A Culinary Artillery, W4RD0's Furniture, Attribute Rendering Library) and vanilla `BlockToolMold`. | Both, loading a world |
| `SpeedUpJsonPatches` | Parses the mods' JSON patches and target files, and serializes patched JSON back to bytes, on all cores. Patches are still applied in the game's order. | Both, loading a world |
| `ShareInBackground` | Does the sharing described above in the background once the world is entered, not while it loads. A dedicated server does it before it opens. | Client/host |
| `PrepareCraftingIndex` | Makes that table, and compiles the search, on another core when the world has loaded. Otherwise the first change of a crafting grid waits for it, about 0.15 s with 135,000 recipes. Needs `IndexCraftingRecipes`. | Both |
| `SpeedUpTerrainGeneration` | New land: works out where there is rock, air and water on several cores, looks only at the landforms near a column instead of all of them for every block, and writes the blocks all at once. Same land, also with Terra Prety 7.11.1. Steps aside for other versions of it and for other mods that change this step. | Server/host |
| `SpeedUpTerraPretyMaps` | New land with Terra Prety 7.11.1: works out the mod's maps of oceans, landforms and coasts on several cores, and each value once instead of up to a dozen times. Same maps. Keeps the last 256 coast maps in memory instead of all of them. Steps aside for other versions of it and for other mods that change these maps, and does nothing without Terra Prety. | Server/host |
| `SpeedUpMapRegionNoise` | New land: for each new region, the game makes maps of where ores and layers of rock are, one place and one map after the other. Works them out on several cores, and other large noise maps of the game as well. Same maps. Steps aside if another mod changes them. | Server/host |
| `SpeedUpRockStrata` | New land: works out on several cores which kind of rock lies how deep, and changes the blocks of a chunk all at once instead of one by one. Same land. Steps aside if another mod changes this step. | Server/host |
| `SpeedUpBlockLayers` | New land: works out the noise for soil, sand, lake beds and tall grass on several cores or only once, and skips a count of air blocks that the game makes in every column without using it. Same land, also with Terra Prety 7.11.1. Steps aside for other versions of it and for other mods that change this step. | Server/host |
| `PackRegionsOnAllCores` | Every autosave packs all loaded map regions while the server stands still, 8 to 13 MB in the measured pack. Does it on all cores. Same save. | Server/host |
| `SmallWorldPackInBackground` | While a small world is open: packs land nobody is near to, a little at a time on a core of its own. Each piece is unpacked again and compared before it takes the place of what the game saved. If switched off, new land takes as much room as in the game, until it is on again. | Singleplayer/host/server |
| `SmallWorldUnpackAhead` | In a small world: unpacks queued land on up to four threads ahead of time, so that it is ready when the game reads it. If switched off, each column is unpacked when the game reads it. | Singleplayer/host/server |
| `SmallWorldBackups` | While a small world is open, makes a copy of it every so often in the background, checks the copy, and only then deletes what isn't needed any more. Nothing is made if nothing has changed, and closing the world doesn't wait for it. Worlds in the game's own format are not touched. | Singleplayer/host/server |
| `SmallWorldBackupEveryMinutes` | Minutes between two of these backups: 60. | Singleplayer/host/server |
| `SmallWorldBackupKeepNewest` | How many of the newest ones stay: 1. Each takes as much room as the small world itself. The newest always stays. | Singleplayer/host/server |
| `SmallWorldBackupKeepDays` | Besides those, the last one of each day stays, for this many days that have any: 0, so none. | Singleplayer/host/server |
| `SmallWorldBackupFolder` | Where they go, best on another disk. Empty: `Backups/MikeFix` in the data folder. If the disk isn't connected later, no backup is made and you are told. | Singleplayer/host/server |
| `DecodeAmbientSoundsEarly` | The sounds of creeks, waterfalls and beehives are decoded on the thread that finds them nearby. With "Optimize RAM" on its strongest level, the game decodes each on the main thread when it is first heard, a stutter of 10 to 50 ms. | Client |

### `LessWork`

Leaves out work or copies that nobody needs. No real cost while playing.

| Config key | What it does | Where it helps |
|---|---|---|
| `SmallWorlds` | **Off by default, and still being tested: make a backup before you use it.** Lets you save a world in a smaller format, which takes 70 to 90% less room and only opens with MikeFix. `/smallworld enable` in that world tells what it means, and `/smallworld enable confirm` does it at the next start of the world: that takes seconds to a few minutes, everything is compared before the new file is used, and the old world stays beside it, so at first both take room (about a quarter more than the old one alone). When you are sure that all is well, `/smallworld cleanup` shows what is kept, and `/smallworld cleanup confirm` deletes it, after all of the world in use was read and found sound. `/smallworld disable` makes it a normal world again, also with this setting off. Do that before you remove MikeFix. Do it also before you update to the next big version of the game (such as 1.24): the game may want to change the world before any mod is loaded, and can't open a small one then. The first time a small world is opened, a small program is put into the folder `MikeFix` in the data folder. Started by itself (`worlds.cmd`, `worlds.sh` or `worlds.command`), it checks worlds, puts backups in place and turns a world back into a normal one, also when the game or MikeFix don't start any more. | Singleplayer/host/server |
| `SmallWorldsOnMac` | **Off by default.** Nobody has tested small worlds on a Mac yet. On a Mac, no world is made smaller and a small one stays closed, until this is on. Does nothing on Windows and Linux. | Singleplayer/host/server |
| `SmallWorldReadableByMods` | While a small world is open: mods that read the save file themselves, such as GhostChunks, find the land there as in a normal world. They can't change it. If switched off, the file stays locked for them, and what they do with it doesn't work. | Singleplayer/host/server |
| `SmallWorldWatchDisk` | While a small world is open: keeps 64 MB beside it for the last saves (given back when the world is closed), and tells players when less than 512 MB are free. If the disk is full, that room is given up, and the server saves and stops. | Singleplayer/host/server |
| `ShareHandbookDummyInventory` | One shared hidden smelting inventory instead of one per block and item (~165k). | Client/host |
| `StripJsonLineInfo` | Stops Newtonsoft from keeping line/column records on every parsed JSON value. | Client/host |
| `ShareDisplaySelectionBoxes` | Shelf-type blocks with identical final selection boxes share one array. Done after loading, by content, so mods that adjust boxes per block are respected. | Both |
| `ShareIdenticalCollectibleAttributes` | Blocks/items with identical attribute JSON share one copy. On by default. A mod that edits one block's attributes at runtime would then edit all blocks sharing it. | Both |
| `ShareIdenticalRecipeIngredients` | Grid recipe input slots with identical content share one ingredient object instead of one clone per slot per recipe. Only plain `CraftingRecipeIngredient`s; outputs are left alone. On by default. | Both |
| `ShareIdenticalStackAttributes` | Grid recipes (mostly their outputs) and creative inventory stacks with identical attribute JSON share one copy of that JSON. The recipes, outputs and stacks stay separate. | Both |
| `ShareIdenticalEntityBehaviors` | Entity types with identical behavior configs (AI tasks, drops...) share one copy of each. The game already treats these as read-only. | Both |
| `ShareIdenticalKeyframes` | Creature types with the same animations share the positions of their body parts. The keyframes stay separate, since attaching gear changes them. | Both |
| `ShareIdenticalBlockSounds` | Blocks with equal sounds share one set instead of having one each. | Both |
| `ShareBetweenServerAndClient` | In singleplayer the server and the client use one copy of equal JSON (attributes, creative stacks, creature behaviors). A mod that edits one while playing would then change it for both. | Singleplayer/host |
| `TrimStructureSchematics` | Frees the space structures keep from being rotated. | Server/host |
| `ShrinkModIcons` | Keeps the icons of the mod list at 256 pixels at most once a world has loaded. | Both |
| `RequestSavedLandEarly` | After a teleport or while flying over land that was generated before, asks for it many columns at a time instead of ring by ring. Only for finished columns whose neighbours are finished too, so generation is not affected. | Singleplayer |
| `SpeedUpNewLandLight` | New land: works out sunlight and the light of lamps and lava for whole columns in plain arrays instead of locking and looking up every block. Same light. Columns with blocks that decide for themselves how much light they let through get the game's own sunlight code. | Server/host |
| `RememberStructureBlocks` | The first time a structure is considered, the game turns it to all directions. Looks up each kind of block in it once instead of every block. Same structures. | Server/host |
| `FasterChiselledTurning` | For the same step: turns chiselled blocks without a matrix for every box. Same results. | Both |
| `ShareHandbookPageInventory`, `ForgetJsonTexts` | Small savings: one hidden inventory for all handbook pages instead of one each, and texts made of JSON are no longer kept until the game is closed. |
| `SpeedUpCrafting` | Whenever the crafting grid changes, the game lists all recipes that use the items in it, and compared each with every other one already listed. With a big pack that froze the game for seconds, and once per item when crafting with shift + click. Looks that up instead; the list, its order and the recipe found stay the same. | Both, crafting |
| `NoticePauseSooner` | Before saving, the server waits until its other threads have stopped, and looked only every 10 ms. Looks every millisecond at first. | Server/host |
| `LoadHandbookLazily` | Shows the handbook list as soon as the names are ready and fills in the descriptions (only used by text search) afterwards. Item pages open with their first parts and fill in over the next frames instead of holding the game until everything is built. A page that can't be built that way opens the game's way, the others aren't affected. All do if another mod changes how pages are made or how textures and meshes get to the graphics card. | Client |
| `LazyInventoryMeshes` | Tesselates and uploads block and item inventory meshes on demand instead of building GPU buffers for all ~80,000 blocks and items during loading (matching how the game already handles world block meshes). | Client, loading a world |
| `SpeedUpAssetLocations` | Eliminates `string.Intern` global lock contention and redundant lowercase/substring allocations in `AssetLocation`, creative tabs, variant parts and `TreeAttribute`. | Both, loading a world |
| `SpeedUpLaunchTasks` | The client did one loading step per drawn frame, however short. Now several, for up to 40 ms. | Client, loading a world |
| `FasterShadowReads` | Off by default. The graphics card reads shadows on land with 4 instead of 18 lookups per pixel, and not at all where a slope is darker than any shadow could be. Looks the same. Needs OpenGL 4, so it does nothing on a Mac. Changes count from the next time you join a world. | Client |
| `LeanerChunkShaders` | Off by default. The graphics card works out the tint of the climate once per face of a block instead of in every pixel. Looks the same. Changes count from the next time you join a world. | Client |
| `FasterAnimationUploads` | Off by default. The graphics card no longer waits between two creatures because their poses are written to the same place. Helps most at large view distances after changing graphics options, which can make the game itself slower until you restart it. Looks the same. | Client |
| `DrawLeafDepthFirst` | Off by default. Among trees, the game paints each pixel about twelve times. This draws only the depth of the leaves and plants nearby first, so that the graphics card can skip most of what ends up behind other leaves. Looks the same. It measures now and then whether that is faster for what you see right now, and only does it then. Turning it on counts from the next time you join a world. | Client |
| `SkipUnseenShadows` | Off by default. Chunks whose shadow can't fall on anything in view, such as most of those behind you, aren't drawn into the shadow pictures. Looks the same. | Client |
| `CropShadowPictures` | Off by default. The pictures that shadows are read from show the land all around you. Only the part that something in view can be on is drawn, which helps most among trees. Looks the same. | Client |

### `Fixes`

Problems of the game and of mods.

| Config key | What it does | Where it helps |
|---|---|---|
| `DetachOldLogWatchers` | 10 s after a closed world has been saved, unsubscribes its mod systems from loggers that outlive it. | Client/host, after leaving a world |
| `ClearStaleStaticReferences` | Off by default, because it changes data of other mods. Without it, a closed world can stay in memory until the next one is loaded or the game is closed. 10 s after a closed world has been saved, searches every mod static field (through fields, arrays and delegates, up to 12 objects deep) and clears the ones that still lead to the closed session: collections lose only the entries that lead there, delegates only the stale handlers, anything else is set to null. Stops at once when another world starts. Never searches through process-wide engine objects. In the measured pack this freed the whole old session (menu heap 6.5 GB -> 0.33 GB in the dump analysis). | Client/host, after leaving a world |
| `ScopeGlobalUnpatchAll` | A mod calling Harmony `UnpatchAll()` without an id only removes its own patches, not every mod's. Without it, MikeFix keeps what only its own patches could bring back: `PackUnusedStructures`, `ReleaseUnusedSounds`, `UnloadClientAssetsAfterLoad`, `UnloadShapesAfterLoad` and `LazyInventoryMeshes` then do nothing. | Both |
| `LeaveAloneModIds` | Mod ids the two cleanups above never touch. Default empty. | Client/host |
| `PreventInvalidMotionCrash` | The game shuts down with "Given pos contained NaN" when a player's motion is not a number, which happened with this pack long before MikeFix. Stops the player for a moment instead, repairs the values that would break it again, and logs where the bad number may have come from. A chat message, once per world session, asks the player to send that log to @MikeTheShadow on Discord. | Both |
| `PreventAbsurdPositionFreeze` | The game froze for good once because the player's height had jumped to 80 trillion blocks, for a reason nobody knows yet. Puts the player back where it was a moment before, and logs what could show the cause. | Both |
| `DrawChunksAfterPause` | The game pauses the drawing of chunks for a moment while it notes many changed lights at once, and could lose the chunk it was just about to draw: a hole in the land, or a chunk that doesn't show what has changed there. Draws it after the pause. | Client |
| `PreventMissingLiquidCrash` | The game shuts down when the handbook draws a recipe whose bucket, bowl or other container has to hold a liquid that doesn't exist, usually one of a mod that isn't installed. Shows the container empty instead and names the liquid in the log. | Client, handbook |
| `PreventBrokenPageCrash` | The game shuts down when you open the handbook page of an item whose recipes or other data have a mistake, usually one that names an item of a mod that isn't installed. Shows a message on that page instead, with the name of the page. It asks for the log file, which has the whole error, and a link opens its folder. | Client, handbook |
| `PrepareCreativeSearchLater` | For the search in the creative inventory, the game reads the descriptions of all items in the background while mods are still loading. The game can crash if a mod fills a list at that moment that its descriptions use, as seen with TraitRestrictions 1.2.0. Waits until all mods are done, so this search is ready a little later. | Client |
| `LogWhenSteppingAside` | Where another mod changes the code that a feature speeds up, most features leave that part to the game, so that the other mod works. Some small ones don't look for other mods: if a mod's change has no effect, switch off the setting for that part. Writes in the log when a feature steps aside, once per start of the game, with the setting, the mod and the method: it can explain why something is still slow. | Both |
| `AcceptCheckedMods` | Some mods' changes have been read and work together with the feature that speeds up the same code, so that feature stays on: crafting with Toolsmith 1.2.20 and XLib Fork 1.0.44, and the handbook with Toolsmith. The maps of new land stay fast with GhostChunks, which only makes threads take turns there. Otherwise this goes by the mod's code, not its version: once an update changes that code, the feature steps aside again. | Both |
| `IgnorePatchesFrom` | Empty by default. Mods that features don't step aside for although nobody has checked them, as `"modid"`, or `"modid:Setting"` for one feature. Only for crafting, the handbook and the help for building, where a mistake does no lasting harm. Easier with the command below. | Both |
| `CompatCommand` | `.mikefix compat` opens a window with the mods that features step aside for in your game. A switch turns such a feature on anyway. That is untested and could crash the game, so switch it off again first if it does. On a server it is `/mikefix compat` in the chat (for admins), where `ignore <number>` and `confirm` do the same, and `restore <number>` takes it back. Counts from the next time you join, on a dedicated server from its next start. Crafting is done on both sides, so in multiplayer a mod has to be ignored on both. | Both |
| `ConfigCommand` | `.mikefix config` opens a window with a switch for every setting of your game, which tells you what each one does when you hover over it, and `.mikefix config handbook` only those with that in their name. Typing works too: `.mikefix config CompactHeapAfterLoad off` changes one in `mikefix.json`, also with `on`, a number or `default`. The settings of a server are changed by typing `/mikefix config` (for admins). Counts from the next time you join, on a dedicated server from its next start. | Both |
| `BenchmarkCommand` | `.mikefix benchmark` opens a window that finds out why your game stutters. Pick a time from 10 minutes to 2 hours, press "Start" and play as usual. It then tells you what made the long frames long, such as cleaning up memory, the graphics card, new land or a window, and which settings could help. In multiplayer it also tells you if the server hung. Run it again after a change to see if it got better. It sends nothing. The last report is saved as `benchmark.txt`, together with your hardware, settings and mods, how the game ran every 10 seconds, each long frame, and warnings from the log. It only changes settings if you press "Make changes"; "Undo changes" puts them back. "Open Logs" shows the folder with the last report, `benchmark.txt`. | Client |
| `FinishSavingBeforeClosing` | When the window is closed inside a singleplayer world, the game doesn't wait until the world is saved, so the last minutes can be lost. Keeps the window open on the "shutting down" screen until the save is done, also at logout or shutdown. If the server hangs, closing the window again after two minutes closes it. At logout or shutdown the game often crashed, because it closed the world while still drawing it; it now closes in good order, on other people's servers too. | Client/host |
| `FreeMenuMusic`, `FreeSentChunks` | Things the game no longer needs but kept: the menu's music while you play, and the chunks last sent to a player. |

### `ModRepairs`

Stopgaps for a mistake in the files of one mod. They change only what is in memory, never the mod's file, and each does nothing without that mod or once it is fixed.

| Config key | What it does | Where it helps |
|---|---|---|
| `RepairExpandedMatterRecipes` | Two recipes for blasting powder of Expanded Matter 3.8.3 need plant debris, which Wildcraft: Fruits and Nuts switches off, so they can't be crafted and the handbook page of blasting powder crashes the game. Leaves these two out while plant debris is switched off. The same recipes with rot stay. | Server/host, crafting and handbook |

### `Graphics`

Changes how things look, for a higher frame rate.

| Config key | What it does | Where it helps |
|---|---|---|
| `RedrawFarShadowsEvery` | Off by default (1, the game's own way). 2 or 3 draw the shadows of everything far away only in every second or third frame, which takes work off the graphics card. Only for computers that reach well over 100 fps: below that, moving shadows far away look jerky. Does nothing on the lowest shadow quality, where the game has no separate shadows for what is close. | Client |

## Less memory and smoother play

With the same start settings and five minutes of moving around, the measured pack uses about 6.4 GB with MikeFix and 12.4 GB
without it, and graphics memory drops from 4.0 to 2.5 GB.

Without any other mods, MikeFix still lowers the whole game from 4.7 to 3.3 GB on average (one run each).

The measured pack has about 95 mods. All figures are from one computer (Ryzen 9 7900X, RX 6800 XT, 32 GB, Linux); others will differ.

## Loading a world

The features that speed up loading took the measured pack from about 82 s to 55 s (and peak memory from ~14 GB
to ~11.4 GB). With three .NET settings it takes about 25 s. A mod can't change those once the game runs, so they have to be set
before it starts. They are optional.

| Setting | What it does |
|---|---|
| `DOTNET_gcServer=1` | Cleans up memory on several cores at once. |
| `DOTNET_GCHeapCount=8` | Limits that to eight parts instead of one per core, for shorter pauses while playing. |
| `DOTNET_TC_CallCountingDelayMs=0` | Optimises busy code right away instead of after loading. |

On Linux, start the game with `tools/start-fast.sh`, or put them in front of its command:

    DOTNET_gcServer=1 DOTNET_GCHeapCount=8 DOTNET_TC_CallCountingDelayMs=0 vintagestory

On Windows (not tested yet), save this as `start-fast.bat` in the folder with `Vintagestory.exe` and start the game with it:

    @echo off
    set DOTNET_gcServer=1
    set DOTNET_GCHeapCount=8
    set DOTNET_TC_CallCountingDelayMs=0
    start "" /D "%~dp0" "%~dp0Vintagestory.exe"

They help most with many cores and memory to spare: the game uses more memory with them. On a smaller computer, try
`DOTNET_TC_CallCountingDelayMs=0` on its own first. If you notice small hitches while playing, leave out `DOTNET_gcServer=1`.

## Build

    ./package.sh          # Releases/mikefix_<version>.zip

Tests (need the game in `/opt/vintagestory` or `$VINTAGE_STORY`):

    dotnet test tests

`tools/play-log` is a small test mod of its own that writes down frame rate, memory and stutter while playing.

## License

Copyright (C) 2026 MikeTheShadow. MikeFix is free software under the [GNU General Public License, version 3](LICENSE), with an
[exception](LICENSE-EXCEPTION.txt) that allows combining it with Vintage Story. You can use, change and share it, but if you release
a mod with this code in it, that mod has to be under the same license, with its source code available. There is no warranty.

Artwork from Vintage Story, such as in the mod icon, belongs to its owners and isn't covered by this license.
