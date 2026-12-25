#!/bin/bash
# Build a Quasimorph Android data pack on a PC from your own Steam copy.
#
# This is the *prepared Android data* path: unlike the monolithic APK build it does not build an APK,
# does not need Docker/the Unity editor and does not pack the Unity player, Java code or mods.
# It converts the game data (D3D11 shaders -> GLES3, PC textures -> ASTC, platform retarget,
# Addressables CRCs, managed patches, GameData.zip) and writes an import bundle:
#
#   dist/Quasimorph-data.zip
#     Quasimorph-data.obb   (STORE/aligned zip32, < 2 GiB, fixed unity_obb_guid + converted data)
#     manifest.json         (size/SHA-256/guid/game fingerprint)
#
# The thin Android APK will import that bundle and place the OBB where Unity mounts it. The pack is
# tied to the fixed guid in port/datapack_guid.txt, not to the APK versionCode, so launcher/app
# updates do not require rebuilding it (until the data format or game version changes).
#
# Usage:
#   port/makepack.sh [--game PATH] [--out FILE] [--force] [--repack]
#                    [--no-shim-build] [--python PATH]
#
#   --game PATH     Quasimorph install folder (contains Quasimorph_Data/ and GameData/), or
#                   Quasimorph_Data itself. Defaults to $GAME or the usual Steam library paths.
#   --out FILE      Output bundle. Default: dist/Quasimorph-data.zip
#   --force         Re-run every expensive stage (shader/texture conversion, managed patch,
#                   android-data, packing).
#   --repack        Only repack the already converted build/android64m tree (fast; for iterating on
#                   the packer or a new shim build).
#   --no-shim-build Use the already built SteamThor shim instead of running dotnet build.
#   --mods FILE     Add FILE as assets/mods.zip (default: build/mods.zip if present).
#   --no-mods       Do not embed assets/mods.zip.
#   --app-version FILE  Add FILE as assets/port-version.txt (default: the staged APK stamp if present).
#
# Needs Python 3 with UnityPy==1.25.4, lz4, pillow, texture2ddecoder, astc_encoder_py; .NET to run
# the managed patcher; and the converter support in build/ (hlslcc, player64, mono_profiles,
# harmony). The release tool bundle supplies the static support files; see port/DATAPACK.md.
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd)
LOG=$ROOT/build/datapack.log
mkdir -p "$ROOT/build" "$ROOT/dist"
: > "$LOG"

say() { printf '\n\033[1m== %s\033[0m\n' "$*"; }
die() { printf 'makepack: %s\n' "$*" >&2; exit 1; }
tail_log() { [ -s "$LOG" ] && tail -40 "$LOG" >&2 || true; }

FORCE=0
REPACK_ONLY=0
NO_SHIM_BUILD=0
NO_MODS=0
MODS_FILE=${MODS_FILE:-}
APP_VERSION_FILE=${APP_VERSION_FILE:-}
GAME_ARG=${GAME:-}
OUT=${OUT:-$ROOT/dist/Quasimorph-data.zip}
PY=${PY:-}

while [ $# -gt 0 ]; do
  case "$1" in
    --game) [ $# -ge 2 ] || die "--game needs a path"; GAME_ARG=$2; shift 2 ;;
    --out)  [ $# -ge 2 ] || die "--out needs a path"; OUT=$2; shift 2 ;;
    --force) FORCE=1; shift ;;
    --repack) REPACK_ONLY=1; shift ;;
    --no-shim-build) NO_SHIM_BUILD=1; shift ;;
    --mods) [ $# -ge 2 ] || die "--mods needs a path"; MODS_FILE=$2; shift 2 ;;
    --no-mods) NO_MODS=1; shift ;;
    --app-version) [ $# -ge 2 ] || die "--app-version needs a path"; APP_VERSION_FILE=$2; shift 2 ;;
    --python) [ $# -ge 2 ] || die "--python needs a path"; PY=$2; shift 2 ;;
    -h|--help) sed -n '2,35p' "$0"; exit 0 ;;
    *) die "unknown argument: $1 (try --help)" ;;
  esac
done

# ---------------------------------------------------------------- game location
find_game() {
  local c=$1
  [ -n "$c" ] || return 1
  if [ -f "$c" ]; then c=$(dirname "$c"); fi
  if [ -f "$c/globalgamemanagers" ] && [ -d "$c/Managed" ]; then
    (cd "$c" && pwd); return 0
  fi
  if [ -f "$c/Quasimorph_Data/globalgamemanagers" ]; then
    (cd "$c/Quasimorph_Data" && pwd); return 0
  fi
  return 1
}

DATA=""
if [ -n "$GAME_ARG" ]; then
  DATA=$(find_game "$GAME_ARG") || die "not a Quasimorph install/data folder: $GAME_ARG (need Quasimorph_Data/globalgamemanagers)"
else
  for c in \
    /mnt/fast_af/SteamLibrary/steamapps/common/Quasimorph/Quasimorph_Data \
    "$HOME/.steam/steam/steamapps/common/Quasimorph/Quasimorph_Data" \
    "$HOME/.local/share/Steam/steamapps/common/Quasimorph/Quasimorph_Data" \
    "$HOME/Steam/steamapps/common/Quasimorph/Quasimorph_Data" \
    "$HOME/Library/Application Support/Steam/steamapps/common/Quasimorph/Quasimorph_Data" \
    "/mnt/c/Program Files (x86)/Steam/steamapps/common/Quasimorph/Quasimorph_Data" \
    /mnt/*/SteamLibrary/steamapps/common/Quasimorph/Quasimorph_Data \
    /mnt/*/steamapps/common/Quasimorph/Quasimorph_Data; do
    if DATA=$(find_game "$c"); then break; fi
    DATA=""
  done
  [ -n "$DATA" ] || die "Quasimorph not found; pass --game /path/to/steamapps/common/Quasimorph"
fi
GAME_ROOT=$(dirname "$DATA")
[ -d "$GAME_ROOT/GameData" ] || die "GameData folder not found next to $DATA (pass the Steam Quasimorph root, not just Quasimorph_Data)"
[ -f "$DATA/Managed/Assembly-CSharp.dll" ] || die "missing $DATA/Managed/Assembly-CSharp.dll"
[ -f "$DATA/StreamingAssets/aa/catalog.bin" ] || die "missing $DATA/StreamingAssets/aa/catalog.bin"
[ -f "$DATA/globalgamemanagers" ] || die "missing $DATA/globalgamemanagers"

# ---------------------------------------------------------------- python
if [ -z "$PY" ]; then
  if [ -x "$HOME/miniconda3/bin/python" ]; then PY=$HOME/miniconda3/bin/python
  elif command -v python3 >/dev/null 2>&1; then PY=$(command -v python3)
  elif command -v python >/dev/null 2>&1; then PY=$(command -v python)
  else die "python 3 not found (or pass --python PATH)"; fi
fi
[ -x "$PY" ] || die "python not executable: $PY"
"$PY" - <<'PY' || die "install the missing Python packages with: $PY -m pip install UnityPy==1.25.4 lz4==4.4.5 astc_encoder_py==0.1.12 pillow==12.3.0 texture2ddecoder==1.0.6"
import importlib.util, sys
need = {'UnityPy': 'UnityPy==1.25.4', 'lz4': 'lz4==4.4.5', 'PIL': 'pillow==12.3.0',
        'texture2ddecoder': 'texture2ddecoder==1.0.6', 'astc_encoder': 'astc_encoder_py==0.1.12'}
missing = [pkg for mod, pkg in need.items() if importlib.util.find_spec(mod) is None]
if missing:
    print('makepack: missing python packages: ' + ' '.join(missing), file=sys.stderr)
    sys.exit(1)
PY

DOTNET=${DOTNET:-}
if [ -z "$DOTNET" ]; then
  if [ -x "$HOME/.dotnet/dotnet" ]; then DOTNET=$HOME/.dotnet/dotnet
  elif command -v dotnet >/dev/null 2>&1; then DOTNET=$(command -v dotnet)
  fi
fi

# ---------------------------------------------------------------- static converter support
HLSLCC=${HLSLCC:-$ROOT/build/hlslcc/pmhlslcc}
PLAYER64=${PLAYER64:-$ROOT/build/player64}
MODULE=${MODULE:-$ROOT/build/player64/Variations/il2cpp/Managed}
MONO_PROFILES=${MONO_PROFILES:-$ROOT/build/mono_profiles/unityjit-linux}
HARMONY=${HARMONY:-$ROOT/build/harmony/0Harmony.452.merged.dll}
CONVERTER=$ROOT/tools/portmaster-unity/convert
RUNTIME_MANIFEST=$ROOT/port/runtime-manifest.json
SHIM_CONFIG=SteamThor
SHIM_DIR=$ROOT/port/shim/bin/SteamThor/netstandard2.1
PATCHER=${PATCHER:-}
PATCHER_EXE=$ROOT/port/patch/bin/patch-selfcontained

[ -d "$ROOT/port" ] || die "port/ scripts not found next to $0"
[ -d "$CONVERTER" ] || die "converter tools not found at $CONVERTER (use the release tool bundle or clone the repo with tools/)"
[ -d "$ROOT/port/patch" ] || die "port/patch missing"
[ -f "$ROOT/port/datapack_pack.py" ] || die "datapack_pack.py missing"
[ -f "$ROOT/port/datapack_guid.txt" ] || die "datapack_guid.txt missing"
[ -f "$RUNTIME_MANIFEST" ] || die "port/runtime-manifest.json missing"
MANIFEST_FIELDS=$("$PY" - "$RUNTIME_MANIFEST" <<'PYGEN'
import json, re, sys
m = json.load(open(sys.argv[1], encoding="utf-8"))
if m.get("schema") != 1 or m.get("format") != 1 or m.get("kind") != "quasimorph-data":
    raise SystemExit("runtime manifest schema/format mismatch")
if m.get("package") != "com.quasimorph.droid" or m.get("steam_appid") != 2059170:
    raise SystemExit("runtime manifest package/app mismatch")
vals = []
for k in ("shim_sha256", "zstd_sha256", "harmony_sha256"):
    v = str(m.get(k, ""))
    if not re.fullmatch(r"[0-9a-f]{64}", v):
        raise SystemExit("runtime manifest missing/invalid " + k)
    vals.append(v)
print(" ".join(vals))
PYGEN
) || die "runtime manifest is invalid"
read -r M_SHIM M_ZSTD M_HARMONY <<< "$MANIFEST_FIELDS"
[ -n "$M_SHIM" ] && [ -n "$M_ZSTD" ] && [ -n "$M_HARMONY" ] || die "runtime manifest hashes missing"

if [ ! -x "$HLSLCC" ]; then
  if [ -x "$ROOT/tools/portmaster-unity/tools/hlslcc/build.sh" ]; then
    say "hlslcc: building converter front end"
    ( "$ROOT/tools/portmaster-unity/tools/hlslcc/build.sh" "$ROOT/build/hlslcc" ) >> "$LOG" 2>&1 \
      || { tail_log; die "HLSLcc build failed"; }
  fi
fi
[ -x "$HLSLCC" ] || die "HLSLcc missing at $HLSLCC (needed for the shader step; use the release tool bundle or build tools/portmaster-unity/tools/hlslcc)"
[ -d "$MODULE" ] || die "Android module assemblies missing at $MODULE"
[ -d "$MONO_PROFILES" ] || die "Mono class libraries missing at $MONO_PROFILES (run port/bootstrap_data.sh, or use the release tool bundle)"
if [ ! -f "$HARMONY" ]; then
  if [ -x "$ROOT/port/0harmony.sh" ]; then
    say "harmony: building 0Harmony + libmm_exhelper"
    ( "$ROOT/port/0harmony.sh" ) >> "$LOG" 2>&1 || { tail_log; die "0Harmony build failed"; }
  fi
fi
[ -f "$HARMONY" ] || die "0Harmony build missing at $HARMONY (run port/0harmony.sh, or use the tool bundle)"

if [ -x "$PATCHER_EXE" ]; then
  PATCHER=$PATCHER_EXE
else
  if [ -z "$PATCHER" ]; then
    PATCHER=$(ls "$ROOT"/port/patch/bin/Release/net*/patch.dll 2>/dev/null | head -1 || true)
  fi
  if [ -z "$PATCHER" ] || [ ! -f "$PATCHER" ] || { [ -f "$ROOT/port/patch/Program.cs" ] && [ "$ROOT/port/patch/Program.cs" -nt "$PATCHER" ]; }; then
    [ -n "$DOTNET" ] || die "dotnet not found; it is needed to build/run port/patch"
    say "patcher: building"
    ( cd "$ROOT/port/patch" && "$DOTNET" build -c Release ) >> "$LOG" 2>&1 || { tail_log; die "patcher build failed"; }
    PATCHER=$(ls "$ROOT"/port/patch/bin/Release/net*/patch.dll 2>/dev/null | head -1 || true)
    [ -n "$PATCHER" ] && [ -f "$PATCHER" ] || die "patcher build produced no patch.dll"
  fi
fi

if [ ! -d "$PLAYER64/Variations/il2cpp/Managed" ] || [ ! -f "$PLAYER64/Data/Resources/unity default resources" ]; then
  say "player64: fetching Unity Android player support (~13 MB)"
  ( PY="$PY" "$ROOT/port/player64.sh" ) >> "$LOG" 2>&1 || { tail_log; die "could not fetch player64"; }
fi
[ -d "$PLAYER64/Variations/il2cpp/Managed" ] || die "incomplete player64 at $PLAYER64"

hash_file() {
  "$PY" - "$1" <<'PY'
import hashlib, sys
h = hashlib.sha256()
with open(sys.argv[1], 'rb') as f:
    while True:
        b = f.read(1 << 20)
        if not b: break
        h.update(b)
print(h.hexdigest())
PY
}

# Stable input fingerprint: key Quasimorph_Data files by content, GameData by path/size/mtime.
FINGERPRINT=$("$PY" - "$DATA" "$GAME_ROOT/GameData" <<'PY'
import hashlib, os, sys
data, gd = sys.argv[1], sys.argv[2]
h = hashlib.sha256()
def add(label, p):
    h.update(label.encode()); h.update(b'\0')
    h.update(str(os.path.getsize(p)).encode()); h.update(b'\0')
    with open(p, 'rb') as f:
        while True:
            b = f.read(1 << 20)
            if not b: break
            h.update(b)
for rel in ('app.info', 'globalgamemanagers', 'ScriptingAssemblies.json',
            'Managed/Assembly-CSharp.dll', 'StreamingAssets/aa/catalog.bin'):
    p = os.path.join(data, rel)
    if os.path.isfile(p):
        add('Q:' + rel, p)
    else:
        h.update(('MISSING:' + rel).encode()); h.update(b'\0')
for root, dirs, files in os.walk(gd):
    dirs.sort()
    for fn in sorted(files):
        if fn == 'idcounter.txt': continue
        p = os.path.join(root, fn)
        if not os.path.isfile(p): continue
        rel = os.path.relpath(p, gd).replace(os.sep, '/')
        try: st = os.stat(p)
        except OSError: continue
        h.update(('G:' + rel + '\0' + str(st.st_size) + '\0' + str(st.st_mtime_ns)).encode())
print(h.hexdigest())
PY
)
printf '   game        %s\n' "$DATA"
printf '   data fp     %s\n' "$FINGERPRINT"

STATE=$ROOT/build/datapack-state
mkdir -p "$STATE"

# ---------------------------------------------------------------- stage: convert
CONVERT_STAMP=$STATE/convert.stamp
CONVERT_KEY="$FINGERPRINT $(hash_file "$ROOT/port/convert.json")"
CONVERT_OK=0
if [ "$FORCE" = 0 ] && [ -f "$CONVERT_STAMP" ] && [ "$(cat "$CONVERT_STAMP")" = "$CONVERT_KEY" ] \
   && [ -f "$ROOT/build/ported/.convert-ok" ]; then
  CONVERT_OK=1
fi
# accept a build.sh conversion if it is not older than any raw game file / convert config
if [ "$CONVERT_OK" = 0 ] && [ "$FORCE" = 0 ] && [ -f "$ROOT/build/ported/.convert-ok" ] \
   && [ ! "$ROOT/port/convert.json" -nt "$ROOT/build/ported/.convert-ok" ] \
   && [ -z "$(find "$DATA" -type f -newer "$ROOT/build/ported/.convert-ok" -print -quit 2>/dev/null)" ]; then
  CONVERT_OK=1
  printf '%s\n' "$CONVERT_KEY" > "$CONVERT_STAMP"
fi
if [ "$REPACK_ONLY" = 0 ] && { [ "$FORCE" = 1 ] || [ "$CONVERT_OK" = 0 ]; }; then
  say "convert: shaders (D3D11 -> GLES3) + textures (ASTC)"
  ( GAME="$DATA" OUT="$ROOT/build/ported" HLSLCC="$HLSLCC" PY="$PY" "$ROOT/port/convert.sh" ) >> "$LOG" 2>&1 \
    || { tail_log; die "shader/texture conversion failed (see $LOG)"; }
  touch "$ROOT/build/ported/.convert-ok"
  printf '%s\n' "$CONVERT_KEY" > "$CONVERT_STAMP"
elif [ "$REPACK_ONLY" = 0 ]; then
  say "convert: reusing build/ported"
fi

# ---------------------------------------------------------------- stage: managed
MANAGED_STAMP=$STATE/managed.stamp
MANAGED_KEY="$FINGERPRINT $(hash_file "$HARMONY") $(hash_file "$PATCHER") $(hash_file "$ROOT/port/makemanaged.sh")"
MANAGED_OK=0
if [ "$FORCE" = 0 ] && [ -f "$MANAGED_STAMP" ] && [ "$(cat "$MANAGED_STAMP")" = "$MANAGED_KEY" ] \
   && [ -f "$ROOT/build/work/Managed/Assembly-CSharp.dll" ]; then
  MANAGED_OK=1
fi
if [ "$REPACK_ONLY" = 0 ] && { [ "$FORCE" = 1 ] || [ "$MANAGED_OK" = 0 ]; }; then
  say "managed: patching game assemblies"
  ( GAME="$DATA" OUT="$ROOT/build/work/Managed" MODULE="$MODULE" MONO_PROFILES="$MONO_PROFILES" \
    PY="$PY" DOTNET="$DOTNET" "$ROOT/port/makemanaged.sh" ) >> "$LOG" 2>&1 \
    || { tail_log; die "managed patch failed (see $LOG)"; }
  printf '%s\n' "$MANAGED_KEY" > "$MANAGED_STAMP"
elif [ "$REPACK_ONLY" = 0 ]; then
  say "managed: reusing build/work/Managed"
fi

# ---------------------------------------------------------------- shim (after managed: the csproj references build/work/Managed)
if [ "$NO_SHIM_BUILD" = 0 ] && [ -f "$ROOT/port/shim/QuasimorphDroid.csproj" ] && [ -n "$DOTNET" ]; then
  say "shim: building $SHIM_CONFIG"
  ( cd "$ROOT/port/shim" && "$DOTNET" build -c "$SHIM_CONFIG" ) >> "$LOG" 2>&1 || { tail_log; die "shim build failed"; }
fi
[ -f "$SHIM_DIR/QuasimorphDroid.dll" ] || die "shim missing at $SHIM_DIR/QuasimorphDroid.dll (run dotnet build -c $SHIM_CONFIG in port/shim, or use the tool bundle)"
[ -f "$SHIM_DIR/ZstdSharp.dll" ] || die "ZstdSharp.dll missing at $SHIM_DIR/ZstdSharp.dll"
SHIM_SHA=$(hash_file "$SHIM_DIR/QuasimorphDroid.dll")
ZSTD_SHA=$(hash_file "$SHIM_DIR/ZstdSharp.dll")
[ "$SHIM_SHA" = "$M_SHIM" ] || die "tool bundle mismatch (shim); use the matching Quasimorph data-pack tools"
[ "$ZSTD_SHA" = "$M_ZSTD" ] || die "tool bundle mismatch (support library); use the matching Quasimorph data-pack tools"
[ "$(hash_file "$HARMONY")" = "$M_HARMONY" ] || die "tool bundle mismatch (support library); use the matching Quasimorph data-pack tools"
printf '   shim        %s (%s)\n' "$SHIM_CONFIG" "${SHIM_SHA:0:12}"

# ---------------------------------------------------------------- stage: GameData.zip
GD_STAMP=$STATE/gamedata.stamp
GD_KEY="$FINGERPRINT $(hash_file "$ROOT/port/gamedata.sh")"
GD_OK=0
if [ "$FORCE" = 0 ] && [ -f "$GD_STAMP" ] && [ "$(cat "$GD_STAMP")" = "$GD_KEY" ] \
   && [ -f "$ROOT/build/GameData.zip" ]; then
  GD_OK=1
fi
if [ "$REPACK_ONLY" = 0 ] && { [ "$FORCE" = 1 ] || [ "$GD_OK" = 0 ]; }; then
  say "gamedata: packing GameData/ -> GameData.zip"
  ( GAME="$GAME_ROOT" OUT="$ROOT/build/GameData.zip" PY="$PY" "$ROOT/port/gamedata.sh" ) >> "$LOG" 2>&1 \
    || { tail_log; die "GameData packing failed (see $LOG)"; }
  printf '%s\n' "$GD_KEY" > "$GD_STAMP"
elif [ "$REPACK_ONLY" = 0 ]; then
  say "gamedata: reusing build/GameData.zip"
fi

# ---------------------------------------------------------------- stage: overlay + android-data
if [ "$REPACK_ONLY" = 0 ]; then
  say "overlay: materialising converted game data"
  ( GAME="$DATA" SRC="$ROOT/build/ported" OUT="$ROOT/build/ported-full-res-full" \
    "$ROOT/port/overlay.sh" ) >> "$LOG" 2>&1 || { tail_log; die "overlay failed (see $LOG)"; }

  ANDROID_STAMP=$STATE/android.stamp
  ANDROID_KEY="$FINGERPRINT $(cat "$MANAGED_STAMP") $(cat "$CONVERT_STAMP") $SHIM_SHA $ZSTD_SHA $(hash_file "$ROOT/port/androiddata64m.sh") $(hash_file "$ROOT/port/winbcl.py") $(hash_file "$ROOT/port/gen_metadata.py") $(hash_file "$ROOT/port/catalogcrc.py") $(hash_file "$ROOT/port/shaderfix.py") $(hash_file "$ROOT/port/playersettings.py") $(hash_file "$ROOT/port/cubemapfix.py")"
  ANDROID_OK=0
  if [ "$FORCE" = 0 ] && [ -f "$ANDROID_STAMP" ] && [ "$(cat "$ANDROID_STAMP")" = "$ANDROID_KEY" ] \
     && [ -f "$ROOT/build/android64m/workspace/assets/bin/Data/globalgamemanagers" ]; then
    ANDROID_OK=1
  fi
  if [ "$FORCE" = 1 ] || [ "$ANDROID_OK" = 0 ]; then
    say "android-data: retargeting platform/shaders/textures and metadata"
    ( GAME="$DATA" PY="$PY" SRC="$ROOT/build/ported-full-res-full" OUT="$ROOT/build/android64m" \
      SHIM_DIR="$SHIM_DIR" MONO_PROFILES="$MONO_PROFILES" "$ROOT/port/androiddata64m.sh" ) >> "$LOG" 2>&1 \
      || { tail_log; die "android-data failed (see $LOG)"; }
    printf '%s\n' "$ANDROID_KEY" > "$ANDROID_STAMP"
  else
    say "android-data: reusing build/android64m"
  fi
fi

# ---------------------------------------------------------------- stage: pack
ASSETS=$ROOT/build/android64m/workspace/assets
[ -f "$ASSETS/bin/Data/globalgamemanagers" ] || die "converted data missing at $ASSETS/bin/Data (run without --repack)"
[ -f "$ROOT/build/GameData.zip" ] || die "GameData.zip missing; run without --repack"
# Cached and --repack workspaces can predate the verified shim.
cp "$SHIM_DIR/QuasimorphDroid.dll" "$ASSETS/bin/Data/Managed/QuasimorphDroid.dll" || die "cannot stage runtime shim"
OUT_ABS=$("$PY" -c 'import os,sys; print(os.path.abspath(sys.argv[1]))' "$OUT")
mkdir -p "$(dirname "$OUT_ABS")"
say "pack: Quasimorph-data.zip (OBB + manifest)"
PACK_OUT=$ROOT/build/datapack-pack.out
: > "$PACK_OUT"
EXTRA_ARGS=()
if [ "$NO_MODS" = 0 ]; then
  [ -n "$MODS_FILE" ] || MODS_FILE=$ROOT/build/mods.zip
  [ -f "$MODS_FILE" ] && EXTRA_ARGS+=(--extra "assets/mods.zip=$MODS_FILE")
fi
if [ -z "$APP_VERSION_FILE" ]; then
  for c in "$ROOT/port/version.txt" "$ROOT"/dist/Quasimorph-thin-arm64.apk.version "$ROOT"/dist/Quasimorph-arm64m-steam-thor.apk.version; do
    if [ -f "$c" ]; then APP_VERSION_FILE=$c; break; fi
  done
fi
[ -n "$APP_VERSION_FILE" ] && [ -f "$APP_VERSION_FILE" ] && EXTRA_ARGS+=(--extra "assets/port-version.txt=$APP_VERSION_FILE")
"$PY" "$ROOT/port/datapack_pack.py" \
  --assets "$ASSETS" \
  --gamedata "$ROOT/build/GameData.zip" \
  --guid-file "$ROOT/port/datapack_guid.txt" \
  --out "$OUT_ABS" \
  --source-data "$DATA" \
  --source-fingerprint "$FINGERPRINT" \
  --runtime-manifest "$RUNTIME_MANIFEST" \
  --shim-sha256 "$SHIM_SHA" \
  --converter "quasimorph-datapack 1" ${EXTRA_ARGS[@]+"${EXTRA_ARGS[@]}"} > "$PACK_OUT" 2>&1 || { cat "$PACK_OUT" >&2; cat "$PACK_OUT" >> "$LOG"; die "packing failed"; }
cat "$PACK_OUT" | tee -a "$LOG"
printf '\n'
printf 'Done: %s (%s)\n' "$OUT_ABS" "$(du -h "$OUT_ABS" | cut -f1)"
printf 'Pack sha256: %s\n' "$("$PY" - "$OUT_ABS" <<'PY'
import hashlib, sys
h = hashlib.sha256()
with open(sys.argv[1], 'rb') as f:
    while True:
        b = f.read(1 << 20)
        if not b: break
        h.update(b)
print(h.hexdigest())
PY
)"
printf 'Transfer this bundle privately to the Android device; it contains game data from your Steam copy.\n'
