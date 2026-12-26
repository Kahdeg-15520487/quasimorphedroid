#!/usr/bin/env python3
"""Pack converted Quasimorph Android data into a Unity OBB and an import bundle.

Input is the converted data tree (`build/android64m/workspace/assets`) plus the plain-file
`GameData.zip`. The result is:

    Quasimorph-data.zip                  (what the Android importer reads)
      Quasimorph-data.obb                (Unity main OBB: STORE, aligned, zip32, < 2 GiB)
      manifest.json

The OBB contains:
    unity_obb_guid                       (must match assets/unity_obb_guid in the thin APK)
    assets/bin/Data/**                   (converted Unity data + Managed)
    assets/aa/**                         (converted Addressables)
    assets/GameData.zip                  (plain-file game data)
    (port-owned runtime DLLs live in the APK, not the OBB)

Nothing here contains game data from this repository: it is run on the player's own Steam copy.
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import struct
import sys
import tempfile
import time
import zipfile

ZIP_LIMIT = 2 ** 31 - 1          # libunity reads zips with 32-bit fseek (2 GiB - 1)
ALIGN = 4
FIXED_TS = (2018, 8, 2, 0, 0, 0)
HERE = os.path.dirname(os.path.abspath(__file__))
# Port-owned runtime assemblies ship in the thin APK; they are extracted into the
# managed directory at launch so an APK update can replace them without a new OBB.
APK_RUNTIME_FILES = {
    'quasimorphdroid.dll', '0harmony.dll', 'zstdsharp.dll',
}


def fail(msg):
    raise SystemExit('datapack_pack: ' + msg)


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        while True:
            b = f.read(1 << 20)
            if not b:
                break
            h.update(b)
    return h.hexdigest()


def safe_arcname(name):
    if not name or name.startswith('/') or '\\' in name:
        fail('unsafe archive path: %r' % name)
    parts = name.split('/')
    if any(p in ('', '.', '..') or ':' in p for p in parts):
        fail('unsafe archive path: %r' % name)
    return name


def collect_files(assets_dir, gamedata, mods=None, extra=(), runtime_manifest=None):
    """Return [(arcname, src_path)] for the OBB, after the guid entry."""
    assets_dir = os.path.abspath(assets_dir)
    if not os.path.isdir(assets_dir):
        fail('assets directory not found: ' + assets_dir)
    entries = []
    seen = set()

    def add(arc, src):
        safe_arcname(arc)
        key = arc.casefold()
        if key in seen:
            fail('duplicate archive entry: ' + arc)
        seen.add(key)
        entries.append((arc, src))

    for root, dirs, files in os.walk(assets_dir):
        dirs.sort()
        for fn in sorted(files):
            if fn.startswith('.'):
                continue
            src = os.path.join(root, fn)
            if os.path.islink(src) or not os.path.isfile(src):
                continue
            rel = os.path.relpath(src, assets_dir).replace(os.sep, '/')
            arc = 'assets/' + rel
            if rel.lower().startswith('bin/data/managed/') and \
                    rel[len('bin/data/managed/'):].lower() in APK_RUNTIME_FILES:
                continue
            add(arc, src)

    # GameData is not inside workspace/assets; the APK build copies it into assets/ too.
    gd = os.path.abspath(gamedata)
    if not os.path.isfile(gd):
        fail('GameData.zip not found: ' + gd)
    if 'assets/gamedata.zip' in seen:
        fail('assets tree already contains GameData.zip')
    add('assets/GameData.zip', gd)

    if mods:
        mp = os.path.abspath(mods)
        if not os.path.isfile(mp):
            fail('mods.zip not found: ' + mp)
        add('assets/mods.zip', mp)

    for spec in extra:
        if '=' not in spec:
            fail('--extra expects ARCNAME=PATH: ' + spec)
        arc, src = spec.split('=', 1)
        if not os.path.isfile(src):
            fail('extra file not found: ' + src)
        add(arc, src)

    if runtime_manifest is not None:
        add('assets/quasimorph-runtime.json', runtime_manifest)

    # Must-have converted files. Catch an empty/partial android-data tree before packing 700 MB.
    names = {a for a, _ in entries}
    for needed in ('assets/bin/Data/globalgamemanagers',
                   'assets/bin/Data/Managed/Assembly-CSharp.dll',
                   'assets/bin/Data/unity default resources',
                   'assets/bin/Data/Resources/unity default resources',
                   'assets/aa/catalog.bin',
                   'assets/GameData.zip'):
        if needed in names:
            continue
        # Unity 2023.2+ keeps the default resources under Resources/, older builds at the top.
        if needed == 'assets/bin/Data/unity default resources':
            continue
        if needed == 'assets/bin/Data/Resources/unity default resources':
            if 'assets/bin/Data/unity default resources' in names:
                continue
        fail('converted data is missing ' + needed)
    return entries


def _zip_entry(z, arc, src, extra_pad=False):
    zi = zipfile.ZipInfo(arc, date_time=FIXED_TS)
    zi.compress_type = zipfile.ZIP_STORED
    zi.external_attr = 0o644 << 16
    off = z.fp.tell() + 30 + len(arc.encode('ascii'))
    pad = (-(off + ALIGN)) % ALIGN
    if extra_pad:
        zi.extra = struct.pack('<HH', 0xD935, pad) + b'\0' * pad
    elif pad:
        # keep the same 4-byte alignment without a known extra id if caller asks
        zi.extra = struct.pack('<HH', 0xD935, pad) + b'\0' * pad
    zi.file_size = len(src) if isinstance(src, (bytes, bytearray)) else os.path.getsize(src)
    if isinstance(src, (bytes, bytearray)):
        z.writestr(zi, bytes(src))
    else:
        with open(src, 'rb') as fi, z.open(zi, 'w') as fo:
            shutil.copyfileobj(fi, fo, 1 << 20)


def write_obb(path, guid, entries):
    """Write the inner OBB exactly the way libunity's zip reader wants it."""
    files = [('unity_obb_guid', guid.encode('ascii'))] + entries
    total = 0
    for arc, src in files:
        n = len(src) if isinstance(src, (bytes, bytearray)) else os.path.getsize(src)
        total += 30 + 46 + 2 * len(arc.encode('ascii')) + 8 + n + 16
    if total > ZIP_LIMIT:
        fail('OBB would be %.2f GiB; libunity needs < 2 GiB (remove extra data or split)' % (total / 2**30))
    tmp = path + '.tmp'
    with zipfile.ZipFile(tmp, 'w', compression=zipfile.ZIP_STORED, allowZip64=False) as z:
        for arc, src in files:
            _zip_entry(z, arc, src, extra_pad=True)
    size = os.path.getsize(tmp)
    if size > ZIP_LIMIT:
        os.unlink(tmp)
        fail('OBB is %.2f GiB; libunity needs < 2 GiB' % (size / 2**30))
    os.replace(tmp, path)
    return len(files), size


def verify_obb(path, guid, expected_count, sample=32):
    """Central directory + layout + sampled data checks for the inner OBB."""
    with zipfile.ZipFile(path) as z, open(path, 'rb') as f:
        infos = z.infolist()
        if len(infos) != expected_count:
            fail('OBB entry count changed: %d -> %d' % (expected_count, len(infos)))
        if infos[0].filename != 'unity_obb_guid':
            fail('unity_obb_guid must be the first OBB entry')
        if z.read(infos[0]) != guid.encode('ascii'):
            fail('OBB unity_obb_guid does not match the selected guid')
        bad = [i.filename for i in infos
               if i.compress_type != zipfile.ZIP_STORED or i.file_size != i.compress_size
               or i.flag_bits & 1]
        if bad:
            fail('OBB has compressed/encrypted entries: ' + ', '.join(bad[:3]))
        for i in infos[:2] + infos[-2:]:
            f.seek(i.header_offset)
            hdr = f.read(30)
            if len(hdr) != 30 or hdr[:4] != b'PK\x03\x04':
                fail('bad local header for ' + i.filename)
            n, e = struct.unpack_from('<HH', hdr, 26)
            if (i.header_offset + 30 + n + e) % ALIGN:
                fail('unaligned OBB entry: ' + i.filename)
        for i in infos[1:1 + sample]:
            f.seek(i.header_offset)
            hdr = f.read(30)
            n, e = struct.unpack_from('<HH', hdr, 26)
            f.seek(i.header_offset + 30 + n + e)
            want = f.read(min(i.file_size, 64))
            with z.open(i) as zf:
                got = zf.read(min(i.file_size, 64))
            if got != want:
                fail('OBB data mismatch: ' + i.filename)


def read_unity_version(gamedata_path):
    gm = os.path.join(gamedata_path, 'globalgamemanagers')
    try:
        import UnityPy
        env = UnityPy.load(gm)
        f = getattr(env, 'file', None)
        v = getattr(f, 'version', None) if f is not None else None
        if v:
            return str(v)
    except Exception:
        pass
    return ''


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--assets', required=True, help='converted workspace/assets directory')
    ap.add_argument('--gamedata', required=True, help='build/GameData.zip')
    ap.add_argument('--guid-file', default=os.path.join(HERE, 'datapack_guid.txt'))
    ap.add_argument('--out', required=True, help='output import bundle (.zip)')
    ap.add_argument('--obb-out', help='optional path for the bare Quasimorph-data.obb too')
    ap.add_argument('--source-data', help='Quasimorph_Data dir (for Unity version metadata)')
    ap.add_argument('--source-fingerprint', default='')
    ap.add_argument('--unity-version', default='')
    ap.add_argument('--shim-sha256', default='')
    ap.add_argument('--runtime-manifest', default=os.path.join(HERE, 'runtime-manifest.json'))
    ap.add_argument('--mods', help='optional mods.zip to embed as assets/mods.zip')
    ap.add_argument('--extra', action='append', default=[], metavar='ARCNAME=PATH')
    ap.add_argument('--converter', default='quasimorph-datapack 1')
    args = ap.parse_args()

    with open(args.guid_file, encoding='ascii') as f:
        guid = f.read().strip()
    if not re.fullmatch(r'[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}', guid):
        fail('bad guid in %s: %r' % (args.guid_file, guid))

    try:
        rm_bytes = open(args.runtime_manifest, 'rb').read()
        rm = json.loads(rm_bytes.decode('utf-8'))
    except Exception as e:
        fail('runtime manifest unreadable: %s: %s' % (args.runtime_manifest, e))
    for k in ('schema', 'format', 'kind', 'package', 'obb_guid', 'steam_appid',
              'shim_sha256', 'zstd_sha256', 'harmony_sha256'):
        if k not in rm:
            fail('runtime manifest missing field ' + k)
    if rm['schema'] != 1 or rm['format'] != 1 or rm['kind'] != 'quasimorph-data':
        fail('runtime manifest format mismatch')
    if rm['package'] != 'com.quasimorph.droid' or int(rm['steam_appid']) != 2059170:
        fail('runtime manifest package/app mismatch')
    if str(rm['obb_guid']).lower() != guid.lower():
        fail('runtime manifest obb_guid does not match guid file')
    for k in ('shim_sha256', 'zstd_sha256', 'harmony_sha256'):
        if not re.fullmatch(r'[0-9a-f]{64}', str(rm[k])):
            fail('runtime manifest invalid hash: ' + k)
    if args.shim_sha256 and args.shim_sha256.lower() != str(rm['shim_sha256']).lower():
        fail('tool component hash mismatch')
    rm_sha = hashlib.sha256(rm_bytes).hexdigest()

    entries = collect_files(args.assets, args.gamedata, mods=args.mods, extra=args.extra,
                            runtime_manifest=rm_bytes)
    out = os.path.abspath(args.out)
    out_dir = os.path.dirname(out)
    if not os.path.isdir(out_dir):
        fail('output directory does not exist: ' + out_dir)
    tmpdir = tempfile.mkdtemp(prefix='.qsm-pack-', dir=out_dir)
    try:
        obb_name = 'Quasimorph-data.obb'
        obb_path = os.path.join(tmpdir, obb_name)
        n_entries, obb_size = write_obb(obb_path, guid, entries)
        verify_obb(obb_path, guid, n_entries)
        obb_sha = sha256_file(obb_path)
        unity_version = args.unity_version
        if not unity_version and args.source_data:
            unity_version = read_unity_version(args.source_data)
        manifest = {
            'format': 1,
            'kind': 'quasimorph-data',
            'game': 'Quasimorph',
            'obb': obb_name,
            'obb_size': obb_size,
            'obb_sha256': obb_sha,
            'obb_guid': guid,
            'obb_entries': n_entries,
            'source': 'Steam Windows (Quasimorph_Data + GameData)',
            'source_fingerprint': args.source_fingerprint,
            'unity_version': unity_version,
            'package': str(rm['package']),
            'steam_appid': int(rm['steam_appid']),
            'shim_sha256': str(rm['shim_sha256']),
            'zstd_sha256': str(rm['zstd_sha256']),
            'harmony_sha256': str(rm['harmony_sha256']),
            'runtime_manifest_sha256': rm_sha,
            'converter': args.converter,
            'created_at': time.strftime('%Y-%m-%dT%H:%M:%SZ', time.gmtime()),
        }
        manifest_bytes = (json.dumps(manifest, indent=2, sort_keys=True) + '\n').encode('utf-8')

        bundle_tmp = os.path.join(tmpdir, 'Quasimorph-data.zip')
        with zipfile.ZipFile(bundle_tmp, 'w', compression=zipfile.ZIP_STORED, allowZip64=True) as z:
            # Write the already-verified OBB file without loading it into RAM.
            _zip_entry(z, obb_name, obb_path, extra_pad=True)
            _zip_entry(z, 'manifest.json', manifest_bytes, extra_pad=True)
        with zipfile.ZipFile(bundle_tmp) as z:
            names = z.namelist()
            if names != [obb_name, 'manifest.json']:
                fail('unexpected bundle entries: %r' % names)
            if z.getinfo(obb_name).file_size != obb_size:
                fail('bundle OBB size mismatch')

        os.replace(bundle_tmp, out)
        if args.obb_out:
            obb_out = os.path.abspath(args.obb_out)
            if os.path.exists(obb_out):
                os.unlink(obb_out)
            try:
                os.link(obb_path, obb_out)
            except OSError:
                shutil.copyfile(obb_path, obb_out)
        print('datapack_pack: wrote %s' % out)
        print('  OBB: %s entries, %d bytes (%.1f MiB), sha256 %s' %
              (n_entries, obb_size, obb_size / 2**20, obb_sha))
        print('  guid: %s' % guid)
        print('  manifest: %s' % json.dumps({k: manifest[k] for k in ('unity_version', 'source_fingerprint', 'shim_sha256')}))
    finally:
        shutil.rmtree(tmpdir, ignore_errors=True)
    return 0


if __name__ == '__main__':
    sys.exit(main())
