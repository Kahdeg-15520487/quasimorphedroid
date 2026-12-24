#!/bin/bash
# Rebuild build/work/Managed (the patched managed tree both APKs use).
#   port/makemanaged.sh                 # Rewired custom platform + shim patches
#   NO_PIXELIZER=1 port/makemanaged.sh  # also disable MGSC.PixelizatorSRF's renderer passes
# dnlib patch (port/patch) -> swap Unity's Windows class libraries for the Unix ones (winbcl.py).
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
GAME=${GAME:-/mnt/fast_af/SteamLibrary/steamapps/common/Quasimorph/Quasimorph_Data}
PY=${PY:-$HOME/miniconda3/bin/python}
DOTNET=${DOTNET:-$HOME/.dotnet/dotnet}
OUT=${OUT:-$ROOT/build/work/Managed}
MODULE=${MODULE:-$ROOT/build/player64/Variations/il2cpp/Managed}
MONO_PROFILES=${MONO_PROFILES:-$ROOT/build/mono_profiles/unityjit-linux}
PATCHER_EXE=$ROOT/port/patch/bin/patch-selfcontained
PATCHER=$(ls "$ROOT"/port/patch/bin/Release/net*/patch.dll 2>/dev/null | head -1 || true)

rm -rf "$OUT.new"
if [ -x "$PATCHER_EXE" ]; then
  "$PATCHER_EXE" "$GAME/Managed" "$OUT.new" "$MODULE" | tail -6
else
  "$DOTNET" "$PATCHER" "$GAME/Managed" "$OUT.new" "$MODULE" | tail -6
fi
"$PY" "$ROOT/port/winbcl.py" "$OUT.new" "$MONO_PROFILES" | head -1
rm -rf "$OUT.prev"; [ -d "$OUT" ] && mv "$OUT" "$OUT.prev"
mv "$OUT.new" "$OUT"
# 0Harmony: HarmonyX + MonoMod with Android support (port/0harmony.sh). The game's 0Harmony 2.4.3
# has no Android ISystem, so every Harmony.Patch throws NotImplementedException.
if [ -f "$ROOT/build/harmony/0Harmony.452.merged.dll" ]; then
  cp "$ROOT/build/harmony/0Harmony.452.merged.dll" "$OUT/0Harmony.dll"
else
  echo "WARNING: build/harmony/0Harmony.452.merged.dll missing - run port/0harmony.sh" >&2
fi
echo "managed tree: $(ls "$OUT" | wc -l) assemblies -> $OUT"
