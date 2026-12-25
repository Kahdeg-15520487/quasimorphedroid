#!/usr/bin/env python3
"""Generate BuildIntegrity.java and native bridge_anchors.h from port/runtime-manifest.json."""
import hashlib
import json
import re
import sys


def load_manifest(path):
    m = json.load(open(path, encoding="utf-8"))
    if m.get("schema") != 1 or m.get("format") != 1 or m.get("kind") != "quasimorph-data":
        raise SystemExit("runtime manifest schema/format mismatch")
    if m.get("package") != "com.quasimorph.droid" or m.get("steam_appid") != 2059170:
        raise SystemExit("runtime manifest package/app mismatch")
    for k in ("shim_sha256", "zstd_sha256", "harmony_sha256"):
        if not re.fullmatch(r"[0-9a-f]{64}", str(m.get(k, ""))):
            raise SystemExit("runtime manifest missing/invalid " + k)
    return m


def write_java(m, out, cert):
    cert = cert.lower()
    if not re.fullmatch(r"[0-9a-f]{64}", cert):
        raise SystemExit("invalid certificate fingerprint")

    def esc(v):
        return str(v).replace("\\", "\\\\").replace('"', '\\"')

    with open(out, "w", encoding="utf-8") as f:
        f.write("package com.quasimorph.droid;\n\n")
        f.write("final class BuildIntegrity {\n")
        f.write("    static final int PACK_FORMAT = %d;\n" % int(m["format"]))
        f.write('    static final String PACK_KIND = "%s";\n' % esc(m["kind"]))
        f.write('    static final String PACKAGE_NAME = "%s";\n' % esc(m["package"]))
        f.write('    static final String OBB_GUID = "%s";\n' % esc(m["obb_guid"]))
        f.write("    static final int STEAM_APPID = %d;\n" % int(m["steam_appid"]))
        f.write('    static final String SHIM_SHA256 = "%s";\n' % esc(m["shim_sha256"]))
        f.write('    static final String HARMONY_SHA256 = "%s";\n' % esc(m["harmony_sha256"]))
        f.write('    static final String ZSTD_SHA256 = "%s";\n' % esc(m["zstd_sha256"]))
        f.write('    static final String CERT_SHA256 = "%s";\n' % esc(cert))
        f.write("    private BuildIntegrity() {}\n}\n")


def fmt_c_bytes(data):
    return ", ".join("0x%02xu" % b for b in data)


def write_bridge_header(m, out):
    guid = str(m["obb_guid"])
    appid = int(m["steam_appid"])

    def emit_anchor(f, label, key_name):
        digest = bytes.fromhex(str(m[key_name]))
        mask = hashlib.sha256(("qsm-anchor-mask:%s:%s:%d" % (label, guid, appid)).encode("utf-8")).digest()
        masked = bytes(a ^ b for a, b in zip(digest, mask))
        f.write("static const uint8_t QSM_%s_MASK[32] = { %s };\n" % (label, fmt_c_bytes(mask)))
        f.write("static const uint8_t QSM_%s_MASKED[32] = { %s };\n" % (label, fmt_c_bytes(masked)))

    with open(out, "w", encoding="utf-8") as f:
        f.write("#ifndef QSM_BRIDGE_ANCHORS_H\n")
        f.write("#define QSM_BRIDGE_ANCHORS_H\n\n")
        f.write("#include <stdint.h>\n\n")
        f.write("#define QSM_STEAM_APPID %du\n\n" % appid)
        emit_anchor(f, "SHIM", "shim_sha256")
        emit_anchor(f, "HARMONY", "harmony_sha256")
        emit_anchor(f, "ZSTD", "zstd_sha256")
        f.write("\n#endif\n")


def main():
    if len(sys.argv) == 4 and sys.argv[1] == "--bridge-header":
        m = load_manifest(sys.argv[2])
        write_bridge_header(m, sys.argv[3])
        return
    if len(sys.argv) == 4:
        m = load_manifest(sys.argv[1])
        write_java(m, sys.argv[2], sys.argv[3])
        return
    raise SystemExit(
        "usage: build_integrity.py <runtime-manifest.json> <out.java> <cert-sha256>\n"
        "       build_integrity.py --bridge-header <runtime-manifest.json> <out.h>"
    )


if __name__ == "__main__":
    main()
