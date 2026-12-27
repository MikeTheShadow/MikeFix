#!/usr/bin/env bash
# Build a Release zip: Releases/mikefix_<version>.zip
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"

export VINTAGE_STORY="${VINTAGE_STORY:-/opt/vintagestory}"
dotnet="${DOTNET:-$( [[ -x "$HOME/.dotnet/dotnet" ]] && echo "$HOME/.dotnet/dotnet" || echo dotnet )}"

version=$(python3 -c "import json;print(json.load(open('MikeFix/modinfo.json'))['version'])")
out="MikeFix/bin/Release/Mods/mod"
rm -rf "$out"
"$dotnet" build MikeFix/MikeFix.csproj -c Release -nologo -v quiet

mkdir -p Releases
zip_path="$PWD/Releases/mikefix_${version}.zip"
rm -f "$zip_path"
(cd "$out" && zip -q -X -r "$zip_path" MikeFix.dll MikeFix.runtimeconfig.json modinfo.json modicon.png assets)
zip -q -X "$zip_path" LICENSE LICENSE-EXCEPTION.txt
unzip -l "$zip_path"
