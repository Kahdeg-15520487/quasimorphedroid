#!/bin/bash
# Package the game's plain-file GameData folder (JSON plans + room art: 10k files, 157 MB) for the
# APK. The game reads it with File.ReadAllText/File.ReadAllBytes relative to the working directory,
# so it is not a Unity asset; the shim unpacks this zip into persistentDataPath on first launch and
# chdirs there (port/shim/WorldData.cs).
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
GAME=${GAME:-/mnt/fast_af/SteamLibrary/steamapps/common/Quasimorph}
OUT=${OUT:-$ROOT/build/GameData.zip}
# GAME may point at the install root (.../Quasimorph) or at its data dir (.../Quasimorph_Data, which
# is what the other port scripts take); accept both.
if [ ! -d "$GAME/GameData" ] && [ -d "$(dirname "$GAME")/GameData" ]; then
  GAME=$(dirname "$GAME")
fi
STAGE_DIR=${TMPDIR:-$ROOT/build/tmp}
mkdir -p "$STAGE_DIR"
STAGE=$(mktemp -d "$STAGE_DIR/gamedata.XXXXXX")
trap 'rm -rf "$STAGE"' EXIT

echo "staging GameData from $GAME/GameData"
cp -a "$GAME/GameData" "$STAGE/GameData"
rm -f "$STAGE/GameData/idcounter.txt"        # per-save counter, the game recreates it

(cd "$STAGE" && zip -qr "$OUT" GameData)
ls -la "$OUT"
echo "$(find "$STAGE/GameData" -type f | wc -l) files packed"
