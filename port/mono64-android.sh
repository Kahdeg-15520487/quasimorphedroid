#!/bin/bash
# Build Unity's Mono runtime (unity-<line>-mbe) for **aarch64 Android (bionic)**.
#
# tools/mono64/build-mono.sh builds it for aarch64 *Linux* (glibc) for PortMaster's handheld loader.
# An Android app cannot dlopen a glibc build, so the "Mono on the 64-bit player" route
# (docs/mono-arm64.md) needs the same runtime cross-compiled against the NDK instead. That is what
# this script does; the result is dropped next to the bridge (runtime/mono64) that stands in for
# libil2cpp.so and lets Unity's arm64 IL2CPP player run the game's assemblies on Mono's JIT.
#
#   port/mono64-android.sh            # 6000.6 (unity-6000.6-mbe), fetches the sources once
#   port/mono64-android.sh --check    # report what is missing / already built
#
# Output: build/mono64/out/<branch>/libmonobdwgc-2.0.so (+ libMonoPosixHelper.so, libmono-native.so,
# libmonosgen-2.0.so: libmono-native links against that runtime name as the build configures it) for
# arm64-v8a, API 25 (the NDK aliases API 25 to 24: Android 7.1 added no NDK APIs, and neither r23b
# nor r27c has an android25 platform).
#
# Sources and work tree are keyed by branch (build/mono64/{src,work,out}/<branch>), so a checkout
# of another Unity line cannot short-circuit the fetch or collide in the build tree.
#
# What it takes to cross-build (all learned the hard way):
#  * automake needs the Makefile.am of every AC_CONFIG_FILES entry: the test folders are stubbed.
#  * `make -C mono` does not build the collector; external/bdwgc must be built first.
#  * bionic defines neither __data_start nor _etext, and Unity's own Android build of this collector
#    references neither (nm -D on the armeabi-v7a libmonobdwgc-2.0.so shows no such undefined symbols):
#    it is configured with GC_DONT_REGISTER_MAIN_STATIC_DATA. Mono registers its own image static
#    data as roots, so the collector does not need the ELF data segment.
#  * libmono-native is built from corefx src/Native + the branch's external/corefx-bugfix, both
#    fetched, and the source patches of tools/mono64/patches (<name>-<line>.patch) are applied to
#    the build copy (thread-exit, managed-alloc).
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
LINE=${LINE:-6000.6}
BRANCH=unity-$LINE-mbe
W=${W:-$ROOT/build/mono64}
SRC=$W/src/$BRANCH
OUT=$W/out/$BRANCH
BUILD=$W/work/$BRANCH
PATCHES=$ROOT/tools/portmaster-unity/tools/mono64/patches
IMAGE=ua-mono64-android
PY=${PY:-$HOME/miniconda3/bin/python}
API=${API:-25}

if [ "${1:-}" = --check ]; then
  echo "sources:   $([ -f "$SRC/configure.ac" ] && echo present || echo MISSING)"
  echo "bdwgc:     $([ -f "$SRC/external/bdwgc/os_dep.c" ] && echo present || echo MISSING)"
  echo "corefx:    $([ -f "$SRC/external/corefx/src/Native/Unix/Common/pal_types.h" ] && echo present || echo MISSING)"
  echo "image:     $(docker image inspect "$IMAGE" >/dev/null 2>&1 && echo present || echo MISSING)"
  echo "built:     $(ls "$OUT"/libmonobdwgc-2.0.so 2>/dev/null || echo MISSING)"
  exit 0
fi

mkdir -p "$W" "$OUT" "$W/work"

# ---- sources (once per branch) --------------------------------------------------------------------
fetch_sources() {
  [ -f "$SRC/configure.ac" ] && [ -f "$SRC/external/bdwgc/os_dep.c" ] && \
    [ -f "$SRC/external/corefx/src/Native/Unix/Common/pal_types.h" ] && \
    [ -f "$SRC/external/corefx-bugfix/src/Native/Unix/System.Native/pal_io.c" ] && return 0
  echo "== fetching Unity-Technologies/mono $BRANCH"
  rm -rf "$SRC"; mkdir -p "$SRC"
  git clone -q --depth 1 --branch "$BRANCH" --filter=blob:none --no-checkout \
      https://github.com/Unity-Technologies/mono "$SRC"
  ( cd "$SRC"
    git sparse-checkout set --no-cone '/*' '!/mcs/class' '!/mcs/tests' '!/mcs/errors' '!/mcs/docs' \
        '!/mcs/tools' '!/mcs/packages' '!/acceptance-tests' '!/mono/tests' '!/netcore' \
        '!/external/*' '/external/corefx-bugfix/' '!/docs' || true
    git checkout -q )
  "$PY" - "$SRC" "$BRANCH" <<'EOF'
import io, json, os, sys, tarfile, urllib.request
src, branch = sys.argv[1], sys.argv[2]
def api(url):
    with urllib.request.urlopen(url) as r: return json.load(r)
ref = api(f'https://api.github.com/repos/Unity-Technologies/mono/commits/{branch}')['sha']
gc_ = api(f'https://api.github.com/repos/Unity-Technologies/mono/contents/external/bdwgc?ref={ref}')['sha']
ao  = api(f'https://api.github.com/repos/Unity-Technologies/bdwgc/contents/libatomic_ops?ref={gc_}')['sha']
cf  = api(f'https://api.github.com/repos/Unity-Technologies/mono/contents/external/corefx?ref={ref}')['sha']
def fetch(repo, sha, dest, only=None):
    if only is None:
        with urllib.request.urlopen(f'https://codeload.github.com/{repo}/tar.gz/{sha}') as r: data = r.read()
        os.makedirs(dest, exist_ok=True)
        with tarfile.open(fileobj=io.BytesIO(data)) as t:
            for m in t.getmembers():
                parts = m.name.split('/', 1)
                if len(parts) < 2: continue
                m.name = parts[1]
                t.extract(m, dest, filter='data')
    else:
        os.makedirs(dest, exist_ok=True)
        with urllib.request.urlopen(f'https://codeload.github.com/{repo}/tar.gz/{sha}') as r:
            with tarfile.open(fileobj=r, mode='r|gz') as t:
                for m in t:
                    parts = m.name.split('/', 1)
                    if len(parts) < 2: continue
                    if not any(parts[1] == p or parts[1].startswith(p + '/') for p in only): continue
                    m.name = parts[1]
                    t.extract(m, dest, filter='data')
    print('  fetched', repo, sha[:8], '->', os.path.relpath(dest, src))
fetch('Unity-Technologies/bdwgc', gc_, os.path.join(src, 'external/bdwgc'))
fetch('Unity-Technologies/libatomic_ops', ao, os.path.join(src, 'external/bdwgc/libatomic_ops'))
# libmono-native (mono/native) is built from corefx src/Native + the branch corefx-bugfix (checked
# out with the sources); external/corefx is a submodule of mono, fetched like bdwgc
fetch('mono/corefx', cf, os.path.join(src, 'external/corefx'), ['src/Native', 'LICENSE.TXT'])
open(os.path.join(src, 'external/bdwgc/.fetched'), 'w').write(f'mono {ref}\nbdwgc {gc_}\nlibatomic_ops {ao}\ncorefx {cf}\n')
EOF
}
fetch_sources

# ---- image ---------------------------------------------------------------------------------------
if ! docker image inspect "$IMAGE" >/dev/null 2>&1; then
  echo "== building $IMAGE"
  docker build -q -t "$IMAGE" -f "$ROOT/port/docker/mono64-android.Dockerfile" "$ROOT" >/dev/null
fi

# ---- build tree (a copy, so a re-run is clean) ----------------------------------------------------
DONE_STAMP=$BUILD/.mono64-android-built
if [ -n "${FORCE:-}" ] || [ ! -f "$DONE_STAMP" ]; then
rm -rf "$BUILD"
cp -a "$SRC" "$BUILD"
# source patches (tools/mono64/patches): thread-exit (bdwgc does not unregister a thread Mono has
# already detached), managed-alloc (the JIT managed allocator for Boehm, as the glibc tool)
# managed-alloc is NOT applied on Android: it needs bdwgc's THREAD_LOCAL_ALLOC (thread_local_alloc.c,
# where it defines GC_tl_try_malloc_kind/GC_tl_try_gcj_malloc), and bdwgc's Android configure here
# leaves that off (Makefile: "#am__append_8 = thread_local_alloc.c"), so the runtime ends up with
# undefined symbols and dlopen fails ("cannot locate symbol GC_tl_try_malloc_kind"). The glibc tool
# applies it (docs/mono-arm64.md); the APK never did.
for p in thread-exit-$LINE.patch; do
  [ -f "$PATCHES/$p" ] || continue
  echo "== patch $p"
  patch -d "$BUILD" -p1 -s --forward < "$PATCHES/$p" || { echo "$p does not apply"; exit 1; }
done
mkdir -p "$BUILD/acceptance-tests" "$BUILD/mono/tests" "$BUILD/mono/tests/assembly-load-reference" \
         "$BUILD/mono/tests/gc-descriptors" "$BUILD/mono/tests/testing_gac" \
         "$BUILD/mono/tests/fullaot-mixed" "$BUILD/mono/tests/llvmonly-mixed" "$BUILD/docs"
for d in acceptance-tests mono/tests mono/tests/assembly-load-reference mono/tests/gc-descriptors \
         mono/tests/testing_gac mono/tests/fullaot-mixed mono/tests/llvmonly-mixed docs; do
  [ -f "$BUILD/$d/Makefile.am" ] || echo '# stand-in (the sources leave the tests out)' > "$BUILD/$d/Makefile.am"
done
: > "$BUILD/acceptance-tests/microbench-perf.sh.in"
: > "$BUILD/mono/tests/tests-config.in"

# bionic defines no __data_start (glibc's linker script does) while bdwgc's DATASTART references it.
# On Android dl_iterate_phdr always reports the program's segments, so the fallback that would use
# this value is never reached - the link only needs the symbol. Weak, as os_dep.c declares it.
if ! grep -q GC_ANDROID_DATA_START_SHIM "$BUILD/external/bdwgc/os_dep.c"; then
  cat >> "$BUILD/external/bdwgc/os_dep.c" <<'SHIM'

/* --- port/mono64-android.sh: bionic's linker script defines no __data_start for a shared object */
#if defined(__ANDROID__) && !defined(GC_ANDROID_DATA_START_SHIM)
# define GC_ANDROID_DATA_START_SHIM 1
__attribute__((weak)) int __data_start[1];
#endif
SHIM
fi

# Mono's AOT/JIT signal-context reader assumes every signal carries an FPSIMD record. A signal raised
# with tgkill (which the Boehm collector's stop-the-world uses) need not have one, and an arm64
# process running under an x86 translator (the emulator's ndk_translation) never fills it. Read the
# FP registers when the record is there instead of aborting; on a real device it always is.
if ! grep -q "port/mono64-android.sh" "$BUILD/mono/utils/mono-context.c"; then
  "$PY" - "$BUILD/mono/utils/mono-context.c" <<'EOF'
import sys
p = sys.argv[1]
s = open(p).read()
old = "\tg_assert (fpctx->head.magic == FPSIMD_MAGIC);\n\tfor (i = 0; i < 32; ++i)\n\t\tmctx->fregs [i] = fpctx->vregs [i];"
new = ("\t/* port/mono64-android.sh: a signal raised with tgkill need not carry an FPSIMD record,\n"
       "\t   and an arm64 process under an x86 translator never has one. The FP registers only\n"
       "\t   matter for conservative scanning, so read them when the record is there. */\n"
       "\tif (fpctx->head.magic == FPSIMD_MAGIC)\n"
       "\t\tfor (i = 0; i < 32; ++i)\n"
       "\t\t\tmctx->fregs [i] = fpctx->vregs [i];")
assert old in s, 'mono-context.c: pattern not found'
open(p, 'w').write(s.replace(old, new))
EOF
fi

echo "== configure + build (aarch64-linux-android$API)"
docker run --rm -e API="$API" -v "$BUILD":/w -w /w "$IMAGE" bash -c '
set -e
# The NDK has no API-25 platform (meta/platforms.json aliases 25 to 24: Android 7.1 added no NDK
# APIs): r23b has no aarch64-linux-android25-clang wrapper, so use the API-24 one for API 25.
AAPI=$API
while [ ! -x $TC/bin/aarch64-linux-android$AAPI-clang ] && [ $AAPI -gt 21 ]; do AAPI=$((AAPI-1)); done
echo "== target aarch64-linux-android$AAPI (requested API $API)"
export CC=$TC/bin/aarch64-linux-android$AAPI-clang CXX=$TC/bin/aarch64-linux-android$AAPI-clang++
export AR=$TC/bin/llvm-ar RANLIB=$TC/bin/llvm-ranlib STRIP=$TC/bin/llvm-strip NM=$TC/bin/llvm-nm
# bionic has no __data_start/_etext: Unity builds the collector without the ELF data-segment scan
export CFLAGS="-fPIC -O2 -g -DGC_DONT_REGISTER_MAIN_STATIC_DATA" CXXFLAGS="-fPIC -O2 -g"
export LIBS="-llog"
# autogen.sh: autoreconf first (the sources ship configure.ac only), then configure
./autogen.sh --host=aarch64-linux-android --build=x86_64-pc-linux-gnu \
  --with-gc=boehm --disable-mcs-build --disable-nls --without-ikvm-native \
  --disable-llvm --disable-dtrace --disable-btls --disable-dependency-tracking \
  --with-tls=__thread --without-mono_aot > /w/configure.log 2>&1 || { tail -25 /w/configure.log; exit 1; }
make -C external/bdwgc -j8 > /w/make-gc.log 2>&1 || { tail -25 /w/make-gc.log; exit 1; }
# mono/ recurses in dependency order (metadata before mini, native last, with its corefx sources)
make -C mono -j'"$(nproc)"' -k > /w/make-mono.log 2>&1 || true
[ -f mono/mini/.libs/libmonoboehm-2.0.so ] || { grep -n -B2 -A6 -m2 -E "error:|undefined symbol" /w/make-mono.log; echo "no shared mono runtime built"; exit 1; }
[ -f mono/native/.libs/libmono-native.so ] || { echo "mono/native did not build:"; grep -n -B2 -A8 -m3 -E "error:|Error " /w/make-mono.log | head -60; }
make -C support -j4 > /w/make-support.log 2>&1 || { tail -20 /w/make-support.log; exit 1; }
ls -la mono/mini/.libs/libmono*.so support/.libs/libMonoPosixHelper.so mono/native/.libs/libmono-native.so 2>/dev/null | awk "{print \$5, \$9}"
touch /w/.mono64-android-built
'
else
  echo "== runtime already built in $BUILD (FORCE=1 to rebuild)"
fi

# Unity ships the Boehm runtime as libmonobdwgc-2.0.so (its own build name); libtool calls it
# libmonoboehm-2.0.so. Rename to Unity's name so the bridge finds it without UA_MONO64_RUNTIME.
MISSING=0
for f in libmonobdwgc-2.0.so libMonoPosixHelper.so libmono-native.so libmonosgen-2.0.so; do
  alt=$(echo "$f" | sed 's/^libmonobdwgc/libmonoboehm/')
  src=""
  for cand in "$BUILD/mono/mini/.libs/$f" "$BUILD/mono/mini/.libs/$alt" \
              "$BUILD/support/.libs/$f" "$BUILD/mono/native/.libs/$f"; do
    [ -f "$cand" ] && { src=$cand; break; }
  done
  if [ -n "$src" ]; then
    cp "$src" "$OUT/$f"          # under the name the bridge dlopens (libmonobdwgc-2.0.so)
    printf '   %-24s %s\n' "$f" "$(stat -c%s "$src") bytes"
  else
    echo "mono64-android: $f was not built in $BUILD" >&2
    MISSING=1
  fi
done
[ "$MISSING" = 0 ] || exit 1
cp "$BUILD/configure.log" "$OUT/" 2>/dev/null || true
cp "$SRC/external/bdwgc/.fetched" "$OUT/SOURCE.txt" 2>/dev/null || true
echo "== done: $OUT"
ls -l "$OUT" | tail -5
