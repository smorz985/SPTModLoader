using System.Text.Json;

namespace SptModDownloader.Core;

/// <summary>
/// The GUID sp-mod.com records for each list mod. It is the same string a mod's dll declares
/// (BepInPlugin / server ModGuid), so it identifies installed mods exactly. Kept in
/// <c>guids.json</c> in the cache folder; only mods not yet known are fetched (50 per request).
/// </summary>
public static class ModGuidLookup
{
    private const string FileName = "guids.json";

    /// <param name="http">Null: use only what is cached.</param>
    public static async Task<Dictionary<ModEntry, string>> GetAsync(
        HttpClient? http, IReadOnlyList<ModEntry> list, string? cacheDir, CancellationToken ct)
    {
        var known = Load(cacheDir);
        var missing = list.Where(e => e.Kind == ModKind.Mod && !known.ContainsKey(CacheStore.Key(e.Kind, e.Id))).ToList();
        if (http is not null && missing.Count > 0)
        {
            try
            {
                foreach (var chunk in missing.Chunk(50))
                {
                    var ids = string.Join(',', chunk.Select(e => e.Id));
                    var url = $"https://sp-mod.com/api/v0/mods?filter%5Bid%5D={ids}&fields=id,guid&per_page=50";
                    await using var stream = await http.GetStreamAsync(url, ct).ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    foreach (var mod in doc.RootElement.GetProperty("data").EnumerateArray())
                    {
                        var guid = mod.TryGetProperty("guid", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
                        known[CacheStore.Key(ModKind.Mod, mod.GetProperty("id").GetInt32())] = guid ?? "";
                    }

                    // Mods the API did not return: remember that, so they are not asked for every scan.
                    foreach (var e in chunk)
                    {
                        known.TryAdd(CacheStore.Key(e.Kind, e.Id), "");
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or IOException)
            {
                // Offline or API trouble: scan with what is known.
            }

            Save(cacheDir, known);
        }

        var result = new Dictionary<ModEntry, string>();
        foreach (var e in list)
        {
            if (known.TryGetValue(CacheStore.Key(e.Kind, e.Id), out var guid) && guid.Length > 0)
            {
                result[e] = guid;
            }
        }

        return result;
    }

    private static Dictionary<string, string> Load(string? cacheDir)
    {
        try
        {
            var path = cacheDir is null ? null : Path.Combine(cacheDir, FileName);
            return path is not null && File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), CacheJson.Default.DictionaryStringString) ?? []
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return [];
        }
    }

    private static void Save(string? cacheDir, Dictionary<string, string> known)
    {
        if (string.IsNullOrEmpty(cacheDir))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(Path.Combine(cacheDir, FileName), JsonSerializer.Serialize(known, CacheJson.Default.DictionaryStringString));
        }
        catch (IOException)
        {
        }
    }
}
