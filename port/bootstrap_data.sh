#!/bin/bash
# Prepare the static prerequisites used by port/makepack.sh (PC-side data pack creator).
# This does NOT download or copy game data; it only prepares converter/runtime tooling.
#
#   build/player64                    Unity 6000.6.0f1 arm64 player package (pmunity fetch, ~13 MB)
#   build/hlslcc/pmhlslcc             D3D11 -> GLES shader converter (built from source)
#   build/mono_profiles/unityjit-linux Unity's Mono class libraries (from the editor image)
#   build/harmony/0Harmony.452...dll  Android-capable Harmony + MonoMod
#   build/harmony/libmm_exhelper.so   MonoMod Android native helper
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
PY=${PY:-}
if [ -z "$PY" ]; then
  if [ -x "$HOME/miniconda3/bin/python" ]; then PY=$HOME/miniconda3/bin/python
  elif command -v python3 >/dev/null 2>&1; then PY=$(command -v python3)
  else echo "bootstrap_data: python3 required" >&2; exit 1; fi
fi
DOTNET=${DOTNET:-}
if [ -z "$DOTNET" ]; then
  if [ -x "$HOME/.dotnet/dotnet" ]; then DOTNET=$HOME/.dotnet/dotnet
  elif command -v dotnet >/dev/null 2>&1; then DOTNET=$(command -v dotnet)
  fi
fi
export PY DOTNET

if [ ! -d "$ROOT/build/player64/Variations/il2cpp/Managed" ] || [ ! -f "$ROOT/build/player64/Data/Resources/unity default resources" ]; then
  echo "== player64"
  "$ROOT/port/player64.sh"
fi
if [ ! -x "$ROOT/build/hlslcc/pmhlslcc" ]; then
  echo "== hlslcc"
  "$ROOT/tools/portmaster-unity/tools/hlslcc/build.sh" "$ROOT/build/hlslcc"
fi
if [ ! -d "$ROOT/build/mono_profiles/unityjit-linux" ]; then
  echo "== Mono class libraries (unityjit-linux)"
  IMG=unityci/editor:2022.3.62f2-android-3
  docker image inspect "$IMG" >/dev/null 2>&1 || docker pull "$IMG"
  cid=$(docker create "$IMG")
  mkdir -p "$ROOT/build/mono_profiles"
  docker cp "$cid:/opt/unity/Editor/Data/MonoBleedingEdge/lib/mono/unityjit-linux" "$ROOT/build/mono_profiles/"
  docker rm "$cid" >/dev/null
fi
if [ ! -f "$ROOT/build/harmony/0Harmony.452.merged.dll" ] || [ ! -f "$ROOT/build/harmony/libmm_exhelper.so" ]; then
  echo "== 0Harmony/MonoMod"
  "$ROOT/port/0harmony.sh"
fi
echo "bootstrap_data: ready ($ROOT/build)"
