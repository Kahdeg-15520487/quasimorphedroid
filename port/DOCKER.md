# Single Docker image for OBB data-pack creation

One image contains **all** PC-side data-pack tooling:

- Python 3.12 + pinned `UnityPy`, `Pillow`, `lz4`, `texture2ddecoder`, `astc_encoder_py`, etc.
- `pmunity` converter package
- Linux `pmhlslcc` shader converter
- `player64`, `unityjit-linux` class libraries, Harmony, `SteamThor` shim
- self-contained Linux `patch-selfcontained` IL patcher
- `makepack.sh` / `datapack_pack.py` / validation scripts

It contains **no** Quasimorph game data, saves, mods or signing keys. The game install is mounted
read-only and the image writes only the data-pack output. No host Python, .NET, WSL, C++ compiler
or local tools bundle is required — only Docker.

## Build the image (maintainer machine)

```bash
./port/build_docker_image.sh quasimorph-datapacker:local
# optional private registry tag:
# ./port/build_docker_image.sh ghcr.io/Kahdeg-15520487/quasimorph-datapacker:latest
```

`build_docker_image.sh` publishes the self-contained Linux patcher, runs
`port/make-datapack-tools.sh`, injects the patcher into the build context and runs `docker build`
against `port/docker/datapack.Dockerfile`. The image is about 580 MB uncompressed.

## Run on a player's PC (Docker only)

Linux / WSL / Steam Deck:

```bash
docker run --rm --user "$(id -u):$(id -g)" \
  -v "/path/to/steamapps/common/Quasimorph:/game:ro" \
  -v "$PWD:/out" \
  quasimorph-datapacker:local
# -> ./Quasimorph-data.zip
```

Windows Docker Desktop (PowerShell; no `--user` needed):

```powershell
docker run --rm `
  -v "C:\Program Files (x86)\Steam\steamapps\common\Quasimorph:/game:ro" `
  -v "${PWD}:/out" `
  quasimorph-datapacker:local
# -> .\Quasimorph-data.zip
```

The image produces a data pack tied to the app build; the thin APK checks compatibility on import
and on every boot. Steam login and ownership are mandatory in the app (no non-Steam or
offline-verification build).

The `/game` mount must be the **Quasimorph install folder** containing `Quasimorph_Data/` and
`GameData/` (not just `Quasimorph_Data`). The `/out` mount receives `Quasimorph-data.zip` (785 MB
for the current data), which the thin APK imports via its launcher.

First run takes about 2 minutes on the build machine (shader/texture conversion + packing). Each
container run is disposable; no cache volume is required. The host game folder is read-only and is
never modified.

### Troubleshooting

- If `/game` is wrong, the entrypoint prints `Quasimorph install not found at /game`.
- On failure, the container prints the last log lines and writes
  `/out/Quasimorph-datapack-error.log` for diagnosis (no game data is printed beyond paths and
  conversion stats).
- If output files are root-owned on Linux, include `--user "$(id -u):$(id -g)"` as shown.
- Optional environment variables: `GAME=/game`, `OUT=/out/Quasimorph-data.zip`,
  `QSM_WORK=/tmp/qsm-work`.

## Verified

`docker run` from the built image completed the full pipeline on the real Steam install:
`convert → managed → gamedata → overlay → android-data → pack`, producing
`Quasimorph-data.zip` (`Quasimorph-data.obb` 822,266,871 bytes, manifest SHA-256 matching). Compared
with the host-produced pack, all converted entries were byte-identical by size/CRC; only the
timestamped `assets/GameData.zip` archive differed (same size).

The GitHub Actions publish workflow (`.github/workflows/publish.yml`) builds and pushes
`ghcr.io/kahdeg-15520487/quasimorph-datapacker:latest` and creates the signed thin-APK GitHub
Release. It reads the static prerequisite bundles from the `build-support` release; refresh that
release whenever the pinned runtime/shim changes.
