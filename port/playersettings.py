#!/usr/bin/env python3
"""Android-specific PlayerSettings for the transplanted (Windows) data. Idempotent.

The PlayerSettings come from the game's Windows build, which enables HDR display output
(`useHDRDisplay`, `allowHDRDisplaySupport`). On a phone with an HDR panel Unity's Android player
then opens the window in an HDR colour space and the game's SDR picture (gamma colour space,
tonemapped for SDR) is shown as if it were HDR: everything brighter and oversaturated, UI greens
neon, even IMGUI drawn after the camera stack (white at 70% alpha came out as pure white). The
emulator has no HDR display, so it showed the correct colours. Android builds of the game would
ship with these off.

    python port/playersettings.py <Data dir>
"""
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, '..', 'tools', 'portmaster-unity', 'convert'))
import UnityPy  # noqa: E402
from pmunity import typetrees  # noqa: E402

SETTINGS = {
    'useHDRDisplay': False,
    'allowHDRDisplaySupport': False,
}


def main():
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    path = os.path.join(sys.argv[1], 'globalgamemanagers')
    env = UnityPy.load(path)
    changed = []
    for o in env.objects:
        if o.type.name != 'PlayerSettings':
            continue
        # Unity 6000.6.3f1+ PlayerSettings has a field UnityPy's tree lacks (captureStartupLogsBaked);
        # read/save through pmunity.typetrees, which uses a fixed tree only when UnityPy's fails.
        t, node = typetrees.read(o, edits=tuple(SETTINGS))
        for key, value in SETTINGS.items():
            if key in t and t[key] != value:
                changed.append(f'{key} {t[key]} -> {value}')
                t[key] = value
        if changed:
            typetrees.save(o, t, node)
    if not changed:
        print('playersettings: already set')
        return
    data = list(env.files.values())[0].save()
    with open(path + '.tmp', 'wb') as fh:
        fh.write(data)
    os.replace(path + '.tmp', path)
    print('playersettings:', ', '.join(changed))


if __name__ == '__main__':
    main()
