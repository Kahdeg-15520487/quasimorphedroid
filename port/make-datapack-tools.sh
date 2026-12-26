#!/bin/bash
# Build the static converter-tool bundle used by port/makepack.sh outside the author's tree.
#
# Output (not committed): dist/Quasimorph-datapack-tools.zip
# A player extracts it on a PC, installs the Python packages (see makepack --help), then runs:
#
#   python3 -m pip install UnityPy==1.25.4 lz4==4.4.5 astc_encoder_py==0.1.12 pillow==12.3.0 texture2ddecoder==1.0.6
#   ./port/makepack.sh --game "/path/to/steamapps/common/Quasimorph"
#
# The bundle contains only converter code and static Unity/toolchain support files. It contains
# NO Quasimorph data and no mods. It is currently built for Linux x86-64 (pmhlslcc, patch apphost);
# Python and .NET are still requirements on the PC. The full game data is read from the player's
# own Steam installation and never copied into this bundle.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
STAGE=$ROOT/build/tmp/datapack-tools/Quasimorph-datapack-tools
OUT=${OUT:-$ROOT/dist/Quasimorph-datapack-tools.zip}
PY=${PY:-python3}

die() { echo "make-datapack-tools: $*" >&2; exit 1; }
need_dir() { [ -d "$1" ] || die "missing $1 (complete the developer build prerequisites first)"; }
need_file() { [ -f "$1" ] || die "missing $1 (complete the developer build prerequisites first)"; }

need_dir "$ROOT/build/player64/Variations/il2cpp/Managed"
need_dir "$ROOT/build/mono_profiles/unityjit-linux"
need_file "$ROOT/build/harmony/0Harmony.452.merged.dll"
need_file "$ROOT/build/hlslcc/pmhlslcc"
need_file "$ROOT/port/shim/bin/SteamThor/netstandard2.1/QuasimorphDroid.dll"
need_file "$ROOT/port/shim/bin/SteamThor/netstandard2.1/ZstdSharp.dll"
need_file "$ROOT/port/runtime-manifest.json"
PATCHER=$(ls "$ROOT"/port/patch/bin/Release/net*/patch.dll 2>/dev/null | head -1 || true)
[ -n "$PATCHER" ] || die "port/patch prebuilt patch.dll missing"

rm -rf "$STAGE"
mkdir -p "$STAGE"/port/patch "$STAGE"/port/shim/bin/SteamThor/netstandard2.1 "$STAGE"/tools/portmaster-unity \
         "$STAGE"/build/player64 "$STAGE"/build/mono_profiles "$STAGE"/build/harmony "$STAGE"/build/hlslcc

"$PY" - "$ROOT/port/runtime-manifest.json" \
  "$ROOT/port/shim/bin/SteamThor/netstandard2.1/QuasimorphDroid.dll" \
  "$ROOT/port/shim/bin/SteamThor/netstandard2.1/ZstdSharp.dll" \
  "$ROOT/build/harmony/0Harmony.452.merged.dll" <<'PYGEN' || die "tool bundle components do not match this build"
import hashlib, json, sys
m = json.load(open(sys.argv[1], encoding="utf-8"))
def sha(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()
for key, path in (("shim_sha256", sys.argv[2]), ("zstd_sha256", sys.argv[3]), ("harmony_sha256", sys.argv[4])):
    if str(m.get(key, "")) != sha(path):
        raise SystemExit("tool bundle mismatch")
PYGEN

# --- scripts used by makepack.sh
for f in makepack.sh datapack_pack.py datapack_guid.txt runtime-manifest.json convert.sh convert.json overlay.sh \
         makemanaged.sh androiddata64m.sh gamedata.sh delink.sh playersettings.py cubemapfix.py shaderfix.py \
         catalogcrc.py gen_metadata.py winbcl.py player64.sh; do
  need_file "$ROOT/port/$f"
  cp -p "$ROOT/port/$f" "$STAGE/port/$f"
done
# optional app stamp: lets the pack include assets/port-version.txt matching the APK release
for vf in "$ROOT/port/version.txt" "$ROOT"/dist/Quasimorph-thin-arm64.apk.version "$ROOT"/dist/Quasimorph-arm64m-steam-thor.apk.version; do
  if [ -f "$vf" ]; then cp -p "$vf" "$STAGE/port/version.txt"; break; fi
done

# --- Python converter package (only the converter, not tests)
mkdir -p "$STAGE/tools/portmaster-unity/convert"
cp -a "$ROOT/tools/portmaster-unity/convert/pmunity" "$STAGE/tools/portmaster-unity/convert/"
cp -p "$ROOT/tools/portmaster-unity/convert/requirements.txt" "$STAGE/tools/portmaster-unity/convert/"
find "$STAGE/tools/portmaster-unity/convert" -name '__pycache__' -type d -prune -exec rm -rf {} +

# --- prebuilt managed patcher (no source -> makepack does not rebuild it)
PDIR=$(dirname "$PATCHER")
PREL=${PDIR#$ROOT/}
mkdir -p "$STAGE/$PREL"
find "$PDIR" -maxdepth 1 -type f -exec cp -p {} "$STAGE/$PREL/" \; || die "could not copy patcher files"
[ -f "$STAGE/$PREL/patch.dll" ] || die "patcher files missing after copy"

# --- prebuilt SteamThor shim (no csproj -> makepack does not rebuild it)
cp -p "$ROOT/port/shim/bin/SteamThor/netstandard2.1/QuasimorphDroid.dll" \
      "$ROOT/port/shim/bin/SteamThor/netstandard2.1/ZstdSharp.dll" \
      "$STAGE/port/shim/bin/SteamThor/netstandard2.1/"

# --- static Unity/toolchain support
cp -a "$ROOT/build/player64/." "$STAGE/build/player64/"
cp -a "$ROOT/build/mono_profiles/unityjit-linux" "$STAGE/build/mono_profiles/"
cp -p "$ROOT/build/harmony/0Harmony.452.merged.dll" "$STAGE/build/harmony/"
cp -p "$ROOT/build/hlslcc/pmhlslcc" "$STAGE/build/hlslcc/"

cat > "$STAGE/README.txt" <<'EOF'
Quasimorph data-pack tools (PC side)
====================================
This internal build-support bundle is used to build the player-facing data-pack Docker image and
is kept in the build-support pre-release; players do not download it. It only contains converter
code and static Unity/toolchain files, no Quasimorph game data.

Requirements on the PC:
  - Linux x86-64, or WSL on Windows (the bundled pmhlslcc and patcher helpers are Linux binaries)
  - Python 3 with: UnityPy==1.25.4 lz4==4.4.5 astc_encoder_py==0.1.12 pillow==12.3.0 texture2ddecoder==1.0.6
  - .NET 10 runtime for the managed patcher

Run from the extracted Quasimorph-datapack-tools folder:
  python3 -m pip install UnityPy==1.25.4 lz4==4.4.5 astc_encoder_py==0.1.12 pillow==12.3.0 texture2ddecoder==1.0.6
  ./port/makepack.sh --game "/path/to/steamapps/common/Quasimorph"

Output: dist/Quasimorph-data.zip (an import bundle containing Quasimorph-data.obb + manifest.json).
Copy that zip to your Android device, open Quasimorph, choose Import Quasimorph-data.zip, then Play.
Keep the output private: it is derived from your own Steam copy. Do not upload it.
Steam login and game ownership are required.
EOF

mkdir -p "$(dirname "$OUT")"
rm -f "$OUT"
( cd "$(dirname "$STAGE")" && zip -qr "$OUT" "$(basename "$STAGE")" )
ls -lh "$OUT"
echo "tools bundle: $OUT ($(du -sh "$STAGE" | cut -f1) unpacked)"
