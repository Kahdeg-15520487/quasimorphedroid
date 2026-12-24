#!/usr/bin/env python3
"""Replace the AArch64 SEVL/WFE spin-wait hints with NOPs in an arm64 ELF (in place).

Unity 6000.6.0f1's libunity.so uses the classic `sevl; wfe` spin loop in 70 places (std::atomic
waits: `while (load != expected) { sevl; wfe; }`). The x86_64 emulator's ARM translator
(ndk_translation, Android 14) does not implement SEVL and aborts the app with
"ndk_translation: Undefined instruction 0xd50320bf" at translation time.

SEVL and WFE are HINT-class instructions: a CPU is allowed to treat them as NOPs, and these
loops re-check their condition every iteration, so NOP is behaviour-preserving (a busy-wait
instead of an event wait). On real arm64 phones the patched copy behaves exactly like the
original; on the emulator it is the difference between booting and a SIGABRT.

    python port/arm64_hintfix.py <elf>
"""
import struct
import sys

HINTS = {
    0xD50320BF: 'sevl',   # 0xd50320bf
    0xD503205F: 'wfe',    # 0xd503205f
}
NOP = 0xD503201F


def main() -> int:
    if len(sys.argv) != 2:
        raise SystemExit(__doc__)
    path = sys.argv[1]
    with open(path, 'rb') as fh:
        data = bytearray(fh.read())
    counts = {}
    for i in range(0, len(data) - 3, 4):
        w = struct.unpack_from('<I', data, i)[0]
        if w in HINTS:
            counts[HINTS[w]] = counts.get(HINTS[w], 0) + 1
            struct.pack_into('<I', data, i, NOP)
    if counts:
        with open(path, 'wb') as fh:
            fh.write(bytes(data))
    print('hintfix: %s: %s' % (path, counts or 'nothing to patch'))
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
