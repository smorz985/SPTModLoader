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

    /// <summary>Disk version known and different from the list's.</summary>
    public bool VersionDiffers => ListEntry?.Version is { } lv && DiskVersion is { } dv &&
        !string.Equals(Normalize(lv), Normalize(dv), StringComparison.Ordinal);

    public string VersionNote => VersionDiffers ? $"list has {ListEntry!.Version}" : "";

    private static string Normalize(string v) => v.Trim().TrimStart('v', 'V').Split('+')[0].TrimEnd('0', '.');
}

public sealed record ScanReport(IReadOnlyList<ScannedItem> Items)
{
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
        IReadOnlyDictionary<ModEntry, string>? guids = null, CancellationToken ct = default)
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

        var items = new List<ScannedItem>();
        foreach (var (side, relative) in Units(spt))
        {
            ct.ThrowIfCancellationRequested();
            items.Add(Identify(spt, side, relative, list, fileOwners, archiveFiles, extras, byGuid, nameKeys));
        }

        // List mods no folder was attributed to. Many (stickers, texture packs, Fika sync addons) put
        // their files inside another mod's folder, so look for their own files directly.
        var found = items.Where(i => i.ListEntry is not null).Select(i => i.ListEntry!).ToHashSet();
        var filesByEntry = archiveFiles
            .SelectMany(kv => kv.Value.Select(a => (Target: kv.Key, a.Entry, a.Size, a.Archive)))
            .ToLookup(x => x.Entry);
        foreach (var entry in list.Where(e => !found.Contains(e)))
        {
            items.Add(FindEmbedded(spt, entry, filesByEntry[entry].Select(x => (x.Target, x.Size, x.Archive)).ToList(), manifests));
        }

        return new ScanReport(items);
    }

    private static ScannedItem FindEmbedded(SptInstall spt, ModEntry entry, List<(string Target, long Size, string Archive)> files, IReadOnlyList<InstalledMod> manifests)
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
            return new ScannedItem(side, Where(present), entry.Name, entry.Version, ScanConfidence.Verified,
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

    private sealed record ArchiveFile(ModEntry Entry, long Size, string Archive);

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
            var archive = entry.ArchivePath is { } p && File.Exists(p) ? p : CacheStore.FindArchive(cacheDir, entry);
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

                    owners.Add(new ArchiveFile(entry, f.Size, Path.GetFileName(archive)));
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
                ? owners.Where(o => o.Size == SafeLength(Path.Combine(spt.Root, f))).Select(o => (File: f, o.Entry, o.Archive))
                : [])
            .GroupBy(x => x.Entry)
            .Select(g => (Entry: g.Key, Archive: g.First().Archive, Files: g.Select(x => x.File).Distinct(StringComparer.OrdinalIgnoreCase).ToList()))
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
            return new ScannedItem(side, relative, bySize.Entry.Name, bySize.Entry.Version,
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

    public readonly record struct DllInfo(string? Guid, string? Name, string? Version, string Source);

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
            var info = ReadDll(Path.Combine(spt.Root, dll), side);
            if (info is { Name: not null } && !info.Value.Source.StartsWith("file version", StringComparison.Ordinal))
            {
                return info;
            }

            fallback ??= info;
        }

        return fallback;
    }

    /// <summary>
    /// Client: the [BepInPlugin(guid, name, version)] attribute. Server (SPT 4): the record deriving from
    /// AbstractModMetadata, whose Name/Version/ModGuid are string constants in its constructor or getters.
    /// Falls back to the file version. The dll is read as data, never loaded.
    /// </summary>
    public static DllInfo? ReadDll(string path, ScanSide side = ScanSide.Client)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                return null;
            }

            var md = pe.GetMetadataReader();
            var plugin = ReadBepInPlugin(md);
            if (plugin is not null)
            {
                return plugin;
            }

            var server = ReadServerMetadata(md, pe);
            if (server is not null)
            {
                return server;
            }

            var fv = FileVersionInfo.GetVersionInfo(path);
            var version = fv.ProductVersion ?? fv.FileVersion;
            var name = string.IsNullOrWhiteSpace(fv.ProductName) ? md.GetString(md.GetAssemblyDefinition().Name) : fv.ProductName;
            return new DllInfo(null, name, version, $"file version of {Path.GetFileName(path)}: {name} {version}");
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or InvalidOperationException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static DllInfo? ReadBepInPlugin(MetadataReader md)
    {
        foreach (var handle in md.CustomAttributes)
        {
            var attr = md.GetCustomAttribute(handle);
            if (attr.Constructor.Kind != HandleKind.MemberReference)
            {
                continue;
            }

            var ctor = md.GetMemberReference((MemberReferenceHandle)attr.Constructor);
            if (ctor.Parent.Kind != HandleKind.TypeReference ||
                md.GetString(md.GetTypeReference((TypeReferenceHandle)ctor.Parent).Name) != "BepInPlugin")
            {
                continue;
            }

            var blob = md.GetBlobReader(attr.Value);
            if (blob.ReadUInt16() != 1)
            {
                continue;
            }

            var guid = blob.ReadSerializedString();
            var name = blob.ReadSerializedString();
            var version = blob.ReadSerializedString();
            return new DllInfo(guid, name, version, $"BepInPlugin {guid} \"{name}\" {version}");
        }

        return null;
    }

    private static DllInfo? ReadServerMetadata(MetadataReader md, PEReader pe)
    {
        foreach (var typeHandle in md.TypeDefinitions)
        {
            var type = md.GetTypeDefinition(typeHandle);
            if (!IsModMetadata(md, type))
            {
                continue;
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = md.GetMethodDefinition(methodHandle);
                var methodName = md.GetString(method.Name);
                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                var il = pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes();
                if (il is null)
                {
                    continue;
                }

                if (methodName == ".ctor")
                {
                    // Init-style properties: ldstr "x" [newobj Version(string)] stfld <Name>k__BackingField
                    foreach (var (field, value) in StringStores(md, il))
                    {
                        values.TryAdd(field, value);
                    }
                }
                else if (methodName.StartsWith("get_", StringComparison.Ordinal) && LastString(md, il) is { } value)
                {
                    // Expression-bodied overrides: get_Name => "x"
                    values.TryAdd(methodName[4..], value);
                }
            }

            values.TryGetValue("Name", out var name);
            values.TryGetValue("Version", out var version);
            values.TryGetValue("ModGuid", out var guid);
            values.TryGetValue("Author", out var author);
            if (name is null && version is null && guid is null)
            {
                return null;
            }

            return new DllInfo(guid, name, version,
                $"server metadata {guid} \"{name}\" {version}" + (author is null ? "" : $" by {author}"));
        }

        return null;
    }

    /// <summary>SPT 4.0 mods derive from AbstractModMetadata; SPT 4.1 mods implement IModMetadata.</summary>
    private static bool IsModMetadata(MetadataReader md, TypeDefinition type)
    {
        if (type.BaseType.Kind == HandleKind.TypeReference &&
            md.GetString(md.GetTypeReference((TypeReferenceHandle)type.BaseType).Name) == "AbstractModMetadata")
        {
            return true;
        }

        foreach (var handle in type.GetInterfaceImplementations())
        {
            var iface = md.GetInterfaceImplementation(handle).Interface;
            if (iface.Kind == HandleKind.TypeReference && md.GetString(md.GetTypeReference((TypeReferenceHandle)iface).Name) == "IModMetadata")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Pairs of (property, last string loaded) for each store to an auto-property backing field.</summary>
    private static IEnumerable<(string Field, string Value)> StringStores(MetadataReader md, byte[] il)
    {
        string? last = null;
        foreach (var (op, token) in Instructions(il))
        {
            if (op == 0x72)
            {
                last = md.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF));
            }
            else if (op == 0x7D && last is not null)
            {
                var handle = MetadataTokens.EntityHandle(token);
                var fieldName = handle.Kind switch
                {
                    HandleKind.FieldDefinition => md.GetString(md.GetFieldDefinition((FieldDefinitionHandle)handle).Name),
                    HandleKind.MemberReference => md.GetString(md.GetMemberReference((MemberReferenceHandle)handle).Name),
                    _ => null,
                };
                if (fieldName is not null && fieldName.StartsWith('<') && fieldName.IndexOf('>') is > 1 and var end)
                {
                    yield return (fieldName[1..end], last);
                }

                last = null;
            }
        }
    }

    private static string? LastString(MetadataReader md, byte[] il)
    {
        string? last = null;
        foreach (var (op, token) in Instructions(il))
        {
            if (op == 0x72)
            {
                last = md.GetUserString(MetadataTokens.UserStringHandle(token & 0xFFFFFF));
            }
        }

        return last;
    }

    /// <summary>Walks IL, yielding one-byte opcodes with their 4-byte token operand (0 when none).</summary>
    private static IEnumerable<(int Op, int Token)> Instructions(byte[] il)
    {
        var i = 0;
        while (i < il.Length)
        {
            int op = il[i++];
            if (op == 0xFE)
            {
                if (i >= il.Length)
                {
                    yield break;
                }

                i += TwoByteOperandSize(il[i++]);
                continue;
            }

            var size = OperandSize(op);
            if (op == 0x45 && i + 4 <= il.Length)
            {
                size = 4 + 4 * BitConverter.ToInt32(il, i); // switch
            }

            var token = size == 4 && i + 4 <= il.Length ? BitConverter.ToInt32(il, i) : 0;
            yield return (op, token);
            i += size;
        }
    }

    private static int OperandSize(int op) => op switch
    {
        >= 0x0E and <= 0x13 => 1,  // ldarg.s .. stloc.s
        0x1F => 1,                 // ldc.i4.s
        0x20 or 0x22 => 4,         // ldc.i4, ldc.r4
        0x21 or 0x23 => 8,         // ldc.i8, ldc.r8
        0x27 or 0x28 or 0x29 => 4, // jmp, call, calli
        >= 0x2B and <= 0x37 => 1,  // short branches
        >= 0x38 and <= 0x44 => 4,  // branches
        0x6F or (>= 0x70 and <= 0x75) => 4, // callvirt, cpobj, ldobj, ldstr, newobj, castclass, isinst
        0x79 or (>= 0x7B and <= 0x81) => 4, // unbox, ld/st fields, stobj
        0x8C or 0x8D or 0x8F => 4, // box, newarr, ldelema
        0xA3 or 0xA4 or 0xA5 => 4, // ldelem, stelem, unbox.any
        0xC2 or 0xC6 or 0xD0 => 4, // refanyval, mkrefany, ldtoken
        0xDD => 4,                 // leave
        0xDE => 1,                 // leave.s
        _ => 0,
    };

    private static int TwoByteOperandSize(int op) => op switch
    {
        0x06 or 0x07 or 0x15 or 0x16 or 0x1C => 4, // ldftn, ldvirtftn, initobj, constrained., sizeof
        >= 0x09 and <= 0x0E => 2,                  // ldarg .. stloc
        0x12 or 0x19 => 1,                         // unaligned., no.
        _ => 0,
    };
}
