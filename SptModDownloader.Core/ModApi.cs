using System.Text.Json;

namespace SptModDownloader.Core;

/// <summary>A mod another one requires, as resolved by sp-mod.com for an SPT version.</summary>
/// <param name="Version">Newest version that fits every requirement; null when none does for this SPT version.</param>
/// <param name="Conflict">The queried mods need versions of it that no single version satisfies.</param>
public sealed record RequiredMod(int Id, string? Guid, string Name, string Slug, string? Version, bool Conflict, string RequiredBy);

/// <summary>What sp-mod.com says about one installed mod version.</summary>
/// <param name="State">update, blocked, current or incompatible.</param>
public sealed record UpdateInfo(int ModId, string Installed, string State, string? NewVersion, string? Reason);

/// <summary>The sp-mod.com API calls that answer questions about several mods at once.</summary>
public static class ModApi
{
    private const string Site = "https://sp-mod.com/api/v0";
    private const int PairsPerRequest = 25;

    /// <summary>Everything the given mod versions need (recursively), for <paramref name="sptVersion"/>.</summary>
    public static async Task<List<RequiredMod>> DependenciesAsync(
        HttpClient http, IReadOnlyList<ModEntry> mods, string sptVersion, CancellationToken ct)
    {
        var result = new Dictionary<int, RequiredMod>();
        var names = mods.GroupBy(Pair).ToDictionary(g => g.Key, g => g.First().Name);
        foreach (var chunk in mods.Where(m => m.Kind == ModKind.Mod && m.Version is not null).Chunk(PairsPerRequest))
        {
            var url = $"{Site}/mods/dependencies?mods={Uri.EscapeDataString(string.Join(',', chunk.Select(Pair)))}&spt_version={Uri.EscapeDataString(sptVersion)}";
            using var doc = await GetAsync(http, url, ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var tree in data.EnumerateObject())
            {
                Walk(tree.Value, names.GetValueOrDefault(tree.Name) ?? tree.Name);
            }
        }

        return [.. result.Values];

        void Walk(JsonElement nodes, string requiredBy)
        {
            if (nodes.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var node in nodes.EnumerateArray())
            {
                var id = node.GetProperty("id").GetInt32();
                var version = node.TryGetProperty("latest_compatible_version", out var v) && v.ValueKind == JsonValueKind.Object
                    ? Str(v, "version")
                    : null;
                var conflict = node.TryGetProperty("conflict", out var c) && c.ValueKind == JsonValueKind.True;
                if (!result.TryGetValue(id, out var known) || (conflict && !known.Conflict))
                {
                    result[id] = new RequiredMod(id, Str(node, "guid"), Str(node, "name") ?? $"mod {id}", Str(node, "slug") ?? "", version, conflict,
                        known?.RequiredBy ?? requiredBy);
                }

                if (node.TryGetProperty("dependencies", out var deps))
                {
                    Walk(deps, Str(node, "name") ?? requiredBy);
                }
            }
        }
    }

    /// <summary>For each installed (id, version): a newer version for this SPT, blocked by a dependency, current, or not for this SPT.</summary>
    public static async Task<List<UpdateInfo>> UpdatesAsync(
        HttpClient http, IReadOnlyList<(int Id, string Version)> installed, string sptVersion, CancellationToken ct)
    {
        var result = new List<UpdateInfo>();
        foreach (var chunk in installed.Chunk(PairsPerRequest))
        {
            var pairs = string.Join(',', chunk.Select(p => $"{p.Id}:{p.Version}"));
            var url = $"{Site}/mods/updates?mods={Uri.EscapeDataString(pairs)}&spt_version={Uri.EscapeDataString(sptVersion)}";
            using var doc = await GetAsync(http, url, ct).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("data", out var data))
            {
                continue;
            }

            Read(data, "updates", "update", "recommended_version", "update_reason");
            Read(data, "blocked_updates", "blocked", "latest_version", "block_reason");
            Read(data, "up_to_date", "current", null, null);
            Read(data, "incompatible_with_spt", "incompatible", null, "reason");
        }

        return result;

        void Read(JsonElement data, string array, string state, string? newField, string? reasonField)
        {
            if (!data.TryGetProperty(array, out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in items.EnumerateArray())
            {
                // Entries are either { current_version: {...}, ... } or the version object itself.
                var current = item.TryGetProperty("current_version", out var cv) && cv.ValueKind == JsonValueKind.Object ? cv : item;
                if (!current.TryGetProperty("mod_id", out var modId) || modId.ValueKind != JsonValueKind.Number)
                {
                    continue;
                }

                var newVersion = newField is not null && item.TryGetProperty(newField, out var nv) && nv.ValueKind == JsonValueKind.Object
                    ? Str(nv, "version")
                    : null;
                result.Add(new UpdateInfo(modId.GetInt32(), Str(current, "version") ?? "", state, newVersion,
                    reasonField is null ? null : Str(item, reasonField)?.Replace('_', ' ')));
            }
        }
    }

    private static string Pair(ModEntry m) => $"{m.Id}:{m.Version}";

    private static async Task<JsonDocument> GetAsync(HttpClient http, string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
