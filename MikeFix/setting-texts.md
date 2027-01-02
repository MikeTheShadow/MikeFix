# What each setting fixes

Shown when the mouse is over a setting in the window of `.mikefix config`. A heading names the settings its text is for, as they are called in `mikefix.json`.

## UnloadClientAssetsAfterLoad, ClientAssetCategoriesToUnload

The game reads all the files for Blocks, Items, Shapes, and recipes into memory. It then builds them, but keeps the raw files loaded.
This change throws the raw files away once they've been loaded. If they're needed again it will need to read them from disk.

## UnloadShapesAfterLoad

Model shapes are kept in memory for all item/blocks, even after the model is finished.
This cleans them up and if needed will re-load them.

## ReleaseUnusedSounds

The game loads every sound even if that sound will never be played.
Unpacks most sounds the first time they are played. It will drop them again after 5m of not being used.

## CompactHeapAfterLoad, CompactHeapAfterLeavingWorld

The game holds onto stuff it just doesn't need.
The solution is once you've entered or left a world, do a 5s delayed cleanup that reduces memory.

## PackUnusedStructures

The world generator keeps ruins unpacked in memory that the game has considered. One copy for each direction the ruin can face.
We compress the contents if they haven't been used in ~1m, and only unzip if we need to.

## PutAwayClutterMeshes

Each piece of clutter in ruins, rubble and each bookshelf keeps a 3D model of its own, even though it's only needed while its land is being drawn.
This drops it afterwards, and makes it again when the land is drawn the next time.

## GrowMeshPools

Saves video memory. The game puts all the land on your graphics card in blocks of 10MB, and water, ice, etc each get their own even if there's only a tiny bit of it.
Now they start small and only grow when they're needed.

## PackMeshPools

Saves video memory. When you walk away from land it gets unloaded, which leaves holes between the land that's still there. After a while half of it can be holes.
This moves everything together again. It needs GrowMeshPools to be on.

## SkipUnusedEffectBuffers

Saves video memory if you have bloom or god rays turned off. The game still kept space for them.

## ReturnFreedMemory

This is a Linux issue that sometimes the game frees memory and yet it will stay assigned to it.
Every 5m we run a cleanup that frees this memory.

## SpeedUpHandbookRecipes, SpeedUpTranslations

The handbook would compare every ingredient of every meal, pie, etc with every item in the game. Names were looked up by going through all the wildcards, twice.
The solution is to treat the search as looking through a book's index, rather than page by page.
There are also some fixes here for endless freezes in the handbook.

## NarrowHandbookPages

Opening a handbook page normally loops through all the items about 5 times, plus all the recipes, and creatures.
Basically the solution was to link what belongs to where so no more endlessly looping through all the items.

## SpeedUpBlockSearch

When the game or mods ask for a block, the game does a "all blocks called xyz" call.
Fixed by keeping an index by name so it can jump to the correct entry.

## SearchByRarestItem, IndexCraftingRecipes

When you put an item into the crafting grid, the game checks all the recipes that item is used in.
This looks at all the items in the grid, picks the one with the fewest recipes, and searches those first. A table of the recipes reduces the search even more.

## RememberBuildingHelp

When you look at an unfinished boat, the game goes through every block and item about three times a second to show you which materials the next stage needs.
Now it remembers the answer until the stage changes, or the wood or metal you picked. This works for waterwheels too.

## RememberOreVeins

When generating new land, the game works out the ore veins of the 48 columns around each column. Then it moves on to the next one and works most of those out all over again.
This works out each column once and remembers it. The ore stays in the exact same places.

## RememberCaves

When generating new land, the game follows the same cave from start to end again for each of the 120 columns around it.
Now it follows the cave once and remembers which columns it comes near. The caves stay the same.

## SkipCompactionOnEntry

The game has its own "Optimize RAM" setting. On the strongest level it does a big memory cleanup at the exact moment you enter the world, and everything freezes for a few seconds.
This skips that one.

## RestIdleChunkThread

Part of the server prepares land, and it can keep a whole core busy even when there's nothing for it to do.
This lets it rest.

## SpeedUpTypeLoading, CreateInParallel

One file can have hundreds of variants in it (every wood, every color, etc). The game handled each file on one core, and every variant first copied the data of all the others. After that, blocks and items were created one at a time.
Now the variants are spread over your cores, each one only copies what it needs, and blocks and items are created side by side.

## SpeedUpRecipeLoading

Each crafting recipe was compared with every other recipe that uses the same ingredient. The more mods you add, the worse this gets.
Now it just notes which recipe uses what and moves on. The recipe variants are also worked out on multiple cores.

## SpeedUpShapeLoading, SpeedUpAtlasImages

Item and creature shapes were read one by one. Shelf shapes were even read again for every single variant. Textures got a whole two threads.
Now they're all read on multiple cores, and each shelf shape is only read once.

## SpeedUpModLoading, SpeedUpJsonPatches

Mods were opened one by one, and in singleplayer their files were read and checked twice. The patches that mods make to game files were also read one by one.
Now they're opened and read on multiple cores, and the check is only done once.

## SpeedUpModLoadingHooks

Some mods go through every block and item in the game again for each of their own blocks. In a big pack that adds up.
This does the search once and remembers the result.

## SpeedUpAssetsPacket

Before your screen can even start loading, the server has to describe every block, item, and recipe to your client. This includes singleplayer. It did that on one core, with pauses in between.
Now it uses multiple cores and skips the pauses.

## PrepareChunkMeshesInParallel

A single core had the job of turning all the land around you into something your graphics card can draw.
Now up to four helpers do the prep work, like reading the blocks and light, and finding which sides are visible.

## PackRegionsOnAllCores

Every 5m the server stands still while it packs the map data for the save file. In singleplayer that means animals and block changes stop for a moment.
Now the packing is done on multiple cores. The save itself is the same.

## SpeedUpTerrainGeneration

New land is rock, air and water first, and the game worked that out on one core, block by block.
Now it uses multiple cores and writes the blocks all at once. You get the same land.

## SpeedUpTerraPretyMaps

Terra Prety makes its maps of oceans, landforms and coasts on one core, and works out the same values up to a dozen times.
Now it uses multiple cores and each value is only worked out once. You get the same maps.

## SpeedUpMapRegionNoise

For each new region, the game makes maps of where ores and layers of rock are, one place and one map after the other.
Now they're made on multiple cores. You get the same maps.

## SpeedUpRockStrata

The game works out which kind of rock lies how deep, and then changes the blocks one by one.
Now it uses multiple cores and changes a whole chunk at once. You get the same land.

## SpeedUpBlockLayers

Soil, sand, lake beds and tall grass in new land were worked out on one core, some of it more than once.
Now it uses multiple cores, or only works it out once. You get the same land.

## SmallWorldPackInBackground

While a small world is open, this packs the land nobody is near to, a little at a time. That's what keeps the world small.

## SmallWorldUnpackAhead

Land in a small world has to be unpacked before the game can read it.
This unpacks it ahead of time, so it's ready when the game asks for it.

## SmallWorldBackups

Makes a copy of a small world every so often in the background, and checks it. Worlds in the game's own format aren't touched.

## SmallWorldBackupEveryMinutes

Minutes between two backups of a small world.

## SmallWorldBackupKeepNewest

How many of the newest backups stay. Each takes as much room as the small world itself.

## SmallWorldBackupKeepDays

Besides the newest backups, the last one of each day stays, for this many days.

## SmallWorldBackupFolder

Where the backups go, best on another disk. If it's empty they go to `Backups/MikeFix` in the data folder.

## ShareInBackground

This one speeds up my mod. MikeFix looks for identical data and merges it, which made loading longer.
Now it does that in the background once you're in the world. A dedicated server does it before it opens.

## PrepareCraftingIndex

The fast crafting search needs a table of all the recipes, and that has to be made once per world.
This makes it in the background after loading, so your first click in the crafting grid doesn't have to wait for it.

## ShareIdenticalCollectibleAttributes, ShareIdenticalStackAttributes, ShareIdenticalBlockSounds, ShareDisplaySelectionBoxes

Every variant of a block has its own full copy of the same information, sounds, and outline boxes.
This finds the identical ones and lets them share a single instance.

## ShareIdenticalRecipeIngredients

Every slot of every recipe has its own copy of its ingredient, even if thousands of them want the same stick.
Now identical ingredients share one copy.

## ShareIdenticalEntityBehaviors, ShareIdenticalKeyframes

Related creatures repeat the same behavior settings and the same animations.
This shares what's identical.

## ShareBetweenServerAndClient

Singleplayer is really a server and a client in one package, each of them has its own copy of the same data.
Now they both use one copy.

## ShareHandbookDummyInventory, ShareHandbookPageInventory

For the handbook, every block and item has its own invisible smelting inventory. Then every page has another invisible one on top of that.
Now there's one shared inventory for each purpose.

## StripJsonLineInfo, ForgetJsonTexts

For every value the game reads from a file, it remembers which line it was on. It also holds onto whole texts it made from that data until you close the game.
This keeps neither.

## ShrinkModIcons, TrimStructureSchematics

The icons in the mod list are kept in memory several times at full size. This shrinks them once a world has loaded.
Structures also hold onto the extra space they needed while being rotated. This frees it.

## LoadHandbookLazily

The handbook list only showed up once every description was written, even though only the text search needs those. Pages did the same thing, you saw nothing until every part of it was finished.
Now the list shows up as soon as the names are ready, and a page opens right away while its recipes fill in.

## SpeedUpCrafting

While collecting possible recipes, the game compared each one with every recipe already on the list. Shift + click did it all again for every single item crafted.
Now it just looks up whether a recipe is already on the list.

## LazyInventoryMeshes

While loading, the game builds the inventory model of every block and item, even though you'll only ever see a few of them.
Now each one is built the first time it's shown.

## SpeedUpLaunchTasks, SpeedUpAssetLocations

The game did one loading step per frame, no matter how short that step was. Now it does as many as it can fit into 40ms.
The other one is about names like `game:stick`. Whenever the loading threads handled one, they had to queue up for one shared list. Now each thread has a small list of its own.

## RequestSavedLandEarly

After a teleport or while flying, the game asks for saved land ring by ring, and waits in between.
Now it asks for a lot of finished pieces at once.

## SpeedUpNewLandLight

To light new land, the game looks up every single block and its neighbors one at a time, and locks the data every time it does.
Now it takes a whole column at once, works out the light, and writes it back. The light is the same.

## RememberStructureBlocks, FasterChiselledTurning

The first time the game considers a ruin, it turns it in all four directions, block by block. That includes every chest, sign, and chiseled block.
Now each kind of block is only looked up once, and the contents are turned in a simpler way. You get the same ruins.

## NoticePauseSooner

Before saving, the server waits until all its other parts have stopped, and it only checks on them every 10ms.
Now it checks every 1ms at first. That's the whole fix.

## PreventInvalidMotionCrash

The game shuts down when a player's movement stops being a valid number.
Instead of crashing, this stops you for a moment and repairs the values.

## PreventAbsurdPositionFreeze

The game can freeze for good when a player's position jumps to a place trillions of blocks away.
This puts you back where you were a moment before, and logs what could show the cause.

## PreventMissingLiquidCrash

The game shuts down when the handbook draws a recipe that needs a liquid from a mod you don't have.
Now the container shows up empty, and the log tells you which liquid is missing.

## PreventBrokenPageCrash

The game shuts down when you open the handbook page of an item that has a mistake in its data.
Now you get a message on that page instead, with a link to your logs folder.

## FinishSavingBeforeClosing

If you close the window while you're in a singleplayer world, the game doesn't wait until it has saved. You can lose everything since the last autosave, and those are every 5m.
This keeps the window open until the save is done. It also works when you log out or shut down your computer.

## DrawChunksAfterPause

Sometimes a piece of land just never shows up, or it keeps showing old blocks after something there changed. This one is a vanilla bug.
When a lot of lights change at once, the game pauses drawing for a split second. If it had just grabbed a piece of land to draw, it drops it and never picks it up again. Sigh.
Now it waits for the pause to end and then draws it.

## FasterAnimationUploads

Every animal and drifter you see writes its pose to the same spot on your graphics card, so the card has to wait for the last one to be drawn.
It can get a lot worse once you change a graphics option, and then it stays that way until you restart.
Now each one gets its own spot.

## FasterShadowReads, LeanerChunkShaders

Your graphics card does the same math over and over for every pixel of the land.
These cut out the parts that always give the same result. It looks exactly the same, just a bit more FPS.
They start working the next time you join a world.

## DrawLeafDepthFirst

In a forest, the game paints every pixel about 12 times, because leaves are behind leaves that are behind leaves.
This quickly checks which leaves are in front first, so your graphics card can skip most of the ones you can't see.
Out in the open that wouldn't help, so it keeps checking which way is faster for you and uses that one.
It starts working the next time you join a world.

## SkipUnseenShadows, CropShadowPictures

The game also draws shadows of stuff behind you that you can't see anyway.
These skip them, unless the shadow falls on something you're looking at. Helps the most in forests.

## DecodeAmbientSoundsEarly

The first time you get near a creek, a waterfall or a beehive, the game stops for a moment to get the sound ready. Up to 50ms each.
Now that happens in the background.

## FreeMenuMusic, FreeSentChunks

Both of these are freed now:

- The main menu music stays in memory while you play.
- The server holds onto the land it last sent to players.

## DetachOldLogWatchers, ClearStaleStaticReferences, LeaveAloneModIds

After you leave a world, some part of the game or a mod often still points to it. That keeps the whole world in memory.
`DetachOldLogWatchers` cuts the links that go through the game's log.
`ClearStaleStaticReferences` also clears the links that mods hold.
`LeaveAloneModIds` is a list of mods that neither of these will touch.

## ScopeGlobalUnpatchAll

When a world closes, some mods remove their changes to the game in a way that removes every other mod's changes too (reeeeeeeeeee).
This forces them to play by the RULES. Gravity is a law. I obey the law.

## LogWhenSteppingAside

When another mod changes the same code as MikeFix, I leave that part to the game so the other mod works.
This writes it in the log, with the setting and the name of the mod.

## RepairExpandedMatterRecipes

Two recipes for blasting powder need plant debris, but Wildcraft switches plant debris off. Opening the handbook page of blasting powder then crashes the game.
This leaves those two recipes out, but only while plant debris is switched off.

## RedrawFarShadowsEvery

The game draws the shadows of everything far away again for every single frame.
Set this to 2 or 3 and it only redraws them every second or third frame. 1 is vanilla, and the default.

## SmallWorlds

Lets you save a world in a smaller format that only opens with MikeFix. It's still being tested, so make a backup first.
Use `/smallworld enable` in a world to make it small, and `/smallworld disable` to make it normal again.

## SmallWorldsOnMac

Nobody has tested small worlds on a Mac yet, so they stay closed there until this is on. Does nothing on Windows and Linux.

## SmallWorldReadableByMods

Mods that read the save file themselves, like GhostChunks, find the land of a small world as if it was a normal one. They can't change it.

## SmallWorldWatchDisk

Keeps 64 MB free beside a small world for the last saves, and tells you when the disk is almost full.

## PrepareCreativeSearchLater

The creative inventory's search reads the descriptions of all items in the background while mods are still loading. That can crash the game if a mod isn't done yet.
This waits until all mods are done.

## AcceptCheckedMods

Some mods change the same code as MikeFix, but I've checked that they work together. With this on, MikeFix doesn't step aside for those.

## IgnorePatchesFrom

A list of mods that MikeFix doesn't step aside for, even though they're untested. Use `.mikefix compat` to change it.

## CompatCommand

The `.mikefix compat` command. It shows which mods MikeFix steps aside for.

## ConfigCommand

The `.mikefix config` command, which opens this window. If you turn it off you can only change settings in `mikefix.json`.

## BenchmarkCommand

The `.mikefix benchmark` command. It finds out what makes your game stutter and which settings could help.
