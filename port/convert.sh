#!/bin/bash
# Shaders (D3D11 -> GLES3/GLES3.1) + textures (BC/RGBA -> ASTC) for the Android player.
# Uses the vendored portmaster-unity converter; output goes to build/ported and is overlaid on the
# game data by port/build.sh.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
GAME=${GAME:-/mnt/fast_af/SteamLibrary/steamapps/common/Quasimorph/Quasimorph_Data}
CONVERTER=$ROOT/tools/portmaster-unity/convert
OUT=${OUT:-$ROOT/build/ported}
HLSLCC=${HLSLCC:-$ROOT/build/hlslcc/pmhlslcc}
PY=${PY:-$HOME/miniconda3/bin/python}

if [ ! -x "$HLSLCC" ]; then
  echo "HLSLcc missing at $HLSLCC — run tools/portmaster-unity/tools/hlslcc/build.sh $ROOT/build/hlslcc" >&2
  exit 1
fi

export PMHLSLCC=$HLSLCC
mkdir -p "$OUT"
cd "$CONVERTER"
"$PY" -m pmunity convert "$GAME" "$OUT" \
  --config "$ROOT/port/convert.json" --steps shaders,textures
echo "converted data: $OUT"
