#!/usr/bin/env bash
# Build the test mod: Releases/playlog_1.0.0.zip
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
dotnet="${DOTNET:-$( [[ -x "$HOME/.dotnet/dotnet" ]] && echo "$HOME/.dotnet/dotnet" || echo dotnet )}"
rm -rf bin/mod
"$dotnet" build PlayLog.csproj -c Release -nologo -v quiet
mkdir -p ../../Releases
out="$PWD/../../Releases/playlog_1.0.0.zip"
rm -f "$out"
(cd bin/mod && zip -q -X "$out" PlayLog.dll modinfo.json)
unzip -l "$out"
