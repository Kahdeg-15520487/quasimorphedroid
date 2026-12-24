#!/usr/bin/env python3
"""Swap a Unity 2021.2+ Windows build's class libraries for Unity's Unix (unityjit-linux) ones.

A Windows Mono player ships unityjit-win32's mscorlib/System.*; their filesystem, console and
threading code P/Invokes kernel32 (Interop+Kernel32), which does not exist on Android, so Mono
fails to bring up the managed runtime (all engine types then look "missing"). Unity's own Android
builds ship unityjit-linux's class libraries instead (Interop+Sys over libmono-native.so).

Rule (from portmaster-unity docs/winbcl.py): every class library in the game's Managed folder that
both profiles have -- or their Facades/ -- is replaced by the unityjit-linux one.
"""
import os
import re
import shutil
import sys

CLASS_LIBRARY = re.compile(r"(mscorlib|netstandard|System(\.[^/]+)?|Mono\.[^/]+|Microsoft\.[^/]+)\.dll")


def main() -> int:
    managed, profile = sys.argv[1], sys.argv[2]
    swapped, kept = [], []

    facades = os.path.join(profile, "Facades")

    def find(name):
        for cand in (os.path.join(profile, name), os.path.join(facades, name)):
            if os.path.isfile(cand):
                return cand
        return None

    for name in sorted(os.listdir(managed)):
        if not name.endswith(".dll") or not CLASS_LIBRARY.fullmatch(name):
            continue
        src = find(name)
        if src is None:
            kept.append(name)
            continue
        shutil.copyfile(src, os.path.join(managed, name))
        swapped.append(name)

    print(f"winbcl: swapped {len(swapped)} class libraries for unityjit-linux:")
    print("   " + ", ".join(swapped))
    if kept:
        print(f"winbcl: {len(kept)} Windows class libraries had no Unix twin (left as-is): {', '.join(kept)}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
