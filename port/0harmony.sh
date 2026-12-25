#!/bin/bash
# Build 0Harmony (HarmonyX + MonoMod with Android support) for the port -> build/work/Managed/0Harmony.dll
#
# The game ships 0Harmony 2.4.3 (HarmonyX + MonoMod.Core 1.3.6 merged). MonoMod.Core has no Android
# ISystem there (PlatformTriple.CreateCurrentSystem throws NotImplementedException for OSKind.Android),
# so every Harmony.Patch fails with "The method or operation is not implemented".
# MonoMod has an open PR adding an Android ISystem: MonoMod/MonoMod#331 "Add Android support"
# (branch All-Of-Us-Mods/MonoMod reorganize @ 4cd6496b). This builds HarmonyX master against that
# MonoMod, applies port/0harmony-patches/monomod-android.patch (two small hooks the Android port
# needs: MONOMOD_ANDROID_NEH_PATH, MONOMOD_FORCE_ARCH - see the patch) and merges everything into
# one 0Harmony.dll the way the game's original is merged (ILRepack, internalized).
#
# Outputs:
#   build/harmony/0Harmony.452.merged.dll   (copied to build/work/Managed/0Harmony.dll)
#   build/harmony/libmm_exhelper.so         (Android arm64 native exception helper, packed as an APK lib)
# Needs: git, network (NuGet + GitHub), ~/.dotnet or the .NET SDK 8+ (used to bootstrap ilrepack).
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
H=$ROOT/build/harmony
MM=$H/src/monomod
HX=$H/src/harmonyx
MM_URL=https://github.com/All-Of-Us-Mods/MonoMod.git
MM_COMMIT=4cd6496b5a05cfb5ff06b11e1ad5951507131b81   # MonoMod/MonoMod#331 head (Android support)
HX_URL=https://github.com/BepInEx/HarmonyX.git
HX_COMMIT=217cc408cc3909ee67c727a2d782bede84f6c2b1 # master 2.16.1, MonoMod.RuntimeDetour 25.3.5
DOTS=$HOME/.dotnet
HOSTPATH="$DOTS:$PATH"

mkdir -p "$H/src"

if [ ! -d "$H/dotnet11rc" ]; then  # MonoMod global.json wants 11.0.100-rc.1 (allowPrerelease)
  curl -sSL https://dot.net/v1/dotnet-install.sh -o "$H/dotnet-install.sh"
  bash "$H/dotnet-install.sh" --version 11.0.100-rc.1.26425.128 --install-dir "$H/dotnet11rc" --no-path
fi
if [ ! -d "$H/dotnet11" ]; then    # HarmonyX global.json wants a non-prerelease SDK
  [ -f "$H/dotnet-install.sh" ] || curl -sSL https://dot.net/v1/dotnet-install.sh -o "$H/dotnet-install.sh"
  bash "$H/dotnet-install.sh" --channel 11.0 --install-dir "$H/dotnet11" --no-path
fi
if [ ! -x "$H/tools/ilrepack" ]; then
  mkdir -p "$H/tools"
  DOTNET_ROOT=$DOTS PATH=$HOSTPATH dotnet tool install dotnet-ilrepack --tool-path "$H/tools"
fi

echo "== sources"
[ -d "$MM/.git" ] || git clone "$MM_URL" "$MM"
[ -d "$HX/.git" ] || git clone "$HX_URL" "$HX"
git -C "$MM" fetch --all --quiet || true
git -C "$MM" checkout --quiet "$MM_COMMIT"
git -C "$MM" submodule update --init --recursive --depth 1 --quiet
git -C "$MM" checkout -- .
git -C "$MM" apply "$ROOT/port/0harmony-patches/monomod-android.patch"
git -C "$HX" checkout --quiet "$HX_COMMIT"
git -C "$HX" checkout -- .

echo "== MonoMod build"
cd "$MM"
DOTNET_ROOT=$H/dotnet11rc PATH=$H/dotnet11rc:$PATH dotnet build src/MonoMod.RuntimeDetour/MonoMod.RuntimeDetour.csproj -c Release -f net452 > /tmp/mm_rd452.log 2>&1
DOTNET_ROOT=$H/dotnet11rc PATH=$H/dotnet11rc:$PATH dotnet build src/MonoMod.RuntimeDetour/MonoMod.RuntimeDetour.csproj -c Release -f netstandard2.0 > /tmp/mm_rdns.log 2>&1

echo "== MonoMod packages (netstandard2.0 pack + net452 libs)"
rm -f "$H/src/feedns"/*
mkdir -p "$H/src/feedns"
for p in MonoMod.Utils MonoMod.Core MonoMod.RuntimeDetour; do
  DOTNET_ROOT=$H/dotnet11rc PATH=$H/dotnet11rc:$PATH dotnet pack src/$p/$p.csproj -c Release \
    -p:TargetFrameworks=netstandard2.0 -p:EnablePackageValidation=false -p:DoNotAddSuffix=true \
    -o "$H/src/feedns" > /tmp/mm_packns_$p.log 2>&1
done
cd "$H/src" && python3 - <<'PY'
import zipfile, glob, os, re
feed = 'feedns'
for pkg in sorted(glob.glob(feed + '/*.nupkg')):
    base = os.path.basename(pkg)
    for pid in ('MonoMod.RuntimeDetour', 'MonoMod.Core', 'MonoMod.Utils'):
        if base.startswith(pid + '.'):
            break
    src = os.path.join('monomod', 'artifacts', 'bin', pid, 'release_net452')
    tmp = pkg + '.tmp'
    zin = zipfile.ZipFile(pkg)
    zout = zipfile.ZipFile(tmp, 'w', zipfile.ZIP_DEFLATED)
    for item in zin.infolist():
        data = zin.read(item.filename)
        if item.filename.endswith('.nuspec'):
            s = data.decode('utf-8-sig')
            m = re.search(r'<group targetFramework="\.NETStandard2\.0">(.*?)</group>', s, re.S)
            if m and '.NET452' not in s:
                s = s.replace(m.group(0), m.group(0) + '\n      <group targetFramework=".NET452">' + m.group(1) + '</group>')
            data = s.encode('utf-8')
        zout.writestr(item, data)
    for f in os.listdir(src):
        if f.endswith('.dll'):
            zout.write(os.path.join(src, f), 'lib/net452/%s' % f)
    zout.close(); zin.close(); os.replace(tmp, pkg)
PY
# drop any extracted copies of the packages we just (re)built so NuGet restores the local ones
rm -rf "$HOME/.nuget/packages/monomod.runtimedetour" "$HOME/.nuget/packages/monomod.core" "$HOME/.nuget/packages/monomod.utils"

echo "== HarmonyX build (net452, against MonoMod 25.4.0)"
cd "$HX"
rm -rf Harmony/obj/Release/net452 Harmony/bin/Release/net452
DOTNET_ROOT=$H/dotnet11 PATH=$H/dotnet11:$PATH dotnet build Harmony/Harmony.csproj -c Release -f net452 \
  -p:MonoModRuntimeDetour=25.4.0 \
  -p:RestoreSources="$H/src/feedns;https://api.nuget.org/v3/index.json" > /tmp/hx_build452.log 2>&1

echo "== merge into 0Harmony.dll (ILRepack)"
cd Harmony/bin/Release/net452
# net47 System.ValueTuple only references mscorlib; the netstandard1.0 one (what NuGet picks for
# net452) references System.Runtime/System.Collections facades that Unity's Mono does not have.
VALUETUPLE="$HOME/.nuget/packages/system.valuetuple/4.5.0/lib/net47/System.ValueTuple.dll"
DOTNET_ROOT=$DOTS PATH=$HOSTPATH "$H/tools/ilrepack" /out:"$H/0Harmony.452.merged.dll" /internalize /lib:. \
  0Harmony.dll MonoMod.RuntimeDetour.dll MonoMod.Core.dll MonoMod.Utils.dll MonoMod.Iced.dll MonoMod.Backports.dll \
  MonoMod.ILHelpers.dll Mono.Cecil.dll Mono.Cecil.Mdb.dll Mono.Cecil.Pdb.dll Mono.Cecil.Rocks.dll "$VALUETUPLE" \
  > /tmp/ilrepack452.log 2>&1

cp "$MM/artifacts/obj/MonoMod.Core/release_netstandard2.0/arm64/android.so" "$H/libmm_exhelper.so"
echo "== done: $H/0Harmony.452.merged.dll ($(stat -c%s "$H/0Harmony.452.merged.dll") bytes)"
echo "          $H/libmm_exhelper.so ($(stat -c%s "$H/libmm_exhelper.so") bytes)"
