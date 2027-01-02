# What each setting does

Shown when the mouse is over a setting in the window of `.mikefix config`. A heading names the settings its text is for, as they are called in `mikefix.json`.

## UnloadClientAssetsAfterLoad, ClientAssetCategoriesToUnload

The game reads all the files for Blocks, Items, Shapes, and recipes into memory. It then builds them, but keeps the raw files loaded.
This change throws the raw files away once they've been loaded. If they're needed again it will need to read them from disk.
My testing showed an estimated saving of ~350MB.
The second option ClientAssetCategoriesToUnload is a list of categories if you want to be more precise with this feature.

## UnloadShapesAfterLoad

Model shapes are kept in memory for all item/blocks, even after the model is finished.
This fix, like the previous one, cleans them up and if needed will re-load them.
My testing showed about 300MB was saved from this in my pack.
This may cause missing textures or items to look wrong. Report anything you think might be related to me.

## ReleaseUnusedSounds

The game loads every sound even if that sound will never be played.
Unpacks most sounds the first time they are played. It will drop them again after 5m of not being used. Weather and block sounds are exempt for now.
From my testing of the ~340MB of sounds unpacked, around 70MB was in use. This of course, will change world-to-world, but expect some good savings here.

## CompactHeapAfterLoad, CompactHeapAfterLeavingWorld

The game holds onto stuff it just doesn't need. This can be cleared away at minimal cost to the player.
The solution is once you've entered or left a world, do a 5s delayed cleanup that reduces memory. From the memory charts this is the big dropoff at the start.
In testing singleplayer this halved the memory usage after joining.
The catch is the game will freeze once for 4-5s in a big pack as .NET does its housekeeping. That's normal, and with the start settings at the bottom of this page it's more like 1-2s.

## CompressJoinPacket

This one was surprising. The game actually keeps a packet that contains every Block, Item, and Recipe for when a new player joins (even in SP because of LAN).
This change keeps that packet compressed and unzips it only to send it to a joining player.
For my modpack that was about 236MB -> 7 MB.
This one has not been stress tested. So if you use it on a big server please feel free to reach out with feedback.

## PackUnusedStructures

The world generator keeps ruins unpacked in memory that the game has considered. One copy for each direction the ruin can face.
We compress the contents if they haven't been used in ~1m, and only unzip if we need to.
The numbers I saw were around 2.31GB of data down to 1.73GB. This could definitely be improved later on but will require more testing.
Only works while the `ScopeGlobalUnpatchAll` feature is enabled. This is because `ScopeGlobalUnpatchAll` forces other mods to play nice.

## ReturnFreedMemory

This is a Linux issue that sometimes the game frees memory and yet it will stay assigned to it.
Every 5m we run a cleanup that frees this memory.
Depending on some factors in my pack I saw a 250MB decrease here.
If you're on Mac/Windows this does nothing and you don't have to worry about it.

## SpeedUpHandbookRecipes, SpeedUpTranslations

Two issues here. The handbook ingredient search is unoptimized. The handbook would compare every ingredient of every meal, pie, etc with every item in the game. There were also some issues with wildcard searches that would basically look through all the wildcards for matches. It does this twice and is one of the reasons page loading for the handbook can take so long.
The solution is to treat the search as looking through a book's index, rather than page by page. Still has some overhead but not nearly as bad as vanilla.
The numbers on this are pretty insane. On my decently good system the handbook went from 106s -> 3.3s to load on world join.
There are also some fixes here for fixing endless freezes in the handbook when scrolling past entries that use the same recipe code, and then opening an item listed for a meal it can't be a part of.

## NarrowHandbookPages

Opening the handbook normally loops through all the items about 5 times, plus all the recipes, and creatures.
Basically the solution was to link what belongs to where so no more endlessly looping through all the items.
If you play a big modpack opening the hammer recipe is usually a good way to see how bad this is. It went from 5s to open the recipe to around 0.5s. Still could use some work, but much better. These metrics used `LoadHandbookLazily` in tandem.
The more uses an item has, the worse it gets, and this setting helps more.

## SpeedUpBlockSearch

When the game or mods ask for a block, the game does a "all blocks called xyz" call.
Fixed by keeping an index by name so it can jump to the correct entry.
Helps mostly on loading in.
Also helps with hungry animals looking for fruit mash in troughs. In tests it reduced the server's search time from 3.2ms -> 0.14ms for 100 of them. I mean it's like, wow amazing, but like, lol you wouldn't notice it anyways.

## SearchByRarestItem, IndexCraftingRecipes

This one was surprising for sure. When you put an item into the crafting grid, the game checks all the recipes that item is used in. So with a modpack with 10k recipes. That's a pretty big check.
These patches fix this by first looking at all the items in the grid, picking the one with the fewest recipes, and then using those to search for valid recipes first. Then, the search is optimized with a table of x -> y so the search is reduced even more. The average click took 2.6s to find a recipe. With these settings it's reduced to 0.0002s. This is with 132,000 recipes or so.
Note, this one is a SERVER-SIDE-FEATURE. If you only run this on the client, the server will still search the old fashioned way. So this isn't a bug it's a feature™

## RememberBuildingHelp

When you look at an unfinished boat, the game shows you which materials the next stage needs. To do that it goes through every block and item in the game, about three times a second, for as long as the boat is in view.
Now it remembers the answer until the stage changes, or the wood or metal you picked. This works for waterwheels too.
In my pack each check took 9-25ms. Now it's 0.2ms at most.

## RememberOreVeins

When generating new land, the game works out the ore veins of the 48 columns around each column. Then it moves on to the next one and works most of those out all over again.
This works out each column once and remembers it. The ore stays in the exact same places, so it maintains 1-1 vanilla parity.
This step went from 3.15s -> 1.03s for 817 columns.

## RememberCaves

Same idea as the ore veins. The game follows the same cave from start to end again for each of the 120 columns around it.
Now it follows the cave once and remembers which columns it comes near. 1-1 parity. I compared 817 columns with and without it, and there was no difference.
This step went from 1.14s -> 0.22s for 945 columns.

## SkipCompactionOnEntry

The game has its own "Optimize RAM" setting. On the strongest level it does a big memory cleanup at the exact moment you enter the world, and everything freezes for a few seconds.
This skips that one. MikeFix already does its own cleanup 5s later (that's `CompactHeapAfterLoad`).
If you don't use the strongest level this does nothing.

## RestIdleChunkThread

Part of the server prepares land, and it can keep a whole core busy even when there's nothing for it to do.
This lets it rest. In my test it went from 16s of CPU time to 1.4s.
So why is it off? With the thread resting, .NET cleans up memory less often. The game used about 0.6GB more on average and land didn't load any faster. I only did one run of each, so feel free to try it yourself and report back to me.

## SpeedUpTypeLoading, CreateInParallel

One file can have hundreds of variants in it (every wood, every color, etc). The game handled each file on one core, and every variant first copied the data of all the others. After that, blocks and items were created one at a time.
Now the variants are spread over your cores, each one only copies what it needs, and blocks and items are created side by side.
Not every mod can handle that. So MikeFix checks a mod's code first, and if it isn't clearly safe, its blocks are created one after the other like in vanilla.

## SpeedUpRecipeLoading

Each crafting recipe was compared with every other recipe that uses the same ingredient. The more mods you add, the worse this gets.
Now it just notes which recipe uses what and moves on. The recipe variants are also worked out on multiple cores.

## SpeedUpShapeLoading, SpeedUpAtlasImages

Item and creature shapes were read one by one. Shelf shapes were even read again for every single variant. Textures got a whole two threads.
Now they're all read on multiple cores, and each shelf shape is only read once.

## SpeedUpModLoading, SpeedUpJsonPatches

Mods were opened one by one, and in singleplayer their files were read and checked twice. The patches that mods make to game files were also read one by one.
Now they're opened and read on multiple cores, and the check is only done once. Patches are still applied in the same order as vanilla.
It also redraws the loading screen less often.

## SpeedUpModLoadingHooks

Some mods go through every block and item in the game again for each of their own blocks. In a big pack that adds up.
This does the search once and remembers the result.
Right now it covers Food Shelves, Purposeful Storage, Posts and Beams, Butchering, More Piles, Sammiches, A Culinary Artillery, W4RD0's Furniture, Attribute Rendering Library, and the game's own tool molds.
Each of these is tied to the mod versions I checked. If one of them updates, its part switches off until I've checked it again. The mod will still work, just might be a bit slower.

## SpeedUpAssetsPacket

Before your screen can even start loading, the server has to describe every block, item, and recipe to your client. This includes singleplayer. It did that on one core, with pauses in between.
Now it uses multiple cores and skips the pauses.

## PrepareChunkMeshesInParallel

A single core had the job of turning all the land around you into something your graphics card can draw.
Now up to four helpers do the prep work, like reading the blocks and light, and finding which sides are visible. It uses a quarter of your CPU's threads, up to those four. The game still does the final building, so mods can add their parts as usual.
After a teleport in singleplayer, all the land in view that I'd already been to showed up in 1.9s instead of 5.3s. That's together with `RequestSavedLandEarly`. On a server it was 5.2s -> 3.1s. Lower gains than I'd like, but every bit helps.

## PackRegionsOnAllCores

Every 5m the server stands still while it packs the map data for the save file. In singleplayer that means animals and block changes stop for a moment.
Now the packing is done on multiple cores. The save itself is the same.
Together with `NoticePauseSooner` the pause went from 98ms -> 68ms while standing still, 76ms -> 37ms after building, and 162ms -> 141ms after exploring. That's one run each, and doesn't include the time your disk takes. Sadly the gains are minimal and this is an area to improve on.

## ShareInBackground

This one speeds up my mod. MikeFix looks for identical data and merges it (see "Less work" below), and that took about 4s of loading.
Now it does that in the background once you're in the world. A dedicated server does it before it opens. Imagine your fix mod needing fixes to fix itself because it's so bloated. That's funny.

## PrepareCraftingIndex

The fast crafting search needs a table of all the recipes, and that has to be made once per world.
This makes it in the background after loading, so your first click in the crafting grid doesn't have to wait for it.
It only saves about 0.15s on that one click (with 135,000 recipes), but one of the models was like "it's free real estate" and land costs money. So I took it.

## ShareIdenticalCollectibleAttributes, ShareIdenticalStackAttributes, ShareIdenticalBlockSounds, ShareDisplaySelectionBoxes

Every variant of a block has its own full copy of the same information, sounds, and outline boxes.
This finds the identical ones and lets them share a single instance.
In my pack 64,072 of 78,365 blocks and items could share their data. For the sounds it was 125,438 of 125,670, or about 70MB.
The catch is if a mod changes one block's data while you play, it changes for all the blocks that share it. If a mod misbehaves like that, turn off the matching setting.

## ShareIdenticalRecipeIngredients

Same thing for recipes. Every slot of every recipe has its own copy of its ingredient, even if thousands of them want the same stick.
Now identical ingredients share one copy. In my pack that was 887,709 of 910,106 recipe slots.
Same catch as with the blocks and items. Hopefully this doesn't have issues, but if it does. Report them to me.

## ShareIdenticalEntityBehaviors, ShareIdenticalKeyframes, SmallerAnimators

And again for creatures. Related creatures repeat the same behavior settings and the same animations. The game also makes each creature's animation tables much bigger than its body needs.
This shares what's identical, and sizes the tables to the body.
In my pack 1,575,637 of 1,645,926 animation positions were duplicates. The smaller tables save about 17MB.

## ShareBetweenServerAndClient

Singleplayer is really a server and a client in one package, each of them has its own copy of the same data.
Now they both use one copy. That saved about 310MB in my pack.
The catch is similar to the ones above. If a mod changes that data while you play, it changes for both sides.

## ShareHandbookDummyInventory, ShareHandbookPageInventory

For the handbook, every block and item has its own invisible smelting inventory. Then every page has another invisible one on top of that.
Now there's one shared inventory for each purpose.
In my pack about 165,000 smelting inventories went down to one per side (client and server). The page ones were another 27MB.

## StripJsonLineInfo, ForgetJsonTexts

For every value the game reads from a file, it remembers which line it was on. That only ever shows up in some error messages. It also holds onto whole texts it made from that data until you close the game.
This keeps neither. The texts were 43MB in my pack. I haven't measured the line numbers on their own.
The catch is some error messages about mod files won't tell you the line anymore. If you're making a mod you may want to turn `StripJsonLineInfo` off. If you're getting an error from another mod's JSON also turn this off for better debugging.

## ShrinkModIcons, TrimStructureSchematics

The icons in the mod list are kept in memory several times at full size, up to 16MB each. This shrinks them to 256 pixels at most once a world has loaded. That saves about 0.3GB. For icons.
Structures also hold onto the extra space they needed while being rotated. Freeing that saves another 70-77MB.

## LoadHandbookLazily, SpeedUpHandbookSearch

The handbook list only showed up once every description was written, even though only the text search needs those. Pages did the same thing, you saw nothing until every part of it was finished.
Now the list shows up as soon as the names are ready, and a page opens right away while its recipes fill in.
Opening the handbook or switching tabs also counted as a search for nothing, and the game would count a match at every letter of every page. Fixing that went from 443ms -> 2ms.
All in all, opening the handbook went from 0.65s -> 0.07s.

## SpeedUpCrafting

While collecting possible recipes, the game compared each one with every recipe already on the list. So twice the recipes meant four times the wait. Shift + click did it all again for every single item crafted.
Now it just looks up whether a recipe is already on the list.
This alone took a search from about 1.5s -> 0.01s. The rest comes from the two crafting settings in "Saves processor time", and those need this one to be on.
For some context, before I had any of the crafting fixes, a two hour test with my pack froze for up to 71s while crafting.

## LazyInventoryMeshes

While loading, the game builds the inventory model of every block and item, even though you'll only ever see a few of them.
Now each one is built the first time it's shown. This saves loading time and graphics memory.
Your graphics memory will still go up as you look at more items. That's normal.

## SpeedUpLaunchTasks, SpeedUpAssetLocations

The game did one loading step per frame, no matter how short that step was. Now it does as many as it can fit into 40ms.
The other one is about names like `game:stick`. Whenever the loading threads handled one, they had to queue up for one shared list. Now each thread has a small list of its own.

## RequestSavedLandEarly

After a teleport or while flying, the game asks for saved land ring by ring, and waits in between.
Now it asks for a lot of finished pieces at once. Land that still has to be generated is left to the game, so it comes out the same.
The numbers for this are under "Land that appears slowly".
This one is singleplayer only. It's a decent time saver. Still a W.i.P though.

## SpeedUpNewLandLight

To light new land, the game looks up every single block and its neighbors one at a time, and locks the data every time it does.
Now it takes a whole column at once, works out the light, and writes it back. The light is the same.
This step went from 1.74s -> 0.34s for 697 columns. This will need testing. If you have light issues, contact me.

## RememberStructureBlocks, FasterStructureTexts, FasterChiselledTurning

The first time the game considers a ruin, it turns it in all four directions, block by block. That includes every chest, sign, and chiseled block.
Now each kind of block is only looked up once, and the contents are turned in a simpler way. You get the same ruins.
This went from 2.99s -> 2.11s for 1,789 structures. Probably can be optimized more in the future. We'll see.

## TrimChunkMeshCopies

For every piece of land it draws, the game copied a buffer of up to 1MB, even if only a little of it was used.
Now it only copies the used part.
Drawing everything in view again made about 250MB of garbage instead of 2,420MB, and took 1.3-1.4s instead of 1.8-1.9s.

## NoticePauseSooner

Before saving, the server waits until all its other parts have stopped, and it only checks on them every 10ms.
Now it checks every 1ms at first. That's the whole fix.
The numbers for this are under "The autosave pause: packing the map".

## PreventInvalidMotionCrash

The game shuts down when a player's movement stops being a valid number. This hit my pack 22 times since May, and 21 of those were without MikeFix. So it's not me (I hope).
Instead of crashing, this stops you for a moment and repairs the values.
I still don't know what causes it. If it happens, you'll get a chat message (once per session) asking you to send your log to @MikeTheShadow on Discord. Please do that before you start the game again, I can't reproduce this bug for the life of me.
This has only been checked in automated tests so far. I haven't seen it happen during regular play (yet).

## PreventMissingLiquidCrash

The game shuts down when the handbook draws a recipe that needs a liquid from a mod you don't have.
Now the container shows up empty, and the log tells you which liquid is missing.
One example is the porcelain oil lamps from Bricklayers. They ask for an olive oil that doesn't exist.

## PreventBrokenPageCrash

The game also shuts down when you open the page of an item that has a mistake in its data. Usually that's a recipe naming an item that isn't there.
Now you get a message on that page instead, with a link to your logs folder.
In my pack this was 19 of 50,153 pages. So unlikely but the game will better equip you to handle it.

## FinishSavingBeforeClosing

If you close the window while you're in a singleplayer world, the game doesn't wait until it has saved. You can lose everything since the last autosave, and those are every 5m.
This keeps the window open until the save is done. It also works when you log out or shut down your computer.
The game also often crashed at logout or shutdown, even when playing on someone else's server. Now it closes properly.
If saving ever hangs, wait two minutes and close the window again. That closes it anyway. I mostly added this because I didn't want people blaming their bad closing habits on this mod.

## DrawChunksAfterPause

Sometimes a piece of land just never shows up, or it keeps showing old blocks after something there changed. This one is a vanilla bug.
When a lot of lights change at once, the game pauses drawing for a split second. If it had just grabbed a piece of land to draw, it drops it and never picks it up again. Sigh.
Now it waits for the pause to end and then draws it.
It's rare, but MikeFix probably made it show up more, since land comes in faster. I saw it in 5 of 26 test runs with MikeFix, and 0 of 8 without.
To test the fix I forced a ton of extra pauses. Vanilla lost a piece of land in both runs. With the fix, none in 12 teleports. That was on the 1.23 release candidate, but 1.22 has the exact same code there.

## FreeMenuMusic, FreeSentChunks, FixInventoryGridLeak

All three of these are freed now:

- The main menu music stays in memory while you play. That's 38MB.
- The server holds onto the land it last sent to players. That's 10MB.
- Each time the creative inventory is rebuilt, the old one stays. That's 33MB.

## DetachOldLogWatchers, ClearStaleStaticReferences, LeaveAloneModIds

After you leave a world, some part of the game or a mod often still points to it. That keeps the whole world in memory.
`DetachOldLogWatchers` is on, and cuts the links that go through the game's log.
`ClearStaleStaticReferences` is off, and also clears the links that mods hold. In my test the game data in memory at the main menu went from 3.8GB -> 0.35GB. It's off because it changes data inside other mods. If a mod sets something up only once per start of the game, it would be missing in your next world. If you want to test this for me, you can report it to me directly.
With that one off, an old world can stay in memory until you load the next one or close the game.
`LeaveAloneModIds` is a list of mods that neither of these will touch. It's empty by default. If you have a mod you know does something funky at the start of the game. Put it here.

## ScopeGlobalUnpatchAll

When a world closes, some mods remove their changes to the game in a way that removes every other mod's changes too (reeeeeeeeeee). Two mods in my pack do this.
This forces them to play by the RULES. Gravity is a law. I obey the law.
`PackUnusedStructures` only works while this is on.

## LogWhenSteppingAside

When another mod changes the same code as MikeFix, I leave that part to the game so the other mod works.
This writes it in the log, with the setting and the name of the mod. If something is still slow, a quick log search for MikeFix will probably show you if there are any conflicts.

## RepairBiodiversityTreesRecipes

The recipes for the large sail and the large gear section ask for planks in a way the game never finds. So you can't craft them, and opening the handbook page of either one crashes the game.
This lets those recipes take any plank.
It's already fixed in the mod's source code, it just hasn't been released yet.

## RepairExpandedMatterRecipes

Two recipes for blasting powder need plant debris, but Wildcraft switches plant debris off. Opening the handbook page of blasting powder then crashes the game.
This leaves those two recipes out, but only while plant debris is switched off. The same recipes with rot still work.

## RedrawFarShadowsEvery

The game draws the shadows of everything far away again for every single frame.
Set this to 2 or 3 and it only redraws them every second or third frame. 1 is vanilla, and the default.
On 3 my graphics card spent about 0.7ms per frame on them instead of 2ms (shadow quality 4).
The catch is that moving shadows far away get jerky below about 120fps. It also does nothing on the lowest shadow quality.
I'm not happy with this one. It might be removed at a later date.

## PrepareCreativeSearchLater

The creative inventory's search reads the descriptions of all items in the background while mods are still loading. That can crash the game if a mod isn't done yet.
This waits until all mods are done. The search is ready a little later.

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
