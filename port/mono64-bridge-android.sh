#!/bin/bash
# Build runtime/mono64's bridge (il2cpp_mono.c) for aarch64 Android: libil2cpp.so, the file libunity
# dlopen()s, implementing the il2cpp_* API on top of Unity's Mono (port/mono64-android.sh builds the
# runtime). The upstream script (runtime/mono64/build.sh) targets aarch64 Linux for PortMaster's own
# loader; on Android it is the same C file compiled with the NDK - bionic needs no -lpthread/-ldl,
# they are part of libc.
#
#   port/mono64-bridge-android.sh     -> build/mono64/bridge/libil2cpp.so
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
IMAGE=ua-mono64-android
SRC=$ROOT/tools/portmaster-unity/runtime/mono64
OUT=$ROOT/build/mono64/bridge
API=${API:-25}

docker image inspect "$IMAGE" >/dev/null 2>&1 || \
  docker build -q -t "$IMAGE" -f "$ROOT/port/docker/mono64-android.Dockerfile" "$ROOT" >/dev/null
mkdir -p "$OUT"
docker run --rm -e API="$API" -v "$SRC":/src:ro -v "$OUT":/out "$IMAGE" bash -c '
set -e
mkdir -p /tmp/b && cp /src/il2cpp_mono.c /src/il2cpp_mono.h /tmp/b/
# The NDK has no API-25 platform (meta/platforms.json aliases 25 to 24: Android 7.1 added no NDK
# APIs), so r23b has no aarch64-linux-android25-clang wrapper: use the API-24 one for API 25.
AAPI=$API
while [ ! -x $TC/bin/aarch64-linux-android$AAPI-clang ] && [ $AAPI -gt 21 ]; do AAPI=$((AAPI-1)); done
echo "bridge: --target=aarch64-linux-android$AAPI (requested API $API)"
# The APK path has no ua_host to pass the libunity version: bake the port line into the bridge
$TC/bin/aarch64-linux-android$AAPI-clang -O2 -g -w -fPIC -fvisibility=hidden -shared \
  -DUA_UNITY_VERSION_DEFAULT=\"6000.6.0f1\" \
  -Wl,-soname,libil2cpp.so -o /out/libil2cpp.so /tmp/b/il2cpp_mono.c -llog
$TC/bin/llvm-strip /out/libil2cpp.so
echo "bridge: $($TC/bin/llvm-nm -D --defined-only /out/libil2cpp.so | grep -c " il2cpp_") il2cpp_* functions, $(stat -c%s /out/libil2cpp.so) bytes"'
