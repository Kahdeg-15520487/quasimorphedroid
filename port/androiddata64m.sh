#!/bin/bash
# Build the Android data tree for the arm64-v8a **Mono** APK (port/build64m.sh packs it): the game
# runs on Unity's Mono through runtime/mono64's bridge, on the IL2CPP arm64 player (docs/mono-arm64.md).
#   SRC=build/ported-full-small port/androiddata32.sh
# pmunity android-data fixes the platform/settings, then two local steps run on top:
#   winbcl.py     swap the Windows class libraries for unityjit-linux (android-data does not fetch
#                 Unity's Windows installer, so it ships the game's win32 mscorlib otherwise)
#   gen_metadata.py  register our QuasimorphDroid shim in ScriptingAssemblies.json and add its
#                 Boot entry (RuntimeInitializeOnLoads.json), keeping the original order of the rest
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
GAME=${GAME:-/mnt/fast_af/SteamLibrary/steamapps/common/Quasimorph/Quasimorph_Data}
PY=${PY:-$HOME/miniconda3/bin/python}
SHIM_DIR=${SHIM_DIR:-$ROOT/port/shim/bin/Release/netstandard2.1}
MONO_PROFILES=${MONO_PROFILES:-$ROOT/build/mono_profiles/unityjit-linux}
SRC=${SRC:-$ROOT/build/ported-full-res-full}
# materialise <game data> + build/ported the first time (port/overlay.sh)
[ -d "$SRC" ] || "$ROOT/port/overlay.sh"
OUT=${OUT:-$ROOT/build/android64m}
cd "$ROOT/tools/portmaster-unity/convert"

timeout 1800 "$PY" -m pmunity android-data \
  --src "$SRC" \
  --pkg "$ROOT/build/player64" --mono64 \
  --out "$OUT" \
  --pack none --name workspace \
  --managed-file "$ROOT/build/work/Managed/Assembly-CSharp.dll" \
  --managed-file "$ROOT/build/work/Managed/0Harmony.dll" \
  --managed-file "$SHIM_DIR/QuasimorphDroid.dll" \
  --managed-file "$SHIM_DIR/ZstdSharp.dll" \
  --drop-missing-assembly Rewired_Windows.dll 2>&1 | tail -6

# the Addressables catalog still holds the CRCs of the earlier (source tree / Steam) bundles:
# Unity refuses a bundle whose CRC does not match ("CRC Mismatch ... Will not load AssetBundle",
# then Addressables "Invalid path in AssetBundleProvider" -> the game's "Failed to load game"
# dialog when the first raid loads its actor visuals). port/catalogcrc.py rewrites them.
"$PY" "$ROOT/port/catalogcrc.py" "$OUT/workspace/assets" "$GAME/StreamingAssets/aa" "$OUT/.android_data_state.json" || true

DATA="$OUT/workspace/assets/bin/Data"
"$PY" "$ROOT/port/winbcl.py" "$DATA/Managed" "$MONO_PROFILES" | head -1
"$PY" "$ROOT/port/gen_metadata.py" "$DATA" "$GAME/ScriptingAssemblies.json" | head -3
echo "android64m data tree ready: $DATA"

# android-data hard-links unchanged files from --src: break those links before our edits
# (winbcl/gen_metadata/shaderfix/playersettings) or they would modify the shared source tree
"$ROOT/port/delink.sh" "$DATA"

# undo Direct3D-only choices in the translated GLES3 programs (NDC->UV flips, reversed Z) - port/shaderfix.py
# ($DATA, not a fixed path: this script used to patch the armv7 tree, which left the Mono-on-arm64
#  tree with the desktop HDR setting and unpatched shaders - the phone showed a green cast.)
"$PY" "$ROOT/port/shaderfix.py" "$DATA" | tail -1
# HDR display output off (the Windows build enables it; HDR phones showed an oversaturated picture) - port/playersettings.py
"$PY" "$ROOT/port/playersettings.py" "$DATA"

# `pmunity convert` only rewrites Texture2D, so the two 2048x2048 RGB565 skyboxes are still shipped
# raw (50 MB each). Re-encode the Cubemaps to ASTC 6x6 (port/cubemapfix.py): 100 MB -> 22 MB.
"$PY" "$ROOT/port/cubemapfix.py" "$DATA" | tail -3
