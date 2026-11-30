# SPT Mod Installer

A Windows app for finding, installing, updating and checking mods for
[SPT](https://www.sp-tarkov.com/) (single-player Escape from Tarkov), using the mod catalog on
[sp-mod.com](https://sp-mod.com).

Point it at your SPT folder and it shows every mod made for your SPT version. Tick what you want and it
downloads, unpacks and installs it, together with the mods it needs. It remembers what it installed, so
mods can be updated or cleanly removed later. It can also scan your folder to tell you what is actually
installed and whether it will load.

## Features

**Browse mods**
- The whole sp-mod.com catalog for the SPT version in your folder (read from SPT itself), each mod at its
  newest version made for that SPT version. Addons are listed under their mod.
- Search, category, Fika-compatible only, show installed / updates / not installed / ticked, sort by
  downloads, recently updated or name.
- Install ticked mods in one go: downloads run in parallel, installs run one at a time.
- Mods the ticked ones need are added automatically (sp-mod.com resolves dependencies for your SPT
  version), and so is an addon's main mod. The confirmation lists everything that will be installed.
- Mods already in your folder that this app did not install are recognised by their dll and marked.

**Installed**
- Everything this app installed, with the files each mod wrote.
- Check for updates asks sp-mod.com which installed mods have a newer version for your SPT version, and
  warns when updating one would break another installed mod.
- Update or uninstall ticked mods. Uninstalling removes only files that mod installed and keeps files
  another installed mod also uses. Updating removes files the old version had and the new one no longer
  ships.
- Updates are never ticked automatically, so a group playing together (e.g. with Fika) keeps identical
  versions until someone decides to update.

**Shared lists**
- Paste an sp-mod.com list someone shared (`https://sp-mod.com/list/...`). Its mods you don't have yet
  are ticked in Browse, ready to install.

**Scan folders**
- Identifies every client plugin (`BepInEx\plugins`) and server mod (`SPT_Runtime\user\mods`): by
  matching files against downloaded archives, by the GUID and version inside the mod's dll, or by name.
  Each item shows how certain the match is.
- Runs the checks SPT and BepInEx do when they load mods, before you start the game: the SPT version a
  server mod is made for, missing dependencies or ones in the wrong version, mods that declare each other
  incompatible, and the same mod installed twice.
- Compares versions the way SPT sees them: the dll on disk against the same dll in the downloaded archive.

**Also**
- Drag mod archives (.zip, .7z, .rar) onto the window, or use Add archives, to install files you already
  have.
- Downloaded archives are kept in a cache folder, so reinstalling needs no download and the app works
  offline once mods are downloaded.
- Interrupted installs are recorded and can be finished or removed.
- Versions you changed by hand (e.g. rolled a mod back) are detected and left alone.

## Requirements

- Windows 10 (1809) or later, x64.
- An SPT install (the folder with `BepInEx` and `SPT_Runtime`).
- Nothing else: the exe is self-contained.

## Getting started

1. Download `SptModInstaller.exe` from the [latest release](https://github.com/smorz985/SPTModLoader/releases/latest) and run it.
2. Choose your SPT folder, and a folder to keep downloaded archives in.
3. Close the SPT server, launcher and game, and back up your SPT folder if you have not already.
4. In **Browse mods**, tick the mods you want and press **Download & install ticked**.

Some mods are hosted where files cannot be downloaded directly (Google Drive, Mega and similar). Those
are marked **Manual**: Open takes you to the download page, and once downloaded you can drag the archive
onto the window.

Mods whose archive has no `BepInEx` or `user` folder cannot be placed automatically and are also marked
Manual; install those by hand following the mod's instructions.

## Where things are kept

| What | Where |
| --- | --- |
| Installed mods record | `<SPT>\SptModDownloader.installed\` (one JSON file per mod) |
| Downloaded archives, catalog, download index | the cache folder you choose |
| Settings | `%LOCALAPPDATA%\SptModDownloader\settings.json` |

## Being nice to sp-mod.com

The app uses sp-mod.com's [public API](https://sp-mod.com/docs/index.html) and keeps within its published
rate limits: requests are spaced out and a "too many requests" answer is waited out. The catalog is
saved locally and later refreshes only ask for mods that changed.

## Building from source

Requires the .NET 11 SDK on Windows.

```sh
dotnet build SptModDownloader -c Release -p:Platform=x64
dotnet publish SptModDownloader/SptModDownloader.csproj -c Release -o publish
```

`publish\SptModInstaller.exe` is a single self-contained file.

The solution has two projects:

- `SptModDownloader.Core`: everything that is not UI (catalog, downloads, install, scanning,
  compatibility checks).
- `SptModDownloader`: the WinUI 3 desktop app.

See [CLAUDE.md](CLAUDE.md) for a detailed tour of the code.

## License

[MIT](LICENSE): free to use, copy, modify and distribute, including commercially; keep the copyright
notice. The released exe also contains third-party components under their own licenses, notably 7-Zip
(LGPL with the unRAR restriction); see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Disclaimer

Not affiliated with SPT or sp-mod.com. Mods are made by their authors and downloaded from wherever they
host them; this app only installs them. Installing mods overwrites files in your SPT folder, so keep a
backup.
