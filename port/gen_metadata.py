#!/usr/bin/env python3
"""Rewrite ScriptingAssemblies.json / RuntimeInitializeOnLoads.json for the port.

Unity's Mono player loads exactly this list; its order and per-entry type flags come from the
build. We keep the game's original list verbatim (minus assemblies we cannot ship and minus
files that are missing), then append our own helper assembly, instead of regenerating it.
"""
import json
import os
import sys

data_dir = sys.argv[1]
original_json = sys.argv[2]
managed = os.path.join(data_dir, "Managed")

present = {f[:-4] for f in os.listdir(managed) if f.endswith(".dll")}

with open(original_json) as fh:
    original = json.load(fh)

names, types = [], []
dropped = []
for name, typ in zip(original["names"], original["types"]):
    stem = name[:-4] if name.endswith(".dll") else name
    if stem not in present:
        dropped.append(name)
        continue
    names.append(name)
    types.append(typ)

scan_extra = []

if "QuasimorphDroid" in present and "QuasimorphDroid" not in names:
    names.append("QuasimorphDroid")
    types.append(16)

with open(os.path.join(data_dir, "ScriptingAssemblies.json"), "w") as fh:
    json.dump({"names": names, "types": types}, fh)

print(f"ScriptingAssemblies.json: {len(names)} entries "
      f"({sum(1 for t in types if t == 2)} engine), dropped {len(dropped)}: {', '.join(dropped) or '-'}")
if scan_extra:
    print("   added engine modules not in the desktop list: " + ", ".join(scan_extra))

listed = {n[:-4] if n.endswith(".dll") else n for n in names}
missing = sorted(present - listed)
if missing:
    print("   WARNING: present but not listed: " + ", ".join(missing))

# RuntimeInitializeOnLoads.json: keep the game's entries, add our bootstrap
path = os.path.join(data_dir, "RuntimeInitializeOnLoads.json")
data = {"root": []}
if os.path.exists(path):
    with open(path) as fh:
        data = json.load(fh)
entries = data.setdefault("root", [])
if not any(e.get("assemblyName") == "QuasimorphDroid" for e in entries):
    entries.append({
        "assemblyName": "QuasimorphDroid",
        "nameSpace": "QuasimorphDroid",
        "className": "Boot",
        "methodName": "Init",
        "loadTypes": 4,
        "isUnityClass": False,
    })
with open(path, "w") as fh:
    json.dump(data, fh)
print(f"RuntimeInitializeOnLoads.json: {len(entries)} entries")
