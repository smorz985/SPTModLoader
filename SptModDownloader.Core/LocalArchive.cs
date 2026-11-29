using System.Text;
using System.Text.RegularExpressions;

namespace SptModDownloader.Core;

/// <summary>
/// Mod archives the user adds by hand (drag and drop or Add archives). They are copied into the
/// download cache and installed, tracked and uninstalled like list mods, under <see cref="ModKind.Local"/>.
/// The id comes from the file name without its version, so dropping "Mod-1.3.0.zip" over an installed
/// "Mod-1.2.0.zip" updates it (and removes files the new version no longer ships).
/// </summary>
public static partial class LocalArchive
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".xz", ".bz2",
    };

    [GeneratedRegex(@"^(?<name>.+?)[\s._-]+v?(?<ver>\d+(?:\.\d+)+(?:[-+][0-9A-Za-z.-]+)?)$", RegexOptions.IgnoreCase)]
    private static partial Regex NameVersion();

    public static bool IsArchive(string path) => Extensions.Contains(Path.GetExtension(path));

    /// <summary>"SAIN-4.1.0" gives ("SAIN", "4.1.0"); without a version number, ("name", null).</summary>
    public static (string Name, string? Version) ParseName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^4];
        }

        var m = NameVersion().Match(stem);
        return m.Success ? (m.Groups["name"].Value.Trim(), m.Groups["ver"].Value) : (stem.Trim(), null);
    }

    /// <summary>
    /// Copies <paramref name="sourcePath"/> into the cache (unless it is already there) and returns its list row.
    /// </summary>
    public static ModEntry Import(string sourcePath, string cacheDir)
    {
        var fileName = Path.GetFileName(sourcePath);
        var target = Path.Combine(cacheDir, fileName);
        if (!string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(cacheDir);
            var source = new FileInfo(sourcePath);
            var existing = new FileInfo(target);
            if (!existing.Exists || existing.Length != source.Length || existing.LastWriteTimeUtc != source.LastWriteTimeUtc)
            {
                var part = target + ".part";
                File.Copy(sourcePath, part, overwrite: true);
                File.Move(part, target, overwrite: true);
            }
        }

        var entry = Create(target, cacheDir);
        CacheStore.RecordArchive(cacheDir, entry, fileName);
        return entry;
    }

    /// <summary>Rows for local mods installed earlier whose archive is still in the cache.</summary>
    public static IEnumerable<ModEntry> FromManifests(IEnumerable<InstalledMod> installed, string cacheDir)
    {
        foreach (var mod in installed.Where(m => m.Kind == ModKind.Local && m.Archive is not null))
        {
            var path = Path.Combine(cacheDir, mod.Archive!);
            if (File.Exists(path))
            {
                yield return Create(path, cacheDir);
            }
        }
    }

    private static ModEntry Create(string archivePath, string cacheDir)
    {
        var (name, version) = ParseName(archivePath);
        return new ModEntry
        {
            Kind = ModKind.Local,
            Id = StableId(name),
            Slug = name.ToLowerInvariant(),
            Name = name,
            // Without a number in the name, the file size stands in so a changed archive reads as an update.
            Version = version ?? $"local-{new FileInfo(archivePath).Length}",
            PageUrl = cacheDir,
            ArchivePath = archivePath,
            FileName = Path.GetFileName(archivePath),
        };
    }

    /// <summary>FNV-1a of the lower-cased name: the same across runs and machines, unlike string.GetHashCode.</summary>
    private static int StableId(string name)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(name.ToLowerInvariant()))
        {
            hash = (hash ^ b) * 16777619u;
        }

        return (int)(hash & 0x7FFFFFFF);
    }
}
