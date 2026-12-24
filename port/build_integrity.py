#!/usr/bin/env python3
"""Generate the thin APK's BuildIntegrity.java from port/runtime-manifest.json."""
import json
import re
import sys

def main():
    if len(sys.argv) != 4:
        raise SystemExit("usage: build_integrity.py <runtime-manifest.json> <out.java> <cert-sha256>")
    manifest, out, cert = sys.argv[1], sys.argv[2], sys.argv[3].lower()
    m = json.load(open(manifest, encoding="utf-8"))
    if m.get("schema") != 1 or m.get("format") != 1 or m.get("kind") != "quasimorph-data":
        raise SystemExit("runtime manifest schema/format mismatch")
    if m.get("package") != "com.quasimorph.droid" or m.get("steam_appid") != 2059170:
        raise SystemExit("runtime manifest package/app mismatch")
    for k in ("shim_sha256", "zstd_sha256", "harmony_sha256"):
        if not re.fullmatch(r"[0-9a-f]{64}", str(m.get(k, ""))):
            raise SystemExit("runtime manifest missing/invalid " + k)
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
        f.write('    static final String CERT_SHA256 = "%s";\n' % esc(cert))
        f.write("    private BuildIntegrity() {}\n}\n")

if __name__ == "__main__":
    main()
