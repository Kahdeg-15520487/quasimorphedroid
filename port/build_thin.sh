#!/bin/bash
# Build the thin arm64-v8a APK for Quasimorph.
#
# Unlike the old self-contained development APKs, this APK contains NO game data:
#   - Unity 6000.6 arm64 player libs + the arm64 Mono bridge
#   - our native LauncherActivity (imports Quasimorph-data.zip into Android/obb)
#   - ThorSecondScreen Java bridge + UnityPlayerActivity
#   - assets/unity_obb_guid, a minimal boot.config, and the tiny qsm-runtime DLLs
#     (QuasimorphDroid shim, 0Harmony, ZstdSharp) that update with the APK
# Game data comes from the user's own Steam copy through port/makepack.sh.
#
# Prerequisites (prepared once; scripts build them if missing):
#   build/player64                  -> port/player64.sh (fetches Unity player package, ~13 MB)
#   build/mono64 + bridge           -> port/mono64-android.sh, port/mono64-bridge-android.sh
#   build/harmony/libmm_exhelper.so -> port/0harmony.sh
# Docker image unityci/editor:6000.6.0f1-android-4 (Android build tools + NDK + JDK).
#
# Signing:
#   KEYSTORE=${KEYSTORE:-$ROOT/keys/quasimorph-release.keystore}
#   KS_PASS / KEY_ALIAS / KEY_PASS are read from the environment (or have local defaults).
#   A local keystore is generated on first run (gitignored); replace it with your real
#   release keystore / CI secrets before publishing. Never commit keystores or passwords.
#
# Output: dist/Quasimorph-thin-arm64.apk (+ .apk.version)
set -euo pipefail

ROOT=$(cd "$(dirname "$0")/.." && pwd)
DIST=$ROOT/dist
STAGE=$ROOT/build/thin
ABI=arm64-v8a
IMAGE=${IMAGE:-unityci/editor:6000.6.0f1-android-4}
PY=${PY:-}
DOTNET=${DOTNET:-}
KEYSTORE=${KEYSTORE:-$ROOT/keys/quasimorph-release.keystore}
KS_PASS=${KS_PASS:-quasimorph}
KEY_ALIAS=${KEY_ALIAS:-quasimorph}
KEY_PASS=${KEY_PASS:-$KS_PASS}
MONO_LINE=${MONO_LINE:-6000.6}
MONO_OUT=$ROOT/build/mono64/out/unity-${MONO_LINE}-mbe
LIBUNITY=$ROOT/build/player64/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so
LIBMAIN=$ROOT/build/player64/Variations/il2cpp/Release/Libs/arm64-v8a/libmain.so
BRIDGE_SRC=$ROOT/tools/portmaster-unity/runtime/mono64
EXHELPER=$ROOT/build/harmony/libmm_exhelper.so
HARMONY=${HARMONY:-$ROOT/build/harmony/0Harmony.452.merged.dll}
SHIM_DIR=${SHIM_DIR:-$ROOT/port/shim/bin/SteamThor/netstandard2.1}

die() { echo "build_thin: $*" >&2; exit 1; }

if [ -z "$PY" ]; then
  if [ -x "$HOME/miniconda3/bin/python" ] && "$HOME/miniconda3/bin/python" -c 'import UnityPy' >/dev/null 2>&1; then PY=$HOME/miniconda3/bin/python
  elif command -v python3 >/dev/null 2>&1; then PY=$(command -v python3)
  else die "python 3 not found"; fi
fi
[ -x "$PY" ] || die "python not executable: $PY"
if [ -z "$DOTNET" ]; then
  if [ -x "$HOME/.dotnet/dotnet" ]; then DOTNET=$HOME/.dotnet/dotnet
  elif command -v dotnet >/dev/null 2>&1; then DOTNET=$(command -v dotnet)
  fi
fi
command -v docker >/dev/null 2>&1 || die "docker is required for the Android build container"
docker image inspect "$IMAGE" >/dev/null 2>&1 || die "docker image $IMAGE is missing; pull/build it first"

# ---------------------------------------------------------------- prerequisites
if [ ! -f "$LIBUNITY" ] || [ ! -f "$LIBMAIN" ]; then
  echo "== fetching Unity Android player package (build/player64)"
  PY="$PY" "$ROOT/port/player64.sh" || die "could not prepare build/player64"
fi
[ -f "$LIBUNITY" ] && [ -f "$LIBMAIN" ] || die "Unity player libs missing (run port/player64.sh)"
[ -f "$ROOT/build/player64/Variations/il2cpp/Managed/UnityEngine.CoreModule.dll" ] || die "player64 Managed modules missing"

if [ ! -x "$MONO_OUT/libmonobdwgc-2.0.so" ] || [ ! -f "$MONO_OUT/libmonosgen-2.0.so" ]; then
  echo "== building Unity Mono runtime for Android arm64 (port/mono64-android.sh)"
  "$ROOT/port/mono64-android.sh" || die "Mono Android build failed"
fi
[ -f "$MONO_OUT/libmonobdwgc-2.0.so" ] && [ -f "$MONO_OUT/libmonosgen-2.0.so" ] || die "Mono runtime libs missing in $MONO_OUT"
[ -f "$BRIDGE_SRC/il2cpp_mono.c" ] && [ -f "$BRIDGE_SRC/il2cpp_mono.h" ] || die "bridge source missing in $BRIDGE_SRC"
[ -f "$ROOT/port/native/bridge_verify.c" ] && [ -f "$ROOT/port/native/bridge_verify.h" ] || die "bridge verifier source missing in port/native"
if [ ! -f "$EXHELPER" ]; then
  echo "== building Harmony/MonoMod Android support (port/0harmony.sh)"
  "$ROOT/port/0harmony.sh" || die "0Harmony build failed"
fi
[ -f "$EXHELPER" ] || die "build/harmony/libmm_exhelper.so missing (run port/0harmony.sh)"
[ -f "$HARMONY" ] || die "0Harmony missing at $HARMONY (run port/0harmony.sh)"
[ -f "$SHIM_DIR/QuasimorphDroid.dll" ] || die "shim missing at $SHIM_DIR/QuasimorphDroid.dll"
[ -f "$SHIM_DIR/ZstdSharp.dll" ] || die "ZstdSharp missing at $SHIM_DIR/ZstdSharp.dll"

GUID=$(tr -d '\r\n' < "$ROOT/port/datapack_guid.txt")
[ -n "$GUID" ] || die "port/datapack_guid.txt is empty"
RUNTIME_MANIFEST=$ROOT/port/runtime-manifest.json
[ -f "$RUNTIME_MANIFEST" ] || die "port/runtime-manifest.json missing"
"$PY" - "$RUNTIME_MANIFEST" "$GUID" <<'PYGEN' || die "runtime manifest check failed"
import json, re, sys
m = json.load(open(sys.argv[1], encoding="utf-8"))
if m.get("schema") != 1 or m.get("format") != 1 or m.get("kind") != "quasimorph-data":
    raise SystemExit("runtime manifest schema/format mismatch")
if m.get("package") != "com.quasimorph.droid" or m.get("steam_appid") != 2059170:
    raise SystemExit("runtime manifest package/app mismatch")
if m.get("obb_guid") != sys.argv[2]:
    raise SystemExit("runtime manifest obb_guid does not match datapack_guid.txt")
for k in ("shim_sha256", "zstd_sha256", "harmony_sha256"):
    if not re.fullmatch(r"[0-9a-f]{64}", str(m.get(k, ""))):
        raise SystemExit("runtime manifest missing/invalid " + k)
PYGEN
"$PY" - "$RUNTIME_MANIFEST" "$SHIM_DIR/QuasimorphDroid.dll" "$SHIM_DIR/ZstdSharp.dll" "$HARMONY" <<'PYGEN' || die "APK runtime payload does not match runtime-manifest.json"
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
        raise SystemExit("mismatch for " + key)
PYGEN

# ---------------------------------------------------------------- staging
rm -rf "$STAGE"
mkdir -p "$STAGE/lib/$ABI" "$STAGE/res" "$STAGE/assets/bin/Data" "$STAGE/bridge" \
         "$STAGE/src/com/unity3d/player" "$STAGE/src/com/quasimorph/droid" \
         "$STAGE/gen" "$STAGE/obj" "$STAGE/dex" "$DIST" "$ROOT/keys"

cp "$LIBUNITY" "$STAGE/lib/$ABI/libunity.so"
"$PY" "$ROOT/port/arm64_hintfix.py" "$STAGE/lib/$ABI/libunity.so"
cp "$LIBMAIN" "$STAGE/lib/$ABI/libmain.so"
cp "$MONO_OUT/libmonobdwgc-2.0.so" "$STAGE/lib/$ABI/"
cp "$MONO_OUT/libMonoPosixHelper.so" "$STAGE/lib/$ABI/"
cp "$MONO_OUT/libmono-native.so" "$STAGE/lib/$ABI/"
cp "$MONO_OUT/libmonosgen-2.0.so" "$STAGE/lib/$ABI/"
cp "$EXHELPER" "$STAGE/lib/$ABI/libmm_exhelper.so"

cp "$BRIDGE_SRC/il2cpp_mono.c" "$BRIDGE_SRC/il2cpp_mono.h" \
   "$ROOT/port/native/bridge_verify.c" "$ROOT/port/native/bridge_verify.h" "$STAGE/bridge/"
cp "$ROOT/port/native/steam_api64_stub.c" "$ROOT/port/native/sdkencryptedappticket64_stub.c" "$STAGE/"

rsync -a "$ROOT/port/vendor/unity/res/" "$STAGE/res/"
# aapt2 also needs nested values files flattened (Unity 6 package layout)
if [ -d "$STAGE/res/values" ]; then
  find "$STAGE/res/values" -mindepth 2 -type f -name '*.xml' | while IFS= read -r f; do
    rel=${f#$STAGE/res/values/}
    mv "$f" "$STAGE/res/values/${rel//\//_}"
  done
  find "$STAGE/res/values" -mindepth 1 -type d -empty -delete
fi
sed -i 's/parent="Theme.AppCompat.Light.NoActionBar"/parent="android:Theme.Holo.Light.NoActionBar"/' \
  "$STAGE/res/values/styles.xml" "$STAGE/res/values-v31/styles.xml"

cp "$ROOT/port/vendor/unity/UnityPlayerActivity.java" "$STAGE/src/com/unity3d/player/"
cp "$ROOT/port/thor/java/com/quasimorph/droid/ThorSecondScreen.java" "$STAGE/src/com/quasimorph/droid/"
cp "$ROOT/port/android/java/com/quasimorph/droid/LauncherActivity.java" "$STAGE/src/com/quasimorph/droid/"
cp "$ROOT/port/android/java/com/quasimorph/droid/DroidApplication.java" "$STAGE/src/com/quasimorph/droid/"
cp "$ROOT/port/vendor/unity/classes.jar" "$STAGE/unity-classes.jar"

printf '%s' "$GUID" > "$STAGE/assets/unity_obb_guid"
mkdir -p "$STAGE/assets/qsm-runtime"
cp "$SHIM_DIR/QuasimorphDroid.dll" "$STAGE/assets/qsm-runtime/"
cp "$SHIM_DIR/ZstdSharp.dll" "$STAGE/assets/qsm-runtime/"
cp "$HARMONY" "$STAGE/assets/qsm-runtime/0Harmony.dll"
cat > "$STAGE/assets/bin/Data/boot.config" <<'EOF'
gfx-threading-mode=6
wait-for-native-debugger=0
hdr-display-enabled=0
gc-max-time-slice=3
EOF

PORT_VERSION="$(date +%Y.%m.%d-%H%M) arm64 thin"
VERSION_CODE=$(( $(date +%s) / 60 ))
printf '%s\n' "$PORT_VERSION" > "$DIST/Quasimorph-thin-arm64.apk.version"
sed -e "s/android:versionCode=\"[0-9]*\"/android:versionCode=\"$VERSION_CODE\"/" \
    -e "s/android:versionName=\"[^\"]*\"/android:versionName=\"$PORT_VERSION\"/" \
    "$ROOT/port/android/AndroidManifest.xml" > "$STAGE/AndroidManifest.xml"

# ---------------------------------------------------------------- signing key
KEYDIR=$(dirname "$KEYSTORE")
KEYBASE=$(basename "$KEYSTORE")
mkdir -p "$KEYDIR"
if [ ! -f "$KEYSTORE" ]; then
  echo "== generating local signing key $KEYSTORE (gitignored; replace with a real release key before publishing)"
  docker run --rm --user "$(id -u):$(id -g)" -v "$KEYDIR:/keys" \
    -e KS_PASS="$KS_PASS" -e KEY_ALIAS="$KEY_ALIAS" -e KEY_PASS="$KEY_PASS" -e KEYBASE="$KEYBASE" \
    "$IMAGE" bash -lc '
      AP=/opt/unity/Editor/Data/PlaybackEngines/AndroidPlayer
      "$AP/OpenJDK/bin/keytool" -genkeypair -keystore "/keys/$KEYBASE" -storepass "$KS_PASS" \
        -alias "$KEY_ALIAS" -keypass "$KEY_PASS" -keyalg RSA -keysize 2048 -validity 10000 \
        -dname "CN=Quasimorph Android, O=Quasimorph, C=US" >/dev/null
    ' || die "could not generate local signing key"
  chmod 600 "$KEYSTORE" 2>/dev/null || true
fi

CERT_SHA256=$(docker run --rm --user "$(id -u):$(id -g)" -v "$KEYDIR:/keys:ro" \
  -e KS_PASS="$KS_PASS" -e KEY_ALIAS="$KEY_ALIAS" -e KEYBASE="$KEYBASE" "$IMAGE" bash -lc '
    AP=/opt/unity/Editor/Data/PlaybackEngines/AndroidPlayer
    "$AP/OpenJDK/bin/keytool" -list -v -keystore "/keys/$KEYBASE" -storepass "$KS_PASS" -alias "$KEY_ALIAS" 2>/dev/null
  ' | sed -n 's/^[[:space:]]*SHA256:[[:space:]]*//p' | head -1 | tr -d ':' | tr -d '[:space:]' | tr 'A-F' 'a-f')
[ "${#CERT_SHA256}" -eq 64 ] || die "could not read signing certificate fingerprint"

"$PY" "$ROOT/port/build_integrity.py" "$RUNTIME_MANIFEST" \
  "$STAGE/src/com/quasimorph/droid/BuildIntegrity.java" "$CERT_SHA256" \
  || die "could not generate BuildIntegrity.java"
"$PY" "$ROOT/port/build_integrity.py" --bridge-header "$RUNTIME_MANIFEST" \
  "$STAGE/bridge/bridge_anchors.h" \
  || die "could not generate bridge_anchors.h"

# ---------------------------------------------------------------- build APK
echo "== building thin APK in $IMAGE"
docker run --rm --user "$(id -u):$(id -g)" \
  -e VERSION_CODE="$VERSION_CODE" -e PORT_VERSION="$PORT_VERSION" \
  -e KEY_ALIAS="$KEY_ALIAS" -e KS_PASS="$KS_PASS" -e KEY_PASS="$KEY_PASS" -e KEYBASE="$KEYBASE" \
  -v "$STAGE:/stage" -v "$DIST:/dist" -v "$KEYDIR:/keys:ro" -w /stage "$IMAGE" bash -lc '
set -euo pipefail
AP=/opt/unity/Editor/Data/PlaybackEngines/AndroidPlayer
export JAVA_HOME=$AP/OpenJDK
export PATH=$JAVA_HOME/bin:$PATH
SDK=$AP/SDK
BT=$SDK/build-tools/36.0.0
PLATFORM=$SDK/platforms/android-36
NDK=$AP/NDK/toolchains/llvm/prebuilt/linux-x86_64/bin

mkdir -p dex obj gen
echo "-- native bridge + stubs"
$NDK/aarch64-linux-android25-clang -O2 -w -fPIC -fvisibility=hidden -shared \
  -DUA_UNITY_VERSION_DEFAULT=\"6000.6.0f1\" -DQSM_BRIDGE_VERIFY \
  -Ibridge -Wl,-soname,libil2cpp.so \
  -o lib/arm64-v8a/libil2cpp.so bridge/il2cpp_mono.c bridge/bridge_verify.c -llog
$NDK/llvm-strip lib/arm64-v8a/libil2cpp.so
$NDK/aarch64-linux-android25-clang -shared -fPIC -O2 -o lib/arm64-v8a/libsteam_api64.so steam_api64_stub.c
$NDK/aarch64-linux-android25-clang -shared -fPIC -O2 -o lib/arm64-v8a/libsdkencryptedappticket64.so sdkencryptedappticket64_stub.c

echo "-- resources"
$BT/aapt2 compile --dir res -o res.zip
$BT/aapt2 link -o base.apk --manifest AndroidManifest.xml -I $PLATFORM/android.jar -R res.zip \
  --java gen --min-sdk-version 25 --target-sdk-version 33 \
  --version-code "$VERSION_CODE" --version-name "$PORT_VERSION" --auto-add-overlay

echo "-- javac/d8"
$JAVA_HOME/bin/javac -source 8 -target 8 -nowarn -encoding UTF-8 \
  -classpath "$PLATFORM/android.jar:unity-classes.jar" -d obj $(find gen src -name "*.java")
[ -f obj/com/quasimorph/droid/LauncherActivity.class ] || { echo "LauncherActivity.class missing" >&2; exit 1; }
(cd obj && jar cf ../classes-only.jar .)
$BT/d8 --release --min-api 25 --lib $PLATFORM/android.jar --output dex unity-classes.jar classes-only.jar

echo "-- package"
cp base.apk app-unsigned.apk
(cd dex && zip -q -X ../app-unsigned.apk classes.dex)
zip -q -X -r app-unsigned.apk lib
zip -q -X -r app-unsigned.apk assets

echo "-- align/sign"
$BT/zipalign -p -f 4 app-unsigned.apk aligned.apk
$BT/apksigner sign --ks "/keys/$KEYBASE" --ks-pass "pass:$KS_PASS" --ks-key-alias "$KEY_ALIAS" \
  --key-pass "pass:$KEY_PASS" --out /dist/Quasimorph-thin-arm64.apk aligned.apk
$BT/apksigner verify --print-certs /dist/Quasimorph-thin-arm64.apk | head -5
ls -lh /dist/Quasimorph-thin-arm64.apk
' || die "APK build failed"
echo "== done: $DIST/Quasimorph-thin-arm64.apk ($(du -h "$DIST/Quasimorph-thin-arm64.apk" | cut -f1))"
