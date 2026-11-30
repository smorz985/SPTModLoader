# SPT Mod Installer

Windows desktop app that browses, downloads and installs mods for SPT (single-player Escape from Tarkov)
from [sp-mod.com](https://sp-mod.com), tracks what it installed, and scans the SPT folder to identify
and compatibility-check every mod on disk.

- .NET 11, WinUI 3 (Windows App SDK 2.7), unpackaged, self-contained, single-file exe `SptModInstaller.exe`.
- Two projects (`SptModDownloader.slnx`):
  - `SptModDownloader.Core` (net11.0): all logic, no UI. Usable from file-based C# scripts for testing.
  - `SptModDownloader` (net11.0-windows, WinUI): one window, `MainWindow.xaml(.cs)`, x:Bind everywhere.
- Version lives in `SptModDownloader/SptModDownloader.csproj` (`<Version>`). Bump it for each published build.

## Build and publish

```sh
dotnet build SptModDownloader -c Release -p:Platform=x64
dotnet publish SptModDownloader/SptModDownloader.csproj -c Release -o publish-X.Y.Z -v q -nologo
```

- Publish to a new `publish-X.Y.Z` folder each time: if the user has an older exe running from a folder,
  publishing over it fails in GenerateBundle ("forbidden to change Manifest state"). `publish*/` is gitignored.
- The NETSDK1244 warning (IncludeAllContentForSelfExtract) is expected.
- 7-Zip: `SevenZipExtractor`'s x64 `7z.dll` is embedded in Core and extracted to
  `%LOCALAPPDATA%\SptModDownloader\7z-<size>\` at first use (`NativeSevenZip`). SharpCompress is only a
  fallback for archives 7z.dll cannot open.
- Settings: `%LOCALAPPDATA%\SptModDownloader\settings.json` (`SptFolder`, `CacheFolder`, `ListUrl`).

## UI (MainWindow)

Top row: SPT folder + download cache folder (shared by all tabs). `ApplySptFolder()` detects the install
and its SPT version; it is called explicitly from the constructor because TextChanged is not raised for
the first assignment.

Tabs:

1. **Browse mods** (main): the sp-mod.com catalog for the detected SPT version. Search (name/teaser),
   category, show filter (All / Installed / Update available / Not installed / Ticked), sort (downloads /
   updated / name), Fika-only. Addons are listed right under their mod, indented. Local archives sort first.
   "Download & install ticked" first adds what the ticked mods need (`AddRequirementsAsync`: an addon's
   parent mod + `/mods/dependencies`), lists them in the confirmation dialog, then runs the pipeline.
   Rows: version + SPT constraint + installed label ("installed", "installed X", or "on disk (dll X)" for
   mods found by GUID that this app did not install), downloads, status/progress, Open (page, manual
   download host, or the local archive in Explorer).
2. **Installed**: manifests written by this app. Search box (name or update note), Check for updates
   (`/mods/updates`: update / blocked by another mod / up to date / not for this SPT; addons compared with
   the catalog), Update ticked, Uninstall ticked. Tick shown/Untick shown act on visible rows only; Update
   and Uninstall act on all ticked rows.
3. **Shared lists**: a convenience. Load an sp-mod.com list URL (scraped), which ticks its not-yet-installed
   mods in Browse. List mods missing from the catalog (other SPT version, hidden) get their own rows with
   the list's version. "Show ticked in Browse" switches tab with the Ticked filter.
4. **Scan folders**: identifies every client plugin and server mod on disk and runs compatibility checks
   (see Scanner). Filters: Hide verified, Problems only; Copy report (tab-separated).

Drag and drop (whole window) or "Add archives…": archives are copied into the cache and installed as
`Local` rows (or matched to a catalog/list row when the file name equals that row's cached archive).

State in `MainWindow.xaml.cs`: `_all` (every row: catalog + list-only + local), `_visible` (filtered),
`_listEntries` (the shared list mapped onto `_all` rows), `_catalog`, `_sptVersion`, `_diskGuids`
(GUID -> dll version on disk), `_cts` (non-null while a check/download runs; rebuilds wait via
`_rebuildPending`). `BuildEntriesAsync()` rebuilds rows (keeps ticks), then runs an offline status check
and disk badges. Another running instance blocks checks/installs (`OtherInstanceRunning`).

Row templates bind to `ModEntry` (Core), `InstalledModItem`, `ScannedItem`. Small x:Bind helpers live in
`Ui.cs` (`VisibleIf`, `Indent`).

## Core: data and pipeline

- `ModEntry`: one row (Kind `Mod`/`Addon`/`Local`, Id, Slug, Name, Version, SptVersion constraint, catalog
  fields Guid/Teaser/Downloads/Category/FikaCompatible/Updated/SizeBytes, `Parent` for addons). Mutable
  status/progress/message/IsSelected/InstalledVersion/OnDisk raise PropertyChanged on the subscriber's
  SynchronizationContext, so background threads can update rows.
- `ModCatalog`: fetches `/api/v0/mods?filter[spt_version]=V&include=versions,category&sort=created_at`
  (50/page, ~19 pages, ~12 s) and all addons (`/addons?include=versions`, ~4 pages). Saved as
  `catalog.json` in the cache. Refresh is incremental (`filter[updated_between]` since last fetch minus a
  day) unless the copy is a week old, the SPT version changed, or Refresh is pressed; skipped if fetched
  within the hour. `ToEntries` picks each mod's newest version whose `spt_version_constraint` the SPT
  version satisfies; addons get the newest version whose `mod_version_constraint` fits the parent's chosen
  version, and addons with no fitting version are hidden.
- `ModApi`: `/mods/dependencies` (recursive tree; `RequiredMod` with resolved version and conflict flag)
  and `/mods/updates` (`UpdateInfo`), 25 pairs per request.
- `ModListScraper`: shared list pages have no API; parses the Livewire HTML with regexes.
- `ModDownloader`: download route `https://sp-mod.com/{mod|addon}/download/{id}/{slug}/{version}`
  redirects (307) to the real host (mostly GitHub). HTML responses mean a manual download (Google Drive,
  Mega...) -> `Manual` status with the URL. Writes `.part` then renames; records archives in
  `downloads.json`. Falls back to the API's newest version when the version 404s or is unknown.
  `CreateHttpClient` wraps everything in `SpModRateLimitHandler`.
- `SpModRateLimitHandler`: sp-mod.com limits are 40 req/10 s and 200/60 s per IP; requests are spaced
  350 ms and 429s honour Retry-After. Never try to evade the limits (the docs call that hostility).
- `ModPipeline`: parallel downloads, then installs one at a time in row order (addons after their mod).
- `ModInstaller`: maps archive paths by the first known anchor: `BepInEx/` and `EscapeFromTarkov_Data/`
  go to the SPT root; `SPT_Runtime/user`, `SPT/user`, `user/` go to the server folder. Other files
  (readmes, source) are skipped; nothing mappable -> Manual. Blocks path traversal. `ReadEntry` reads one
  entry into memory (for dll metadata).
- `ModRegistry`: manifests in `<SPT>\SptModDownloader.installed\<kind>-<id>.json` (`InstalledMod`: files,
  version, archive, `Incomplete` while installing, `KeptByHand`). Uninstall deletes recorded files except
  ones another manifest also lists. Updates remove files the old version had and the new one does not.
- `CacheStore`: `downloads.json` (mod key -> archive file + version; cached in memory by mtime because
  ~1000 rows query it), `list.json` (last shared list). `FindArchive` needs the exact version;
  `FindRecorded` returns whatever version is recorded.
- `CacheArchives`: archives in the cache this app did not download ("unrecorded"); version from the file
  name. Used to detect versions swapped in by hand.
- `LocalArchive`: dropped archives; name/version parsed from the file name, stable id from a hash.
- `ModStatusChecker`: per row, compares the cached archive with files on disk (size; config-like
  extensions may differ) -> Installed / Outdated / Partial / Downloaded / Pending. Rules:
  - Updates are never auto-ticked (friends playing together keep identical versions). Only Partial
    (unfinished) installs are ticked.
  - Installed newer than the row's version (e.g. an author wrote `4.1.3` instead of `~4.1.3`) counts as
    Installed, not an update.
  - Hand-swapped versions: if the list archive's dlls are not on disk but an unrecorded cache archive's
    are, the manifest is rewritten with that version and `KeptByHand`, and the row stays unticked.
  - Complete but untracked installs get a manifest ("now tracked").
  - Online lookups (headers only) are limited to installed or ticked rows, never the whole catalog.
- `ModGuidLookup`: GUIDs for list mods not in the catalog, cached in `guids.json`.

## Core: scanner and compatibility

- `DllMetadata` reads dlls as data with System.Reflection.Metadata (never loads them):
  - Client: `BepInPlugin(guid, name, version)`, `BepInDependency(guid, flags | minVersion)`,
    `BepInIncompatibility`.
  - Server (SPT 4.x): the record implementing `IModMetadata` (4.1) or deriving `AbstractModMetadata`
    (4.0). Values are parsed from its constructor IL (ldstr / ldc.i4 for `new Version(a,b,c)` / stfld to
    `<X>k__BackingField`; a `get_Version` call means the assembly version).
  - Fallback: AssemblyInformationalVersion. File versions are often stale.
- `SemVer`: npm/node-semver range matching like SPT's SemanticVersioning (`~ ^ x * hyphen || >= <`).
- `ModCompatibility`: SPT version from `SPT_Runtime\SPTarkov.Server.Core.dll` ProductVersion (core.json has
  none). `FindInstalled` lists mod dlls under `BepInEx\plugins` (including SPT's own `spt` folder) and
  `user\mods`. `Check`: server mod SPT range, hard dependencies present and in range (same side only;
  BepInEx minimum versions), incompatibilities, same GUID installed twice. `GuidVersions` maps GUIDs (and
  shortened forms, `x.y.z.server` -> `x.y.z`) to dll versions.
- `ModScanner.Scan`: each top-level plugin entry / server mod folder is identified, strongest first:
  Verified (files match a cached archive by size; the GUID owner wins when packs ship into other folders),
  hand-swapped archive, Tracked (manifest), Identified (dll GUID or name), Likely (folder name only),
  Unlisted, Unknown. Missing rows are reported only for shared-list mods (`reportMissing`). Versions are
  compared dll to dll against the same dll in the mod's recorded archive, because sp-mod.com version
  strings differ from dll versions for about 1 in 6 mods.

## sp-mod.com facts

- API docs: https://sp-mod.com/docs/index.html (base `/api/v0`; a local copy of their `openapi(1).yaml` may sit in the repo root, gitignored: do not commit it).
- `fields=` also trims included versions (drops link/constraint) and version-only fields are rejected;
  `fields[mods]=` gives SERVER_ERROR. `sort=id` is invalid; allowed: name, downloads, favourites_count,
  endorsements_count, featured, created_at, updated_at, published_at.
- Mod `guid` equals the dll's BepInPlugin GUID / server ModGuid (server parts may add `.server`).
- Version records: `spt_version_constraint` (mods) / `mod_version_constraint` (addons), `link`,
  `content_length`, `fika_compatibility` (compatible / incompatible / unknown). About 10 recent versions
  are included per mod.
- A mod's `updated_at` moves when a version is published (verified), so incremental refresh is safe.
- `/mods/updates` silently drops versions it does not know.
- Thumbnails (`files.sp-mod.com`) answer 403 to anything but the site's own pages; the user chose to drop
  thumbnails rather than send a spoofed Referer. Do not add that back without asking.

## Testing

- No test project. Core is exercised with file-based C# scripts (`dotnet run script.cs`) that start with:
  ```
  #:project <repo>\SptModDownloader.Core\SptModDownloader.Core.csproj
  #:property PublishAot=false
  #:property BuiltInComInteropSupported=true
  ```
- Never write to the user's real SPT folder or cache during tests. Status checks and scans can write
  manifests (into the SPT folder) and `downloads.json`/`guids.json` (into the cache): use a fake SPT folder
  (copy `SptModDownloader.installed`, create `BepInEx`, `SPT_Runtime\user\mods`, copy
  `SPT_Runtime\SPTarkov.Server.Core.dll`) and a scratch cache, or back up and restore those files.
  Hardlinked copies are fine for reading but never install into one: overwriting a hardlinked file changes
  the real one.
- UI tests: swap `settings.json` to the fake folders and restore it afterwards. Drive the window with UI
  Automation (SelectionItem/Invoke/Value patterns) and capture it with `PrintWindow`; do not steal focus
  (the user may be in the game). Kill a test instance instead of closing it, since closing saves settings.
- Do not kill the user's own running instance.

## Repository, releases and license

- GitHub: https://github.com/smorz985/SPTModLoader (`origin`, branch `main`). Git author for this repo
  is `Smorz <smorz987@gmail.com>` (set in the repo's local git config; history was rewritten to it).
- `README.md` is the user-facing page; keep its feature list in step with the app.
- Releases are made with the GitHub CLI (`gh`, logged in as smorz985). In PowerShell, refresh `PATH`
  first if `gh` is not found:
  `$env:Path = [Environment]::GetEnvironmentVariable("Path","Machine") + ";" + [Environment]::GetEnvironmentVariable("Path","User")`.
- Release steps:
  1. Bump `<Version>` in `SptModDownloader/SptModDownloader.csproj`, commit, publish to `publish-X.Y.Z`.
  2. `git tag -a vX.Y.Z -m "SPT Mod Installer X.Y.Z"` and push the tag.
  3. `gh release create vX.Y.Z publish-X.Y.Z\SptModInstaller.exe LICENSE THIRD-PARTY-NOTICES.md
     --title "SPT Mod Installer X.Y.Z" --notes-file <notes> --verify-tag`.
  4. Notes: what changed, the backup warning, the license line (MIT; exe bundles 7-Zip under LGPL with
     the unRAR restriction; see THIRD-PARTY-NOTICES.md) and "Not affiliated with SPT or sp-mod.com".
- Released: v1.6.2 (first public release, 2026-11-29) with the exe, LICENSE and THIRD-PARTY-NOTICES.md.
  The README's Getting started links to `releases/latest`.
- License: MIT, "Copyright (c) 2026 Smorz" (`LICENSE`). The exe bundles third-party code listed in
  `THIRD-PARTY-NOTICES.md`; update that file when a dependency is added or its version changes:
  - 7-Zip `7z.dll` 24.07 (embedded from the SevenZipExtractor package): LGPL 2.1+ with the unRAR
    restriction, some parts BSD 3-clause. Used unmodified and loaded as a separate dll; the notice must
    keep the license text link and where to get its source (7-zip.org).
  - SevenZipExtractor 1.0.19 and SharpCompress 1.0.0: MIT. (SevenZipExtractor's package states no license;
    MIT is from its GitHub project.)
  - Windows App SDK 2.7.0 / WinUI 3: Microsoft Software License Terms (redistributable), not MIT.
  - .NET runtime: MIT.

- Branch protection: ruleset "Protect main" on the default branch requires a pull request with 1
  approval and code-owner review (`.github/CODEOWNERS`: `* @smorz985`), dismisses stale approvals on new
  pushes, blocks force pushes and deletion. Repository admins (the owner) bypass it, so direct pushes to
  `main` by the owner still work; collaborators must go through pull requests.

## Working conventions

- Ask before starting new features; small fixes are fine.
- Commits: descriptive messages, ending with the `Co-Authored-By` trailer. Push to `origin main` when
  asked; never force-push without asking.
- Code style: XML doc comments explain why; user-facing text is plain English sentences.
