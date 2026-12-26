#!/usr/bin/env bash
# Starts Vintage Story with three .NET settings that a mod can't change once the game runs. See "Loading a world" in README.md.
#   gcServer=1                   clean memory on several cores
#   GCHeapCount=8                but not on every core: that makes for shorter pauses while playing
#   TC_CallCountingDelayMs=0     optimise code that is used a lot right away, not only once loading has calmed down
export DOTNET_gcServer=1 DOTNET_GCHeapCount=8 DOTNET_TC_CallCountingDelayMs=0
exec "${VINTAGE_STORY_START:-/usr/bin/vintagestory}" "$@"
