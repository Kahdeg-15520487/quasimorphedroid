# Quasimorph for Android

An unofficial Android port of [Quasimorph](https://store.steampowered.com/app/2059170/Quasimorph/). It runs on the device with touch controls or a gamepad. On the AYN Thor, the bottom screen doubles as a companion display.

The APK doesn't include the game. You'll need the Windows version installed through Steam on your PC, [Docker Desktop](https://www.docker.com/products/docker-desktop/) to convert the files, and an arm64 Android device running Android 7.1 or newer. The app checks Steam ownership every time you launch the game, so you'll need an internet connection even after signing in.

## Install

Download [Quasimorph-thin-arm64.apk](https://github.com/Kahdeg-15520487/quasimorphedroid/releases/latest/download/Quasimorph-thin-arm64.apk) and install it on your Android device.

On your PC, start Docker Desktop. In Steam, right-click **Quasimorph → Manage → Browse local files**. You should see both `Quasimorph_Data` and `GameData`.

Open PowerShell in that folder (type `powershell` in File Explorer's address bar and press Enter). Run:

```powershell
docker run --rm --pull=always -v "${PWD}:/game:ro" -v "${HOME}/QuasimorphPack:/out" ghcr.io/kahdeg-15520487/quasimorph-datapacker:latest
```

Docker reads the Steam installation without changing it and writes `Quasimorph-data.zip` to a folder called `QuasimorphPack`. Type `%USERPROFILE%\QuasimorphPack` in File Explorer's address bar to find it.

1. Copy `Quasimorph-data.zip` to **Downloads** on your Android device. Leave it zipped.
2. Open Quasimorph, tap **Import Quasimorph-data.zip**, and select the file.
3. Tap **Play** and sign in to the Steam account that owns the game.

The zip contains your copy of the game. Please don't share it or attach it to bug reports.

## Controls and display

Connecting a controller hides the on-screen gamepad. To change the size of the controls, text, or game UI, open **Quasimorph Android** in Mod Config Menu. Choose a screen preset or use **Advanced** for individual adjustments, then press **Save**.

Automatic switching to keyboard and mouse is off by default. You can turn it on under **Input** in the same menu.

## Updates

Install the new APK over the old one. APK updates replace the port runtime (shim, input, UI and companion), so your existing data pack keeps working. Run the Docker command again only if Steam has updated the game or a data-format change requires it, then import the new zip. `--pull=always` checks for the latest converter each time.

## Building from source

On Linux or WSL, run `./port/build_thin.sh` to build `dist/Quasimorph-thin-arm64.apk`. The first build generates a local signing key in `keys/`. Keep it if you want to install your own updates.

See [Docker builds and troubleshooting](port/DOCKER.md) for the converter, [data pack format and validation](port/DATAPACK.md) for the importer, and [the release workflow](.github/workflows/publish.yml) for CI.

The original port code and documentation are licensed under [Apache 2.0](LICENSE). [Third-party components](NOTICE) retain their own licenses. The license doesn't cover Quasimorph or its game files.
