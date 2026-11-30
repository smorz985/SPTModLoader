using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

namespace SptModDownloader.Core;

public enum ScanSide { Client, Server, None }

/// <summary>How sure the scan is about what an item on disk is, strongest first.</summary>
public enum ScanConfidence
{
    /// <summary>File sizes match the cached archive of a list mod, so mod and version are known.</summary>
    Verified,
    /// <summary>Installed by this app (it has a record), files not compared with an archive.</summary>
    Tracked,
    /// <summary>The dll names itself (BepInPlugin / mod metadata) and that name matches a list mod.</summary>
    Identified,
    /// <summary>Only the folder or file name resembles a list mod.</summary>
    Likely,
    /// <summary>The dll names itself but no list mod matches: installed by hand, not on the list.</summary>
    Unlisted,
    Unknown,
    /// <summary>A list mod with nothing on disk.</summary>
    Missing,
}

/// <summary>One top-level item of BepInEx\plugins or user\mods, or a list mod not found on disk.</summary>
public sealed record ScannedItem(
    ScanSide Side,
    string Item,
    string? ModName,
    string? DiskVersion,
    ScanConfidence Confidence,
    string Evidence,
    ModEntry? ListEntry)
{
    /// <summary>Found by its own files inside another mod's folder, not as a folder of its own.</summary>
    public bool Embedded { get; init; }

    public string SideLabel => Side == ScanSide.None ? "" : Side.ToString();
    public string ListName => ListEntry?.Name ?? "";
    public string DisplayName => ListEntry?.Name ?? ModName ?? "?";
    public string DiskVersionLabel => DiskVersion?.Split('+')[0] ?? "";
    public string ItemLabel => Item.Length == 0 ? "(not on disk)" : Item;

    public string ConfidenceLabel => Confidence switch
    {
        ScanConfidence.Verified => "Verified",
        ScanConfidence.Tracked => "Tracked",
        ScanConfidence.Identified => "Identified",
        ScanConfidence.Likely => "Name only",
        ScanConfidence.Unlisted => "Not on list",
        ScanConfidence.Missing => "Not installed",
        _ => "Unknown",
    };
    public string ListVersion => ListEntry?.Version ?? "";

    /// <summary>Compatibility problems SPT or BepInEx would hit loading this item.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];
    public bool HasProblems => Problems.Count > 0;
    public string ProblemsLabel => string.Join(Environment.NewLine, Problems.Select(p => "⚠ " + p));

    /// <summary>Version the mod's dll on disk declares, and the one the same dll in the list's archive declares.</summary>
    public string? DiskDllVersion { get; init; }
    public string? ListDllVersion { get; init; }

    /// <summary>-1 older than the list, 1 newer, 0 same; null when the dlls could not be compared.</summary>
    public int? DllComparison => SemVer.Compare(DiskDllVersion, ListDllVersion) is { } c ? Math.Sign(c) : null;

    /// <summary>
    /// Installed version differs from the list's. Compared dll to dll when possible (both numbered by the
    /// mod's author); otherwise the version on disk against sp-mod.com's version string.
    /// </summary>
    public bool VersionDiffers => DllComparison is { } c ? c != 0
        : !VersionFromDllOnly && StringsDiffer;

    /// <summary>
    /// The disk version is only what the dll says and there is no list archive to compare it with:
    /// a different number may just be the author numbering the dll differently from the sp-mod.com page.
    /// </summary>
    private bool VersionFromDllOnly => Confidence is ScanConfidence.Identified or ScanConfidence.Likely or ScanConfidence.Unlisted;

    private bool StringsDiffer => ListEntry?.Version is { } lv && DiskVersion is { } dv &&
        !string.Equals(Normalize(lv), Normalize(dv), StringComparison.Ordinal);

    public string VersionNote => DllComparison switch
    {
        < 0 => $"older than its downloaded archive (dll {DiskDllVersion} < {ListDllVersion})",
        > 0 => $"newer than its downloaded archive (dll {DiskDllVersion} > {ListDllVersion})",
        _ when VersionDiffers => $"sp-mod.com has {ListEntry!.Version}",
        _ when StringsDiffer => VersionFromDllOnly
            ? $"sp-mod.com says {ListEntry!.Version} (the dll may be numbered differently)"
            : $"sp-mod.com has {ListEntry!.Version}",
        _ => "",
    };

    private static string Normalize(string v) => v.Trim().TrimStart('v', 'V').Split('+')[0].TrimEnd('0', '.');
}

public sealed record ScanReport(IReadOnlyList<ScannedItem> Items)
{
    /// <summary>SPT's version, read from SPTarkov.Server.Core.dll.</summary>
    public string? SptVersion { get; init; }

    public int ProblemCount => Items.Sum(i => i.Problems.Count);

    public int Count(ScanConfidence c) => Items.Count(i => i.Confidence == c);
}

/// <summary>
/// Works out what is installed in the client (BepInEx\plugins) and server (user\mods) folders,
/// including mods this app did not install. Reads only; changes nothing.
/// </summary>
public static class ModScanner
{
    // Shipped with SPT itself, not a mod.
    private static readonly HashSet<string> SptCore = new(StringComparer.OrdinalIgnoreCase) { "spt" };

    /// <param name="guids">sp-mod.com GUID per list mod (see <see cref="ModGuidLookup"/>); lets dll metadata match exactly.</param>
    public static ScanReport Scan(SptInstall spt, IReadOnlyList<ModEntry> list, string? cacheDir,
        IReadOnlyDictionary<ModEntry, string>? guids = null, CancellationToken ct = default,
        IReadOnlySet<ModEntry>? reportMissing = null)
    {
        var manifests = ModRegistry.LoadAll(spt);
        var fileOwners = new Dictionary<string, InstalledMod>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in manifests.Where(m => !m.Incomplete))
        {
            foreach (var f in m.Files)
            {
                fileOwners.TryAdd(Normalize(f), m);
            }
        }

        var archiveFiles = IndexArchives(spt, list, cacheDir, ct);
        var extras = CacheArchives.Load(cacheDir, spt, ct);
        var byGuid = (guids ?? new Dictionary<ModEntry, string>())
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .GroupBy(kv => kv.Value.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.OrdinalIgnoreCase);
        var nameKeys = list
            .SelectMany(e => new[] { e.Name, e.Slug }.Select(k => (Key: Key(k), Entry: e)))
            .Where(x => x.Key.Length >= 4)
            .ToList();

        // What SPT / BepInEx would complain about when loading.
        var sptVersion = ModCompatibility.SptVersion(spt);
        var problems = ModCompatibility.Check(ModCompatibility.FindInstalled(spt), sptVersion, g => byGuid.GetValueOrDefault(g)?.Name);

        var items = new List<ScannedItem>();
        foreach (var (side, relative) in Units(spt))
        {
            ct.ThrowIfCancellationRequested();
            var item = Identify(spt, side, relative, list, fileOwners, archiveFiles, extras, byGuid, nameKeys);
            items.Add(CompareDlls(spt, item, archiveFiles) with { Problems = problems.GetValueOrDefault(relative) ?? [] });
        }

        // List mods no folder was attributed to. Many (stickers, texture packs, Fika sync addons) put
        // their files inside another mod's folder, so look for their own files directly.
        var found = items.Where(i => i.ListEntry is not null).Select(i => i.ListEntry!).ToHashSet();
        var filesByEntry = archiveFiles
            .SelectMany(kv => kv.Value.Select(a => (Target: kv.Key, a.Entry, a.Size, a.Archive, a.Version)))
            .ToLookup(x => x.Entry);
        var tracked = manifests.Select(m => (m.Kind, m.Id)).ToHashSet();
        foreach (var entry in list.Where(e => !found.Contains(e)))
        {
            var wanted = reportMissing is null || reportMissing.Contains(entry);
            if (!wanted && !filesByEntry.Contains(entry) && !tracked.Contains((entry.Kind, entry.Id)))
            {
                continue; // A catalog mod with nothing downloaded or recorded: nothing to look for.
            }

            var embedded = FindEmbedded(spt, entry, filesByEntry[entry].Select(x => (x.Target, x.Size, x.Archive)).ToList(), manifests,
                filesByEntry[entry].Select(x => x.Version).FirstOrDefault());
            if (wanted || embedded.Confidence != ScanConfidence.Missing)
            {
                items.Add(embedded);
            }
        }

        return new ScanReport(items) { SptVersion = sptVersion };
    }

    /// <summary>
    /// Version, compared the way SPT sees it: the mod dll on disk against the same dll in the list's archive.
    /// Both are numbered by the mod's author, unlike sp-mod.com's version string.
    /// </summary>
    private static ScannedItem CompareDlls(SptInstall spt, ScannedItem item, Dictionary<string, List<ArchiveFile>> archiveFiles)
    {
        if (item.ListEntry is null || item.Item.Length == 0)
        {
            return item;
        }

        var full = Path.Combine(spt.Root, item.Item);
        var dlls = Directory.Exists(full)
            ? Directory.EnumerateFiles(full, "*.dll", SearchOption.AllDirectories)
            : File.Exists(full) ? [full] : [];
        foreach (var dll in dlls.Take(40))
        {
            var target = Normalize(Path.GetRelativePath(spt.Root, dll));
            var shipped = archiveFiles.GetValueOrDefault(target)?.FirstOrDefault(a => a.Entry == item.ListEntry);
            if (shipped is null || DllMetadata.Read(dll) is not { IsMod: true } disk)
            {
                continue;
            }

            if (new FileInfo(dll).Length == shipped.Size)
            {
                return item with { DiskDllVersion = disk.Version, ListDllVersion = disk.Version };
            }

            try
            {
                if (ModInstaller.ReadEntry(shipped.ArchivePath, shipped.EntryKey) is { } bytes &&
                    DllMetadata.Read(new MemoryStream(bytes), Path.GetFileName(dll)) is { IsMod: true } listed)
                {
                    return item with { DiskDllVersion = disk.Version, ListDllVersion = listed.Version };
                }
            }
            catch (Exception)
            {
                // Archive unreadable: fall back to comparing with sp-mod.com's version string.
            }

            return item with { DiskDllVersion = disk.Version };
        }

        return item;
    }

    private static ScannedItem FindEmbedded(SptInstall spt, ModEntry entry, List<(string Target, long Size, string Archive)> files, IReadOnlyList<InstalledMod> manifests, string? archiveVersion)
    {
        var manifest = manifests.FirstOrDefault(m => m.Kind == entry.Kind && m.Id == entry.Id && !m.Incomplete);
        if (files.Count == 0)
        {
            if (manifest is not null && manifest.Files.Count > 0 && manifest.Files.All(f => File.Exists(Path.Combine(spt.Root, f))))
            {
                return new ScannedItem(ScanSide.None, Where(manifest.Files), entry.Name, manifest.Version, ScanConfidence.Tracked,
                    $"installed by this app; all {manifest.Files.Count} recorded files present", entry);
            }

            return new ScannedItem(ScanSide.None, "", entry.Name, null, ScanConfidence.Missing,
                "Nothing on disk matches by name, and the archive is not downloaded, so its files could not be looked for", entry);
        }

        var present = files.Where(f => IsPresent(spt, f.Target, f.Size)).Select(f => f.Target).ToList();
        var side = files.Any(f => f.Target.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase)) ? ScanSide.Client : ScanSide.Server;
        if (present.Count == files.Count)
        {
            return new ScannedItem(side, Where(present), entry.Name, archiveVersion, ScanConfidence.Verified,
                $"all {files.Count} files of {files[0].Archive} present (inside another folder)", entry) { Embedded = true };
        }

        if (present.Count > 0)
        {
            return new ScannedItem(side, Where(present), entry.Name, null, ScanConfidence.Likely,
                $"only {present.Count} of {files.Count} files of {files[0].Archive} present; partly installed or another version", entry) { Embedded = true };
        }

        return new ScannedItem(ScanSide.None, "", entry.Name, null, ScanConfidence.Missing,
            $"none of the {files.Count} files of {files[0].Archive} are on disk", entry);
    }

    // Users and mods edit config files, so their size says nothing.
    private static readonly HashSet<string> EditableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".json5", ".cfg", ".ini", ".txt", ".yaml", ".yml", ".toml", ".xml",
    };

    private static bool IsPresent(SptInstall spt, string target, long size)
    {
        var info = new FileInfo(Path.Combine(spt.Root, target));
        return info.Exists && (info.Length == size || EditableExtensions.Contains(info.Extension));
    }

    /// <summary>The top-level mod folders the files are in, e.g. "BepInEx\plugins\7Bpencil.WeaponCamoAndStickers".</summary>
    private static string Where(IEnumerable<string> files) => string.Join(", ", files
        .Select(f => string.Join('\\', Normalize(f).Split('\\').Take(Normalize(f).StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase) ? 3 : 4)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(3));

    /// <summary>Top-level entries of the client plugins folder and the server mods folder.</summary>
    private static IEnumerable<(ScanSide, string)> Units(SptInstall spt)
    {
        var plugins = Path.Combine(spt.Root, "BepInEx", "plugins");
        if (Directory.Exists(plugins))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(plugins).Order(StringComparer.OrdinalIgnoreCase))
            {
                if (!SptCore.Contains(Path.GetFileName(path)) && (Directory.Exists(path) || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                {
                    yield return (ScanSide.Client, Path.GetRelativePath(spt.Root, path));
                }
            }
        }

        var mods = Path.Combine(spt.ServerDir, "user", "mods");
        if (Directory.Exists(mods))
        {
            foreach (var path in Directory.EnumerateDirectories(mods).Order(StringComparer.OrdinalIgnoreCase))
            {
                yield return (ScanSide.Server, Path.GetRelativePath(spt.Root, path));
            }
        }
    }

    /// <param name="Version">The mod version the archive is (it may be older than the catalog's).</param>
    private sealed record ArchiveFile(ModEntry Entry, long Size, string Archive, string ArchivePath, string EntryKey, string? Version);

    /// <summary>Every file in every cached archive of the list (and of local mods), by install target.</summary>
    private static Dictionary<string, List<ArchiveFile>> IndexArchives(SptInstall spt, IReadOnlyList<ModEntry> list, string? cacheDir, CancellationToken ct)
    {
        var index = new Dictionary<string, List<ArchiveFile>>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir))
        {
            return index;
        }

        foreach (var entry in list)
        {
            ct.ThrowIfCancellationRequested();
            var (archive, version) = entry.ArchivePath is { } p && File.Exists(p)
                ? (p, entry.Version)
                : CacheStore.FindRecorded(cacheDir, entry) is { } r ? (r.Path, r.Version) : (null, null);
            if (archive is null)
            {
                continue;
            }

            try
            {
                foreach (var f in ModInstaller.Plan(archive, spt).Files)
                {
                    var key = Normalize(f.Target);
                    if (!index.TryGetValue(key, out var owners))
                    {
                        index[key] = owners = [];
                    }

                    owners.Add(new ArchiveFile(entry, f.Size, Path.GetFileName(archive), archive, f.EntryKey, version));
                }
            }
            catch (Exception)
            {
                // Unreadable archive: that mod just cannot be verified.
            }
        }

        return index;
    }

    private static ScannedItem Identify(
        SptInstall spt,
        ScanSide side,
        string relative,
        IReadOnlyList<ModEntry> list,
        Dictionary<string, InstalledMod> fileOwners,
        Dictionary<string, List<ArchiveFile>> archiveFiles,
        CacheArchives extras,
        Dictionary<string, ModEntry> byGuid,
        List<(string Key, ModEntry Entry)> nameKeys)
    {
        var full = Path.Combine(spt.Root, relative);
        var files = Directory.Exists(full)
            ? Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(spt.Root, f)).ToList()
            : [relative];
        var evidence = new List<string>();

        // What the dll says about itself, and whether its GUID is a list mod's.
        var meta = ReadMetadata(spt, files, side, relative);
        var guidMatch = meta?.Guid is { } guid ? MatchGuid(byGuid, guid) : null;
        // Some folders are named after the GUID ("7Bpencil.WeaponCamoAndStickers").
        guidMatch ??= byGuid.GetValueOrDefault(UnitName(relative));

        // 1. Cached archives: which list mods' files are these, byte-for-byte by size? Packs often ship
        // files into another mod's folder; the folder belongs to the mod whose GUID its dll declares.
        var candidates = files
            .SelectMany(f => archiveFiles.TryGetValue(Normalize(f), out var owners)
                ? owners.Where(o => o.Size == SafeLength(Path.Combine(spt.Root, f))).Select(o => (File: f, o.Entry, o.Archive, o.Version))
                : [])
            .GroupBy(x => x.Entry)
            .Select(g => (Entry: g.Key, Archive: g.First().Archive, g.First().Version, Files: g.Select(x => x.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
            .OrderByDescending(g => g.Entry == guidMatch && g.Files.Any(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(g => g.Files.Count)
            .ToList();
        var bySize = candidates.FirstOrDefault();
        var inArchive = bySize.Entry is null ? 0 : files.Count(f => archiveFiles.TryGetValue(Normalize(f), out var o) && o.Any(x => x.Entry == bySize.Entry));
        var dllsMatch = bySize.Entry is not null && files
            .Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && archiveFiles.TryGetValue(Normalize(f), out var o) && o.Any(x => x.Entry == bySize.Entry))
            .All(f => bySize.Files.Contains(f, StringComparer.OrdinalIgnoreCase));
        if (bySize.Entry is not null)
        {
            evidence.Add($"{bySize.Files.Count} of {inArchive} files match {bySize.Archive} by size");
            if (candidates.Count > 1)
            {
                evidence.Add("also has files from " + string.Join(", ", candidates.Skip(1).Take(4).Select(c => c.Entry.Name)));
            }
        }

        // 2. This app's install records.
        var manifest = files
            .Select(f => fileOwners.GetValueOrDefault(Normalize(f)))
            .Where(m => m is not null)
            .GroupBy(m => m!)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();
        if (manifest is not null)
        {
            evidence.Add($"installed by this app as {manifest.Name} {manifest.Version}");
        }

        // 3. The dll's own name and version.
        if (meta is not null)
        {
            evidence.Add(meta.Value.Source);
        }

        var manifestEntry = manifest is null ? null : list.FirstOrDefault(e => e.Kind == manifest.Kind && e.Id == manifest.Id);

        if (bySize.Entry is not null && dllsMatch)
        {
            // The bytes are that archive's, so its version is the true one (dll versions are often not bumped).
            return new ScannedItem(side, relative, bySize.Entry.Name, bySize.Version,
                ScanConfidence.Verified, string.Join("; ", evidence), bySize.Entry);
        }

        // 2b. Dlls match an archive in the cache this app did not download (a version swapped in by hand).
        if (extras.FindMatch(spt, files) is { } hand)
        {
            var owner = manifestEntry ?? bySize.Entry ?? guidMatch ?? MatchName(nameKeys, meta?.Name, meta?.Guid, UnitName(relative));
            evidence.Add($"dlls match {hand.Archive.FileName} in the cache by size" +
                (hand.Archive.Version is null ? " (no version in its name)" : ""));
            if (manifest is not null && hand.Archive.Version is { } v && !string.Equals(v, manifest.Version, StringComparison.OrdinalIgnoreCase))
            {
                evidence.Add($"this app's record says {manifest.Version}; changed by hand");
            }

            return new ScannedItem(side, relative, owner?.Name ?? meta?.Name ?? UnitName(relative), hand.Archive.Version ?? meta?.Version,
                owner is null ? ScanConfidence.Unlisted : ScanConfidence.Verified, string.Join("; ", evidence), owner);
        }

        if (manifest is not null)
        {
            return new ScannedItem(side, relative, manifest.Name, manifest.Version,
                ScanConfidence.Tracked, string.Join("; ", evidence), manifestEntry);
        }

        if (bySize.Entry is not null)
        {
            // Same mod (its files are there) but the dlls differ: another version than the cached one.
            evidence.Add("dlls differ from the cached archive (other version)");
            return new ScannedItem(side, relative, bySize.Entry.Name, meta?.Version,
                ScanConfidence.Identified, string.Join("; ", evidence), bySize.Entry);
        }

        // 4. The dll's GUID is the one sp-mod.com lists for the mod (server parts often add ".server" etc).
        if (guidMatch is { } byId)
        {
            evidence.Add($"GUID is sp-mod.com's for {byId.Name}");
            return new ScannedItem(side, relative, byId.Name, meta?.Version,
                ScanConfidence.Identified, string.Join("; ", evidence), byId);
        }

        // 5. Names. A dll with a GUID cannot be a list mod whose (different) GUID is known.
        var name = UnitName(relative);
        if (meta?.Guid is not null && byGuid.Count > 0)
        {
            var known = byGuid.Values.ToHashSet();
            nameKeys = [.. nameKeys.Where(k => !known.Contains(k.Entry))];
        }

        if (meta is not null)
        {
            var byMeta = MatchName(nameKeys, meta.Value.Name, meta.Value.Guid);
            if (byMeta is not null)
            {
                return new ScannedItem(side, relative, byMeta.Name, meta.Value.Version,
                    ScanConfidence.Identified, string.Join("; ", evidence), byMeta);
            }
        }

        var byFolder = MatchName(nameKeys, name);
        if (byFolder is not null)
        {
            evidence.Add($"name '{name}' resembles list mod '{byFolder.Name}'");
            return new ScannedItem(side, relative, byFolder.Name, meta?.Version,
                ScanConfidence.Likely, string.Join("; ", evidence), byFolder);
        }

        return meta is not null
            ? new ScannedItem(side, relative, meta.Value.Name ?? name, meta.Value.Version, ScanConfidence.Unlisted, string.Join("; ", evidence), null)
            : new ScannedItem(side, relative, null, null, ScanConfidence.Unknown, "No metadata and no list mod with a similar name", null);
    }

    private static ModEntry? MatchGuid(Dictionary<string, ModEntry> byGuid, string guid)
    {
        var g = guid.Trim();
        while (true)
        {
            if (byGuid.TryGetValue(g, out var entry))
            {
                return entry;
            }

            // com.chazut.orbit.server -> com.chazut.orbit, local.heborian.client -> local.heborian; never a bare "com".
            var dot = g.LastIndexOf('.');
            if (dot < 0 || g.Count(c => c == '.') < 2)
            {
                return null;
            }

            g = g[..dot];
        }
    }

    /// <summary>Best list mod for the given names: exact normalized match first, then the longest name one contains.</summary>
    private static ModEntry? MatchName(List<(string Key, ModEntry Entry)> keys, params string?[] names)
    {
        var candidates = names.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Key(n!)).Where(k => k.Length >= 3).ToList();
        foreach (var c in candidates)
        {
            if (keys.FirstOrDefault(k => k.Key == c).Entry is { } exact)
            {
                return exact;
            }
        }

        // Longest overlap wins; on a tie prefer a list name that starts with ours, then the shortest
        // ("SAIN" picks "SAIN - Solarint's AI…" over "SAIN Personality Mixer").
        return candidates
            .SelectMany(c => keys.Where(k => c.Contains(k.Key, StringComparison.Ordinal) || (c.Length >= 4 && k.Key.Contains(c, StringComparison.Ordinal)))
                .Select(k => (k.Entry, Score: Math.Min(c.Length, k.Key.Length), Starts: k.Key.StartsWith(c, StringComparison.Ordinal), k.Key.Length)))
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Starts)
            .ThenBy(x => x.Length)
            .Select(x => x.Entry)
            .FirstOrDefault();
    }

    private static string Key(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    private static string Normalize(string path) => path.Replace('/', '\\');

    /// <summary>"ozen.Foldables" stays whole (a folder); "Foo.dll" gives "Foo".</summary>
    private static string UnitName(string relative) =>
        relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? Path.GetFileNameWithoutExtension(relative) : Path.GetFileName(relative);

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    // ---------- dll metadata ----------

    private static DllInfo? ReadMetadata(SptInstall spt, List<string> files, ScanSide side, string relative)
    {
        var unitName = UnitName(relative);
        var dlls = files
            .Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            // The dll named like its folder, then shallow ones, first.
            .OrderBy(f => string.Equals(Path.GetFileNameWithoutExtension(f), unitName, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(f => f.Count(c => c == '\\'))
            .Take(15);

        DllInfo? fallback = null;
        foreach (var dll in dlls)
        {
            var info = DllMetadata.Read(Path.Combine(spt.Root, dll));
            if (info is { Name: not null, IsMod: true })
            {
                return info;
            }

            fallback ??= info;
        }

        return fallback;
    }
}
