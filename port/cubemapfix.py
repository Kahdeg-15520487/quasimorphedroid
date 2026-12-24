#!/usr/bin/env python3
"""Re-encode Cubemap textures to ASTC.

`pmunity convert` (port/convert.json) only converts Texture2D objects; `pmunity textures` lists
Cubemap among OTHER_STREAMED, i.e. it will inline a cubemap's stream but never look at its pixels.
Quasimorph's two skyboxes are therefore still shipped as they came from the Windows build:

    4k_stars    2048x2048x6  RGB565 (format 7)  50,331,648 B  in sharedassets0.assets
    4k_bramf    2048x2048x6  RGB565 (format 7)  50,331,648 B  in globalgamemanagers.assets

100 MB of the APK, and 100 MB of GPU memory for two skyboxes. ASTC 6x6 is 342*342*16 bytes a face,
11,228,544 B a cubemap: -78 MB, and the GPU samples the compressed blocks directly.

Run after android-data (which retargets the platform byte) and after port/delink.sh (so the write
cannot reach the shared source tree):

    ~/miniconda3/bin/python port/cubemapfix.py build/android64/workspace/assets/bin/Data
"""
import os
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'portmaster-unity', 'convert'))

import UnityPy                                        # noqa: E402
from UnityPy.enums import TextureFormat                # noqa: E402

BLOCK = (6, 6)
FACES = 6
QUALITY = 'medium'          # astc-encoder preset: a skybox does not need "thorough"
BPP = {TextureFormat.RGB565: 2, TextureFormat.RGBA4444: 2, TextureFormat.ARGB4444: 2,
       TextureFormat.ARGB32: 4, TextureFormat.RGBA32: 4, TextureFormat.RGB24: 3,
       TextureFormat.Alpha8: 1, TextureFormat.R8: 1, TextureFormat.RG16: 2,
       TextureFormat.RHalf: 2, TextureFormat.RGBAHalf: 8}


def blocks(n, b):
    return (n + b - 1) // b


def astc_size(w, h, mips, block=BLOCK):
    """Bytes of one face's mip chain once encoded as ASTC."""
    total = 0
    for _ in range(mips):
        total += blocks(w, block[0]) * blocks(h, block[1]) * 16
        w, h = max(1, w // 2), max(1, h // 2)
    return total


def raw_size(fmt, w, h, mips):
    """Bytes of one face's mip chain in the source format."""
    bpp = BPP.get(fmt)
    if bpp is None:
        raise ValueError('unhandled source format %s' % fmt.name)
    total = 0
    for _ in range(mips):
        total += w * bpp * h
        w, h = max(1, w // 2), max(1, h // 2)
    return total


def unity_version_tuple(s):
    nums = s.split('f')[0].split('.')
    return tuple(int(x) for x in (nums + ['0', '0', '0'])[:3]) + (0,)


def convert(path, enc, log=print):
    from pmunity.textures import astc_format_id, mip_chain
    from UnityPy.export import Texture2DConverter as C
    env = UnityPy.load(path)
    done = 0
    total_in = total_out = 0
    for o in env.objects:
        if o.type.name != 'Cubemap':
            continue
        t = o.read_typetree()
        fmt = TextureFormat(t['m_TextureFormat'])
        if fmt.name.startswith('ASTC'):
            continue
        sd = t.get('m_StreamData') or {}
        w, h, mips = t['m_Width'], t['m_Height'], max(1, t.get('m_MipCount', 1))
        raw = t.get('image data') or b''
        if sd.get('size') or not raw:
            log('  %-12s streamed or empty - skipped' % t['m_Name'])
            continue
        per_face = raw_size(fmt, w, h, mips)
        if len(raw) != per_face * FACES:
            log('  %-12s %d B is not %d faces of %d B - skipped' % (t['m_Name'], len(raw), FACES, per_face))
            continue
        uv = unity_version_tuple(o.assets_file.unity_version)
        platform = o.assets_file.target_platform
        blob = b''
        for face in range(FACES):
            # parse_image_data flips to a top-row-first PIL image by default, which is what
            # Astc.encode expects (it flips back to Unity's bottom-row-first storage itself).
            first = face * per_face
            img = C.parse_image_data(raw[first:first + w * BPP[fmt] * h], w, h, fmt, uv, platform,
                                     t.get('m_PlatformBlob')).convert('RGBA')
            for level, level_img in enumerate(mip_chain(img, mips) if mips > 1 else [img]):
                blob += enc.encode(level_img, BLOCK, None, '%s|%d|%d' % (t['m_Name'], face, level))
        t['m_TextureFormat'] = astc_format_id(BLOCK, True, o.assets_file.unity_version)
        t['m_CompleteImageSize'] = astc_size(w, h, mips)          # per face, as the source had it
        t['m_MipCount'] = mips
        t['m_StreamData'] = dict(sd, offset=0, size=0, path='')
        t['image data'] = blob
        o.save_typetree(t)
        done += 1
        total_in += len(raw)
        total_out += len(blob)
        log('  %-12s %dx%d %-10s %6.1fM -> %6.1fM  (ASTC %dx%d)' %
            (t['m_Name'], w, h, fmt.name, len(raw) / 1e6, len(blob) / 1e6, BLOCK[0], BLOCK[1]))
    if done:
        data = env.file.save()
        with open(path, 'wb') as fh:
            fh.write(data)
    return done, total_in, total_out


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    from pmunity.textures import Astc
    enc = Astc(QUALITY, os.cpu_count() or 4)
    paths = []
    for dirpath, _, files in os.walk(argv[1]):
        for f in files:
            if f.endswith('.assets') and os.path.getsize(os.path.join(dirpath, f)) > 1 << 20:
                paths.append(os.path.join(dirpath, f))
    t0 = time.time()
    n = tin = tout = 0
    for p in sorted(paths):
        d, i, o = convert(p, enc)
        if d:
            print('  %s: %d cubemap(s)' % (os.path.basename(p), d))
        n, tin, tout = n + d, tin + i, tout + o
    print('cubemapfix: %d cubemap(s), %.1fM -> %.1fM in %.0fs' %
          (n, tin / 1e6, tout / 1e6, time.time() - t0))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
