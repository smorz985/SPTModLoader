using System.Text.Json;
using System.Text.Json.Serialization;

namespace SptModDownloader.Core;

/// <summary>
/// Files kept in the download cache folder so the app works offline after the first run:
/// <c>downloads.json</c> maps each mod version to its archive file, <c>list.json</c> is the last loaded list.
/// </summary>
public static class CacheStore
{
    private const string IndexFile = "downloads.json";
    private const string ListFile = "list.json";
    private static readonly Lock Sync = new();

    public static string Key(ModKind kind, int id) => $"{kind.ToString().ToLowerInvariant()}-{id}";

    /// <summary>Archive in the cache for this exact version, or null.</summary>
    public static string? FindArchive(string cacheDir, ModEntry entry)
    {
        lock (Sync)
        {
            var index = LoadIndex(cacheDir);
            if (index.TryGetValue(Key(entry.Kind, entry.Id), out var item) && item.Version == entry.Version)
            {
                var path = Path.Combine(cacheDir, item.File);
                return File.Exists(path) ? path : null;
            }

            return null;
        }
    }

    /// <summary>The archive downloads.json records for this mod, whatever its version (the catalog may have moved on).</summary>
    public static (string Path, string? Version)? FindRecorded(string cacheDir, ModEntry entry)
    {
        lock (Sync)
        {
            if (LoadIndex(cacheDir).TryGetValue(Key(entry.Kind, entry.Id), out var item))
            {
                var path = Path.Combine(cacheDir, item.File);
                return File.Exists(path) ? (path, item.Version) : null;
            }

            return null;
        }
    }

    /// <summary>File names (relative to the cache) that downloads.json maps to a mod.</summary>
    public static HashSet<string> RecordedFiles(string cacheDir)
    {
        lock (Sync)
        {
            return LoadIndex(cacheDir).Values.Select(v => v.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void RecordArchive(string cacheDir, ModEntry entry, string fileName)
    {
        lock (Sync)
        {
            var index = LoadIndex(cacheDir);
            index[Key(entry.Kind, entry.Id)] = new CachedArchive(fileName, entry.Version);
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(Path.Combine(cacheDir, IndexFile), JsonSerializer.Serialize(index, CacheJson.Default.DictionaryStringCachedArchive));
        }
    }

    public static void SaveList(string cacheDir, string url, ModList list)
    {
        var saved = new SavedList(url, list.Name, list.TargetSptVersion,
            list.Entries.Select(e => new SavedEntry(e.Kind, e.Id, e.Slug, e.Name, e.Version, e.SptVersion)).ToList());
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, ListFile), JsonSerializer.Serialize(saved, CacheJson.Default.SavedList));
    }

    /// <summary>The list saved by the last Load, when it was loaded from <paramref name="url"/>.</summary>
    public static ModList? LoadList(string cacheDir, string url)
    {
        try
        {
            var path = Path.Combine(cacheDir, ListFile);
            if (!File.Exists(path))
            {
                return null;
            }

            var saved = JsonSerializer.Deserialize(File.ReadAllText(path), CacheJson.Default.SavedList);
            if (saved is null || !string.Equals(saved.Url.TrimEnd('/'), url.Trim().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var entries = saved.Entries.Select(e => new ModEntry
            {
                Kind = e.Kind, Id = e.Id, Slug = e.Slug, Name = e.Name, Version = e.Version, SptVersion = e.SptVersion,
            }).ToList();
            return new ModList(saved.Name, saved.TargetSptVersion, entries);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    // The catalog has ~1000 rows, each asking for its archive: read downloads.json once per change.
    private static (string Path, DateTime Written, Dictionary<string, CachedArchive> Index)? _loaded;

    private static Dictionary<string, CachedArchive> LoadIndex(string cacheDir)
    {
        try
        {
            var path = Path.Combine(cacheDir, IndexFile);
            if (!File.Exists(path))
            {
                return [];
            }

            var written = File.GetLastWriteTimeUtc(path);
            if (_loaded is { } l && l.Path == path && l.Written == written)
            {
                return new Dictionary<string, CachedArchive>(l.Index);
            }

            var index = JsonSerializer.Deserialize(File.ReadAllText(path), CacheJson.Default.DictionaryStringCachedArchive) ?? [];
            _loaded = (path, written, index);
            return new Dictionary<string, CachedArchive>(index);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }
}

public sealed record CachedArchive(string File, string? Version);

public sealed record SavedEntry(ModKind Kind, int Id, string Slug, string Name, string? Version, string? SptVersion);

public sealed record SavedList(string Url, string Name, string? TargetSptVersion, List<SavedEntry> Entries);

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Dictionary<string, CachedArchive>))]
[JsonSerializable(typeof(SavedList))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class CacheJson : JsonSerializerContext;
