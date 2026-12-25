#!/bin/bash
# Build the single self-contained OBB data-pack Docker image.
#
#   port/build_docker_image.sh [TAG]
#   TAG=ghcr.io/kahdeg-15520487/quasimorph-datapacker:latest port/build_docker_image.sh
#
# The image contains only converter tooling/static support and Python dependencies; no game data.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
TAG=${1:-${TAG:-quasimorph-datapacker:local}}
PY=${PY:-$HOME/miniconda3/bin/python}
DOTNET=${DOTNET:-$HOME/.dotnet/dotnet}
[ -x "$DOTNET" ] || DOTNET=$(command -v dotnet || true)
[ -n "$DOTNET" ] || { echo "build_docker_image: dotnet SDK required to publish self-contained patcher" >&2; exit 1; }

echo "== self-contained Linux patcher"
PATCH_OUT=$ROOT/build/docker/patch-linux-x64
rm -rf "$PATCH_OUT"
DOTNET_CLI_TELEMETRY_OPTOUT=1 "$DOTNET" publish "$ROOT/port/patch/patch.csproj" \
  -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None \
  -o "$PATCH_OUT" >/dev/null
[ -x "$PATCH_OUT/patch" ] || { echo "patcher publish failed" >&2; exit 1; }

echo "== staging converter tools bundle"
( cd "$ROOT" && PY="$PY" ./port/make-datapack-tools.sh >/dev/null )

CTX=$ROOT/build/docker/context
rm -rf "$CTX"
mkdir -p "$CTX/app" "$CTX/tmp"
unzip -q "$ROOT/dist/Quasimorph-datapack-tools.zip" -d "$CTX/tmp"
cp -a "$CTX/tmp/Quasimorph-datapack-tools/." "$CTX/app/"
rm -rf "$CTX/tmp"
mkdir -p "$CTX/app/port/patch/bin"
cp -p "$PATCH_OUT/patch" "$CTX/app/port/patch/bin/patch-selfcontained"
rm -rf "$CTX/app/port/patch/bin/Release"
cp -p "$ROOT/port/docker/datapack.Dockerfile" "$CTX/Dockerfile"
cp -p "$ROOT/port/docker/qsm-datapack" "$CTX/qsm-datapack"

echo "== docker build $TAG"
docker build -t "$TAG" "$CTX"
echo "built: $TAG"
