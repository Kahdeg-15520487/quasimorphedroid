#!/bin/bash
# Materialise the source data tree for `pmunity android-data`:
#   <game data>  +  build/ported (converted shaders/textures) overlaid on top.
#
# It has to be a REAL copy, not a symlink farm: android-data rewrites the serialized files in place
# (platform, graphics APIs, inlined streams, resources), and writing through symlinks would corrupt
# the installed game.
#
#   port/overlay.sh                     # -> build/ported-full-res-full   (full-resolution textures)
#   SRC=build/ported OUT=build/ported-full port/overlay.sh
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
GAME=${GAME:-/mnt/fast_af/SteamLibrary/steamapps/common/Quasimorph/Quasimorph_Data}
SRC=${SRC:-$ROOT/build/ported}
OUT=${OUT:-$ROOT/build/ported-full-res-full}
FORCE=${FORCE:-}

if [ ! -d "$GAME" ]; then
  echo "overlay: game data not found at $GAME (set GAME=...)" >&2
  exit 1
fi
if [ ! -d "$SRC" ]; then
  echo "overlay: $SRC missing - run port/convert.sh first" >&2
  exit 1
fi

if [ -d "$OUT" ] && [ -z "$FORCE" ] && [ "$OUT" -nt "$SRC" ] && [ -e "$OUT/.overlay-ok" ]; then
  echo "overlay: $OUT is up to date ($(du -sh "$OUT" | cut -f1))"
  exit 0
fi

echo "== copying game data ($GAME) -> $OUT"
rm -rf "$OUT"
mkdir -p "$OUT"
# -a keeps the layout; --reflink=auto uses copy-on-write where the filesystem supports it
cp -a --reflink=auto "$GAME"/. "$OUT"/

echo "== overlaying converted data ($SRC)"
cp -a --reflink=auto "$SRC"/. "$OUT"/

date > "$OUT/.overlay-ok"
echo "overlay: done -> $OUT ($(du -sh "$OUT" | cut -f1))"
