#!/bin/bash
# The player package the arm64 Mono route builds its data tree from (pmunity android-data --mono64):
# Unity's arm64 IL2CPP player *libs* (the engine libunity.so/libmain.so the bridge sits under), its
# engine modules (Variations/il2cpp/Managed, 83 DLLs in 6000.6: the assemblies whose internal calls
# that libunity registers) and the player's "unity default resources" (Unity 6: under
# Data/Resources/). The class libraries (mscorlib, System.*) come from the game's own Managed folder
# through port/winbcl.py, as on the armv7 build.
#
#   port/player64.sh          -> build/player64 (validated if already there, else fetched)
#
# A complete package is left untouched; when it is absent (or incomplete) it is fetched into OUT
# with pmunity player fetch (NSIS range requests: only the files above, about 13 MB).
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
VERSION=${VERSION:-6000.6.0f1}
OUT=${OUT:-$ROOT/build/player64}
ABI=arm64-v8a
PY=${PY:-$HOME/miniconda3/bin/python}
CONVERTER=$ROOT/tools/portmaster-unity/convert

validate() {
  local ok=0
  [ -f "$OUT/Variations/il2cpp/Release/Libs/$ABI/libunity.so" ] && \
    [ -f "$OUT/Variations/il2cpp/Release/Libs/$ABI/libmain.so" ] || ok=1
  [ -f "$OUT/Data/Resources/unity default resources" ] || ok=1
  [ "$(ls "$OUT/Variations/il2cpp/Managed"/*.dll 2>/dev/null | wc -l)" -eq 83 ] || ok=1
  if [ -f "$OUT/player.json" ] && ! grep -q "\"version\": \"$VERSION\"" "$OUT/player.json"; then ok=1; fi
  return $ok
}

if validate; then
  echo "player64: $OUT already has the $VERSION il2cpp $ABI player package (left as is)"
else
  if [ -f "$OUT/player.json" ] && ! grep -q "\"version\": \"$VERSION\"" "$OUT/player.json"; then
    echo "player64: $OUT holds another Unity player ($(grep -m1 '"version"' "$OUT/player.json")); use another OUT" >&2
    exit 1
  fi
  echo "== fetching Unity $VERSION il2cpp $ABI player package into $OUT"
  ( cd "$CONVERTER" && "$PY" -m pmunity player fetch "$VERSION" "$OUT" --backend il2cpp --abi "$ABI" --managed )
fi

validate || {
  echo "player64: $OUT is not a complete $VERSION il2cpp $ABI player package (83 Managed DLLs, libs, Data/Resources/unity default resources)" >&2
  exit 1; }
echo "player64: $(ls "$OUT/Variations/il2cpp/Managed"/*.dll | wc -l) engine modules, libs $(ls "$OUT/Variations/il2cpp/Release/Libs/$ABI" | tr '\n' ' ')(Data/Resources/unity default resources)"
