#!/usr/bin/env python3
"""Fix the Addressables catalog's bundle CRCs for the Android data tree.

`pmunity convert` rewrites textures/shaders inside the StreamingAssets bundles and `pmunity
android-data` repacks them for the Android platform, but the Addressables catalog
(assets/aa/catalog.bin) still carries the CRC of an earlier (or the original Steam) bundle:
Unity checks the CRC in AssetBundle.LoadFromFile and refuses a bundle whose CRC does not match
("CRC Mismatch ... Will not load AssetBundle"), Addressables then reports "Invalid path in
AssetBundleProvider" and the game shows "Failed to load game ... UnexpectedError" when the
tutorial loads actor visuals.

For every bundle in the Android tree the script computes the real CRC and finds the value the
catalog still holds for it - the source tree's CRC recorded in android-data's state, or the
Steam bundle's CRC - then rewrites the catalog in place (binary catalog: the 4 CRC bytes that
occur exactly once).

    port/catalogcrc.py <assets_dir> <steam_aa_dir> <state.json>

<assets_dir> = <android-data out>/workspace/assets  (aa/ is the Addressables folder inside).
"""
import json
import os
import struct
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, '..', 'tools', 'portmaster-unity', 'convert'))
from pmunity import streaming as ST  # noqa: E402


def main():
    if len(sys.argv) < 4:
        print(__doc__)
        return 2
    assets, steam_aa, state_path = sys.argv[1], sys.argv[2], sys.argv[3]
    aa = os.path.join(assets, 'aa')
    bundles = os.path.join(aa, 'StandaloneWindows64')
    catalog = os.path.join(aa, 'catalog.bin')
    if not os.path.isfile(catalog) or not os.path.isdir(bundles):
        print('catalogcrc: no catalog / bundles under ' + aa)
        return 0

    data = open(catalog, 'rb').read()
    state = json.load(open(state_path)) if os.path.isfile(state_path) else {}
    state_crc = {k.split('/')[-1]: v[0] for k, v in state.get('_crc', {}).items()}

    crcs = {}
    unresolved = []
    names = sorted(f for f in os.listdir(bundles) if f.endswith('.bundle'))
    for name in names:
        new = ST.bundle_crc(os.path.join(bundles, name))
        cands = []
        if name in state_crc:
            cands.append(state_crc[name])
        sp = os.path.join(steam_aa, 'StandaloneWindows64', name)
        if os.path.isfile(sp):
            cands.append(ST.bundle_crc(sp))
        hit = None
        for c in cands:
            if c != new and data.count(struct.pack('<I', c)) == 1:
                hit = c
                break
        if hit is not None:
            crcs[hit] = new
        elif struct.pack('<I', new) not in data:
            unresolved.append(name)

    out, n, n_paths = ST.fix_catalog(catalog, data, crcs)
    if out != data:
        tmp = catalog + '.tmp'
        open(tmp, 'wb').write(out)
        os.replace(tmp, catalog)

    missing = sum(1 for f in names
                  if struct.pack('<I', ST.bundle_crc(os.path.join(bundles, f))) not in out)
    print('catalogcrc: %d bundle CRC(s) fixed, %d unresolved, %d bundle(s) without a matching CRC'
          % (n, len(unresolved), missing))
    if unresolved:
        print('catalogcrc: unresolved: ' + ', '.join(unresolved[:5]) + (' ...' if len(unresolved) > 5 else ''))
    return 0 if missing == 0 else 1


if __name__ == '__main__':
    sys.exit(main())
