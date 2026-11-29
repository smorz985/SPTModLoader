using System.Text.Json;
using System.Text.Json.Serialization;

namespace SptModDownloader.Core;

/// <summary>One installed mod, as recorded in <c>&lt;SPT&gt;\SptModDownloader.installed\*.json</c>.</summary>
public sealed record InstalledMod
{
    public required ModKind Kind { get; init; }
    public required int Id { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public string? Version { get; init; }
    public string? PageUrl { get; init; }
    public string? Archive { get; init; }
    public DateTimeOffset InstalledAt { get; init; }

    /// <summary>
    /// True while files are being copied. Stays true if the install was interrupted; <see cref="Files"/>
    /// then lists everything that may have been written, so the mod can still be removed.
    /// </summary>
    public bool Incomplete { get; init; }

    /// <summary>
    /// The files were changed by hand to another version (found by matching them to an archive in the
    /// cache). Status checks then report the list's newer version without ticking it for install.
    /// Installing the mod from the list clears it.
    /// </summary>
    public bool KeptByHand { get; init; }

    /// <summary>Installed files, relative to the SPT root.</summary>
    public required IReadOnlyList<string> Files { get; init; }

    [JsonIgnore]
    public string ManifestPath { get; init; } = "";
}

public sealed record UninstallResult(int Deleted, IReadOnlyList<string> KeptShared, IReadOnlyList<string> Failed);

/// <summary>
/// Tracks which files each mod installed, so mods can be removed or cleanly updated.
/// A file is only deleted when no other installed mod also lists it.
/// </summary>
public static class ModRegistry
{
    public const string FolderName = "SptModDownloader.installed";


    public static string FolderFor(SptInstall spt) => Path.Combine(spt.Root, FolderName);

    public static string ManifestPathFor(SptInstall spt, ModKind kind, int id) =>
        Path.Combine(FolderFor(spt), $"{kind.ToString().ToLowerInvariant()}-{id}.json");

    public static IReadOnlyList<InstalledMod> LoadAll(SptInstall spt)
    {
        var dir = FolderFor(spt);
        if (!Directory.Exists(dir))
        {
            return [];
        }

        MigrateLegacyManifests(spt, dir);

        var mods = new List<InstalledMod>();
        foreach (var path in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var mod = JsonSerializer.Deserialize(File.ReadAllText(path), RegistryJson.Default.InstalledMod);
                if (mod is not null)
                {
                    mods.Add(mod with { ManifestPath = path });
                }
            }
            catch (JsonException)
            {
                // A damaged manifest is skipped rather than breaking the whole list.
            }
        }

        return mods.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Converts manifests written by 1.0.0 ("mod-902-bigbrain.txt": "# Name Version", "# url",
    /// "# Installed date from archive", then one file per line) to the JSON format.
    /// </summary>
    private static void MigrateLegacyManifests(SptInstall spt, string dir)
    {
        foreach (var path in Directory.EnumerateFiles(dir, "*.txt"))
        {
            try
            {
                var parts = Path.GetFileNameWithoutExtension(path).Split('-', 3);
                if (parts.Length < 3 || !int.TryParse(parts[1], out var id))
                {
                    continue;
                }

                var kind = parts[0] == "addon" ? ModKind.Addon : ModKind.Mod;
                var lines = File.ReadAllLines(path);
                var header = lines.Where(l => l.StartsWith('#')).Select(l => l[1..].Trim()).ToList();
                var title = header.ElementAtOrDefault(0) ?? parts[2];
                var lastSpace = title.LastIndexOf(' ');
                var hasVersion = lastSpace > 0 && char.IsDigit(title[lastSpace + 1]);

                var installedLine = header.ElementAtOrDefault(2) ?? "";
                var fromIndex = installedLine.IndexOf(" from ", StringComparison.Ordinal);
                var dateText = installedLine.StartsWith("Installed ", StringComparison.Ordinal) && fromIndex > 10
                    ? installedLine[10..fromIndex]
                    : null;

                Save(spt, new InstalledMod
                {
                    Kind = kind,
                    Id = id,
                    Slug = parts[2],
                    Name = hasVersion ? title[..lastSpace] : title,
                    Version = hasVersion ? title[(lastSpace + 1)..] : null,
                    PageUrl = header.ElementAtOrDefault(1),
                    Archive = fromIndex > 0 ? installedLine[(fromIndex + 6)..] : null,
                    InstalledAt = DateTimeOffset.TryParse(dateText, out var date) ? date : File.GetLastWriteTime(path),
                    Files = lines.Where(l => l.Length > 0 && !l.StartsWith('#')).ToList(),
                });
                File.Delete(path);
            }
            catch (IOException)
            {
                // Leave it for the next attempt.
            }
        }
    }

    public static InstalledMod? Find(SptInstall spt, ModKind kind, int id) =>
        LoadAll(spt).FirstOrDefault(m => m.Kind == kind && m.Id == id);

    public static void Save(SptInstall spt, InstalledMod mod)
    {
        Directory.CreateDirectory(FolderFor(spt));
        var path = ManifestPathFor(spt, mod.Kind, mod.Id);
        File.WriteAllText(path, JsonSerializer.Serialize(mod, RegistryJson.Default.InstalledMod));
    }

    /// <summary>Deletes the mod's files (except ones other mods also installed) and its manifest.</summary>
    public static UninstallResult Uninstall(SptInstall spt, InstalledMod mod)
    {
        var result = DeleteFiles(spt, mod.Files, exceptManifest: mod.ManifestPath);
        if (result.Failed.Count == 0)
        {
            File.Delete(mod.ManifestPath);
        }

        return result;
    }

    /// <summary>
    /// Deletes <paramref name="files"/> that no installed mod other than the one in
    /// <paramref name="exceptManifest"/> lists, then removes folders left empty.
    /// </summary>
    public static UninstallResult DeleteFiles(SptInstall spt, IEnumerable<string> files, string? exceptManifest)
    {
        var shared = LoadAll(spt)
            .Where(m => !string.Equals(m.ManifestPath, exceptManifest, StringComparison.OrdinalIgnoreCase))
            .SelectMany(m => m.Files)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var root = spt.Root.EndsWith(Path.DirectorySeparatorChar) ? spt.Root : spt.Root + Path.DirectorySeparatorChar;
        var protectedDirs = ProtectedDirectories(spt);
        var deleted = 0;
        var kept = new List<string>();
        var failed = new List<string>();
        var touchedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var relative in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (shared.Contains(relative))
            {
                kept.Add(relative);
                continue;
            }

            var full = Path.GetFullPath(Path.Combine(root, relative));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                failed.Add($"{relative} (outside the SPT folder)");
                continue;
            }

            try
            {
                if (File.Exists(full))
                {
                    File.Delete(full);
                    deleted++;
                }

                touchedDirs.Add(Path.GetDirectoryName(full)!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{relative} ({ex.Message})");
            }
        }

        // Remove folders the mod leaves empty, deepest first, but never the standard SPT folders.
        foreach (var dir in touchedDirs.OrderByDescending(d => d.Length))
        {
            RemoveEmptyParents(dir, root, protectedDirs);
        }

        return new UninstallResult(deleted, kept, failed);
    }

    private static HashSet<string> ProtectedDirectories(SptInstall spt)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            spt.Root.TrimEnd(Path.DirectorySeparatorChar),
            spt.ServerDir.TrimEnd(Path.DirectorySeparatorChar),
            Path.Combine(spt.ServerDir, "user"),
        };

        foreach (var anchor in new[] { Path.Combine(spt.Root, "BepInEx"), Path.Combine(spt.ServerDir, "user") })
        {
            dirs.Add(anchor);
            // plugins, patchers, config, mods, profiles, ...
            if (Directory.Exists(anchor))
            {
                foreach (var child in Directory.EnumerateDirectories(anchor))
                {
                    dirs.Add(child);
                }
            }
        }

        dirs.Add(Path.Combine(spt.Root, "EscapeFromTarkov_Data"));
        return dirs;
    }

    private static void RemoveEmptyParents(string dir, string root, HashSet<string> protectedDirs)
    {
        var current = dir.TrimEnd(Path.DirectorySeparatorChar);
        while (current.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
               !protectedDirs.Contains(current) &&
               Directory.Exists(current) &&
               !Directory.EnumerateFileSystemEntries(current).Any())
        {
            try
            {
                Directory.Delete(current);
            }
            catch (IOException)
            {
                return;
            }

            current = Path.GetDirectoryName(current)!;
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(InstalledMod))]
internal sealed partial class RegistryJson : JsonSerializerContext;
