#!/bin/bash
# Break hard links in a data tree.
#
# `pmunity android-data` hard-links unchanged files from --src into --out to stay fast. Our
# post-processing then edits files in place (gen_metadata.py, winbcl.py, shaderfix.py,
# playersettings.py), and an in-place edit writes through the shared inode: it would silently change
# the source tree, and therefore every other tree built from it (the 32- and 64-bit builds share
# build/ported-full-res-full). Run this after android-data and before any of those steps.
#
#   port/delink.sh build/android64/workspace/assets/bin/Data
set -euo pipefail
DIR=${1:?usage: port/delink.sh <dir>}
[ -d "$DIR" ] || { echo "delink: $DIR does not exist" >&2; exit 1; }

n=$(find "$DIR" -type f -links +1 -print0 | tr -dc '\0' | wc -c)
echo "delink: $n file(s) share an inode with the source tree"
[ "$n" -gt 0 ] || exit 0

find "$DIR" -type f -links +1 -print0 |
  xargs -0 -r -P 8 -n 32 bash -c '
    for f; do
      cp --reflink=auto --preserve=mode,timestamps "$f" "$f.delink" && mv -f "$f.delink" "$f"
    done' _
echo "delink: done ($(find "$DIR" -type f -links +1 | wc -l) still linked)"
