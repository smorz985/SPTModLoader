using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SptModDownloader.Core;

public sealed record CatalogVersion(
    string Version,
    string? Constraint,
    string? Link,
    long? Size,
    string? Fika,
    DateTimeOffset? Published);

public sealed record CatalogMod(
    int Id,
    string? Guid,
    string Name,
    string Slug,
    string? Teaser,
    string? Thumbnail,
    long Downloads,
    bool Fika,
    string? Category,
    DateTimeOffset? Updated,
    List<CatalogVersion> Versions);

/// <param name="ModId">The mod the addon extends; its versions' constraints are against that mod's version.</param>
public sealed record CatalogAddon(
    int Id,
    int? ModId,
    string Name,
    string Slug,
    string? Teaser,
    string? Thumbnail,
    long Downloads,
    DateTimeOffset? Updated,
    List<CatalogVersion> Versions);

public sealed record Catalog(string SptVersion, DateTimeOffset FetchedAt, List<CatalogMod> Mods, List<CatalogAddon> Addons);

/// <summary>
/// Every sp-mod.com mod compatible with one SPT version, plus all addons, from the public API
/// (50 per request; about 20 requests and 2 MB compressed for the whole catalog). Kept in
/// <c>catalog.json</c> in the cache folder. A refresh only asks for mods changed since the last one;
/// a full fetch happens when the SPT version changed, the copy is a week old, or it is asked for.
/// </summary>
public static class ModCatalog
{
    private const string Site = "https://sp-mod.com/api/v0";
    private const string FileName = "catalog.json";
    private static readonly TimeSpan FullRefreshAge = TimeSpan.FromDays(7);

    public static Catalog? Load(string? cacheDir, string sptVersion)
    {
        try
        {
            var path = cacheDir is null ? null : Path.Combine(cacheDir, FileName);
            if (path is null || !File.Exists(path))
            {
                return null;
            }

            var catalog = JsonSerializer.Deserialize(File.ReadAllText(path), CatalogJson.Default.Catalog);
            return catalog?.SptVersion == sptVersion ? catalog : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    /// <param name="progress">Text for the status line ("Fetching mods 3/19…").</param>
    public static async Task<Catalog> FetchAsync(
        HttpClient http, string sptVersion, Catalog? previous, bool full, string? cacheDir, IProgress<string>? progress, CancellationToken ct)
    {
        var spt = Uri.EscapeDataString(sptVersion);
        var started = DateTimeOffset.UtcNow;
        var incremental = !full && previous is not null && previous.SptVersion == sptVersion &&
                          started - previous.FetchedAt < FullRefreshAge;

        var modsUrl = $"{Site}/mods?filter%5Bspt_version%5D={spt}&include=versions,category&sort=created_at&per_page=50";
        if (incremental)
        {
            // A day of overlap: updated_between takes dates, and clocks differ.
            var from = previous!.FetchedAt.UtcDateTime.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var to = started.UtcDateTime.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            modsUrl += $"&filter%5Bupdated_between%5D={from},{to}";
        }

        var mods = new List<CatalogMod>();
        await foreach (var item in PagesAsync(http, modsUrl, "mods", progress, ct).ConfigureAwait(false))
        {
            mods.Add(ParseMod(item));
        }

        // Addons are few (about 4 requests), so they are always fetched in full.
        var addons = new List<CatalogAddon>();
        await foreach (var item in PagesAsync(http, $"{Site}/addons?include=versions&sort=created_at&per_page=50", "addons", progress, ct).ConfigureAwait(false))
        {
            addons.Add(ParseAddon(item));
        }

        if (incremental)
        {
            var changed = mods.ToDictionary(m => m.Id);
            mods = [.. previous!.Mods.Where(m => !changed.ContainsKey(m.Id)), .. changed.Values];
        }

        var catalog = new Catalog(sptVersion, started, mods, addons);
        Save(cacheDir, catalog);
        return catalog;
    }

    /// <summary>
    /// Rows for the catalog: each mod at its newest version for <paramref name="sptVersion"/>, each addon
    /// (whose mod is in the catalog) at its newest version that fits that mod version, right after its mod.
    /// </summary>
    public static List<ModEntry> ToEntries(Catalog catalog, string sptVersion)
    {
        var result = new List<ModEntry>();
        var addonsByMod = catalog.Addons.Where(a => a.ModId is not null).ToLookup(a => a.ModId!.Value);
        foreach (var mod in catalog.Mods)
        {
            var version = Newest(mod.Versions, v => v.Constraint is null or "" ? null : SemVer.Satisfies(sptVersion, v.Constraint));
            var entry = new ModEntry
            {
                Kind = ModKind.Mod,
                Id = mod.Id,
                Slug = mod.Slug,
                Name = mod.Name,
                // Null: none of the recent versions fits; the downloader asks the API for one at download time.
                Version = version?.Version,
                SptVersion = version?.Constraint,
                Guid = mod.Guid,
                Teaser = mod.Teaser,
                Thumbnail = mod.Thumbnail,
                Downloads = mod.Downloads,
                Category = mod.Category,
                FikaCompatible = version?.Fika is { } f ? f == "compatible" : mod.Fika,
                Updated = mod.Updated,
                SizeBytes = version?.Size,
            };
            result.Add(entry);

            foreach (var addon in addonsByMod[mod.Id])
            {
                var addonVersion = Newest(addon.Versions, v => v.Constraint is null or "" || entry.Version is null ? null : SemVer.Satisfies(entry.Version, v.Constraint));
                if (addonVersion is null)
                {
                    continue; // Every version is for another version of its mod.
                }

                result.Add(new ModEntry
                {
                    Kind = ModKind.Addon,
                    Id = addon.Id,
                    Slug = addon.Slug,
                    Name = addon.Name,
                    Version = addonVersion?.Version,
                    SptVersion = entry.SptVersion,
                    Teaser = addon.Teaser,
                    Thumbnail = addon.Thumbnail,
                    Downloads = addon.Downloads,
                    Category = entry.Category,
                    FikaCompatible = entry.FikaCompatible,
                    Updated = addon.Updated,
                    SizeBytes = addonVersion?.Size,
                    Parent = entry,
                });
            }
        }

        return result;
    }

    /// <summary>The newest version that fits (fits returns false to reject, null when it cannot tell), else the newest one that is not rejected.</summary>
    private static CatalogVersion? Newest(List<CatalogVersion> versions, Func<CatalogVersion, bool?> fits)
    {
        var ordered = versions
            .OrderByDescending(v => SemVer.Parse(v.Version) ?? default)
            .ThenByDescending(v => v.Published)
            .ToList();
        return ordered.FirstOrDefault(v => fits(v) == true) ?? ordered.FirstOrDefault(v => fits(v) is null);
    }

    private static async IAsyncEnumerable<JsonElement> PagesAsync(
        HttpClient http, string url, string what, IProgress<string>? progress,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var page = 1; ; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}&page={page}");
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new HttpRequestException($"sp-mod.com API answered {(int)response.StatusCode}: {body[..Math.Min(body.Length, 300)]}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;
            foreach (var item in root.GetProperty("data").EnumerateArray())
            {
                yield return item.Clone();
            }

            var last = root.TryGetProperty("meta", out var meta) && meta.TryGetProperty("last_page", out var lp) && lp.ValueKind == JsonValueKind.Number
                ? lp.GetInt32()
                : page;
            progress?.Report($"Fetching {what} from sp-mod.com: page {page} of {last}…");
            if (page >= last)
            {
                yield break;
            }
        }
    }

    private static CatalogMod ParseMod(JsonElement m) => new(
        m.GetProperty("id").GetInt32(),
        Str(m, "guid"),
        Str(m, "name") ?? "",
        Str(m, "slug") ?? "",
        Str(m, "teaser"),
        Str(m, "thumbnail"),
        Long(m, "downloads"),
        m.TryGetProperty("fika_compatibility", out var f) && f.ValueKind == JsonValueKind.True,
        m.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.Object ? Str(c, "title") : null,
        Date(m, "updated_at"),
        Versions(m, "spt_version_constraint"));

    private static CatalogAddon ParseAddon(JsonElement a) => new(
        a.GetProperty("id").GetInt32(),
        a.TryGetProperty("mod_id", out var id) && id.ValueKind == JsonValueKind.Number ? id.GetInt32() : null,
        Str(a, "name") ?? "",
        Str(a, "slug") ?? "",
        Str(a, "teaser"),
        Str(a, "thumbnail"),
        Long(a, "downloads"),
        Date(a, "updated_at"),
        Versions(a, "mod_version_constraint"));

    private static List<CatalogVersion> Versions(JsonElement item, string constraintField) =>
        item.TryGetProperty("versions", out var vs) && vs.ValueKind == JsonValueKind.Array
            ? [.. vs.EnumerateArray()
                .Where(v => Str(v, "version") is not null)
                .Select(v => new CatalogVersion(
                    Str(v, "version")!,
                    Str(v, constraintField),
                    Str(v, "link"),
                    v.TryGetProperty("content_length", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt64() : null,
                    Str(v, "fika_compatibility"),
                    Date(v, "published_at")))]
            : [];

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()?.Trim() is { Length: > 0 } s ? s : null;

    private static long Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static DateTimeOffset? Date(JsonElement e, string name) =>
        Str(e, name) is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    private static void Save(string? cacheDir, Catalog catalog)
    {
        if (string.IsNullOrEmpty(cacheDir))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(cacheDir);
            var path = Path.Combine(cacheDir, FileName);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(catalog, CatalogJson.Default.Catalog));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

[JsonSerializable(typeof(Catalog))]
internal sealed partial class CatalogJson : JsonSerializerContext;
