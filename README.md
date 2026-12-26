# quasimorphedroid

Thin-APK build and PC-side data-pack creator for the native Android port of **Quasimorph**.

This repository intentionally contains **no game data** and no Quasimorph assemblies. The app is
split into two parts:

1. `port/build_thin.sh` builds a ~29 MB arm64-v8a APK containing the Unity player, Mono bridge,
   native launcher/importer and Java host — no levels, textures, `GameData`, managed game code or
   Addressables.
2. `port/makepack.sh` runs on the player's PC against their own Windows Steam copy and creates
   `Quasimorph-data.zip` (`Quasimorph-data.obb` + `manifest.json`). The player imports that bundle
   in the launcher; the launcher validates the manifest/guid/SHA-256 and atomically installs the
   OBB where Unity mounts it.

The data pack contains converted game data derived from the player's own Steam copy. It is private
and must never be uploaded to this repository, a release, or a website.

## Layout

```
port/
  build_thin.sh          thin arm64 APK (native LauncherActivity + UnityPlayerActivity)
  android/               manifest + LauncherActivity.java
  vendor/unity/          Unity Android player's small Java/res bootstrap files
  makepack.sh            one-command PC data-pack conversion (no Docker/Unity editor)
  datapack_pack.py       OBB + import-bundle packer/validator
  make-datapack-tools.sh package converter support for players (~40 MB, no game data)
  DATAPACK.md            data-pack format, importer contract, verification notes
  bootstrap_data.sh      dev prerequisites for makepack (player64, hlslcc, mono profiles, harmony)
  convert.sh ...         conversion stages reused by makepack.sh
  mono64-android.sh, mono64-bridge-android.sh, 0harmony.sh
                         prerequisites for the thin APK's arm64 Mono runtime
  shim/ patch/ companion/ thor/java/ native/
  shim/                  QuasimorphDroid.dll sources (Steam login, touch/gamepad, Thor companion)
  patch/                 dnlib IL patcher for the game assemblies
  companion/             AYN Thor bottom-screen companion layout engine
  android/               thin APK manifest + LauncherActivity
tools/portmaster-unity/  pmunity converter, runtime/mono64 bridge source, mono patches, hlslcc source
```

Build outputs go to `build/` and `dist/` and are gitignored, as are local keystores in `keys/`.

## Requirements (Linux x86-64 / WSL)

- Docker (`unityci/editor:6000.6.0f1-android-4` for the thin APK; a 2022.3 image for Mono class
  libraries used by the data pack; the Mono runtime build uses its own Dockerfile).
- Python 3 with `UnityPy==1.25.4`, `lz4==4.4.5`, `astc_encoder_py==0.1.12`, `pillow==12.3.0`,
  `texture2ddecoder==1.0.6`.
- .NET SDK/runtime (the patcher targets `net10.0`; `0harmony.sh` bootstraps what it needs).
- `git`, `curl`, `rsync`, C/C++ build tools (for HLSLcc / Mono).
- Your own Windows Steam installation of Quasimorph (`Quasimorph_Data/` + `GameData/`).

`UnityPlayerActivity.java`, the Unity Java runtime `classes.jar` and the Unity Android resource
stub are vendored under `port/vendor/unity/` so the thin APK can be compiled without downloading
the full Unity editor installer. They are Unity player files, not Quasimorph content.

## Build the thin APK

```bash
./port/build_thin.sh
# -> dist/Quasimorph-thin-arm64.apk (+ .apk.version)
```

`build_thin.sh` prepares `build/player64` (Unity Android player package, fetched from Unity),
`build/mono64` (Mono runtime for aarch64 Android + the libil2cpp bridge) and
`build/harmony/libmm_exhelper.so` if they are missing. It packages:

- `libunity.so`, `libmain.so` (arm64 IL2CPP player)
- `libil2cpp.so` (bridge), `libmonobdwgc-2.0.so`, `libmono-native.so`,
  `libMonoPosixHelper.so`, `libmonosgen-2.0.so`, `libmm_exhelper.so`
- Steam API stub libs compiled from `port/native/`
- `com.quasimorph.droid.LauncherActivity` (native import/status/Play UI)
- `com.quasimorph.droid.ThorSecondScreen` Java bridge for the companion
- `com.unity3d.player.UnityPlayerActivity`
- only `assets/unity_obb_guid` (fixed in `port/datapack_guid.txt`) and a minimal
  `assets/bin/Data/boot.config`; **no game data**

The APK checks its signing certificate and the data pack's compatibility with this build at
import and boot. **Steam login and game ownership are mandatory in every build**; there is no
anonymous/non-Steam build or toggle.

The APK is non-debuggable. On first run a local gitignored release-style key is generated at
`keys/quasimorph-release.keystore` (override with `KEYSTORE`, `KS_PASS`, `KEY_ALIAS`, `KEY_PASS`).
Use your real release key/CI secrets for public builds; never commit `keys/`.

## Easiest PC flow: one Docker image

Players need only the **thin APK** and the **data-pack Docker image**. The CI builds and pushes the
image to GHCR on every publish. With Docker Desktop installed, one command converts the player's
Steam copy:

```bash
docker run --rm \
  -v "<path to steamapps/common/Quasimorph>:/game:ro" \
  -v "<output folder>:/out" \
  ghcr.io/kahdeg-15520487/quasimorph-datapacker:latest
# -> <output folder>/Quasimorph-data.zip
```

The image contains converter code and static support only, no game data. Mount the Quasimorph
install folder (containing `Quasimorph_Data/` and `GameData/`). Copy `Quasimorph-data.zip` to the
device and import it in the app. See [`port/DOCKER.md`](port/DOCKER.md) for building it locally.

## Create the data pack (PC side)

Plain developer flow (after `port/bootstrap_data.sh`):

```bash
./port/makepack.sh --game "/path/to/steamapps/common/Quasimorph"
# -> dist/Quasimorph-data.zip  (Quasimorph-data.obb + manifest.json)
```

No Docker, Unity editor or APK build is used for the data pack. The script converts the player's own
game files:

- D3D11 shaders to GLES3/GLES3.1 and PC textures to ASTC
- platform retarget to Android, Addressables catalog CRC fixups, shader/HDR/cubemap fixups
- patched managed assemblies, Harmony, `GameData.zip`, and the `SteamThor` shim
- packs an aligned STORE zip OBB under 2 GiB with the fixed `unity_obb_guid` and a manifest

Stages are cached under `build/datapack-state/`; repeat runs skip completed work. `--repack` only
repacks the existing `build/android64m` tree (~8 s). `--force` redoes all conversion stages.
See [`port/DATAPACK.md`](port/DATAPACK.md) for the full format and options.

### Build-support tool bundle (CI / Docker image only)

`./port/make-datapack-tools.sh` builds `dist/Quasimorph-datapack-tools.zip` (~40 MB) for the CI and
the data-pack Docker build (`build-support` pre-release), with **no game data and no mods**. It is
internal build support; players do not download it or install Python/.NET. The player-facing route
is the single Docker image above.

## Install and import on Android

```bash
adb install -r dist/Quasimorph-thin-arm64.apk
# copy Quasimorph-data.zip to the device (e.g. Download/), then:
adb shell am start -n com.quasimorph.droid/com.quasimorph.droid.LauncherActivity
```

In the launcher:

1. **Import Quasimorph-data.zip** → choose the bundle via Android's document picker.
2. The launcher checks the manifest (`format`, `kind`, fixed GUID against the APK), verifies the
   OBB SHA-256/size, writes the OBB atomically to
   `Android/obb/com.quasimorph.droid/main.<versionCode>.com.quasimorph.droid.obb`, and shows
   detailed plain errors if anything does not match.
3. **Play** starts `UnityPlayerActivity`. On APK updates the launcher renames an existing OBB to the
   new `versionCode` filename. The data pack must be rebuilt whenever the app's pinned runtime files
   change (`QuasimorphDroid.dll`, `0Harmony.dll` or `ZstdSharp.dll` in `port/runtime-manifest.json`),
   or when the guid/format or game version changes; `port/makepack.sh` rejects a tool bundle whose
   shim hash does not match the pin.

The Android package is `com.quasimorph.droid`, minSdk 25 (Android 7.1; Recompa launcher targets
Android 8+), targetSdk 33, arm64-v8a only.

## Notes

- Steam login and ownership verification are enforced at build, import and runtime; saved sessions
  require a live ownership-ticket check on every launch (no offline fallback).
- Data packs and tool bundles must match the app build; mismatched combinations are rejected at
  import and boot.
- No Quasimorph files, saves, tokens or keystores are in this repository.
- Recompa metadata is in [`recompa.json`](recompa.json) and is attached to every `thin-*` release.
  Listing the port still needs the public GitHub repository, a public GHCR data-pack image and the
  GitHub topic `recompa`.
- See `port/DATAPACK.md` for the OBB bundle layout, import contract and emulator verification notes.

## License

The original QuasimorphDroid port code and documentation are licensed under the **Apache License
2.0** (`SPDX-License-Identifier: Apache-2.0`). See [`LICENSE`](LICENSE) and [`NOTICE`](NOTICE).

The repository also contains or fetches third-party/Unity material that is **not** covered by
Apache-2.0: Unity Android player files under `port/vendor/unity`, QRCoder (MIT) under
`port/shim/Qr`, and build-time libraries such as HarmonyX/0Harmony, MonoMod, Unity Mono/LLVM and
Python packages. Those remain under their own licenses. Quasimorph game code, assets and data are
not distributed here.
