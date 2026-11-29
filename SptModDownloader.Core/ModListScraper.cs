using System.Net;
using System.Text.RegularExpressions;

namespace SptModDownloader.Core;

/// <summary>
/// Reads a public sp-mod.com list page (https://sp-mod.com/list/{id}/{slug}) and extracts
/// its mods and addons. The site has no list API, so the HTML is parsed.
/// </summary>
public static partial class ModListScraper
{
    // Title link of a list entry, e.g.
    // <a href="https://sp-mod.com/mod/902/bigbrain" wire:navigate class="truncate font-medium ..."> BigBrain </a>
    [GeneratedRegex(
        """<a\s+href="https://sp-mod\.com/(?<kind>mod|addon)/(?<id>\d+)/(?<slug>[^"/]+)"[^>]*class="truncate[^"]*font-medium[^"]*"[^>]*>(?<name>.*?)</a>""",
        RegexOptions.Singleline)]
    private static partial Regex EntryRegex();

    // Version shown right after the title: <span class="(?:shrink-0 )?text-xs text-gray-400"> 1.5.0 </span>
    [GeneratedRegex("""<span class="(?:shrink-0 )?text-xs text-gray-400">\s*(?<v>[^<\s]+)\s*</span>""")]
    private static partial Regex VersionRegex();

    // SPT badge: <span class="sr-only">SPT version&nbsp;</span>SPT 4.1.6
    [GeneratedRegex("""SPT version&nbsp;</span>\s*SPT\s+(?<v>[0-9][0-9.]*)""")]
    private static partial Regex SptRegex();

    [GeneratedRegex(@"<title>\s*(?<t>.*?)\s*</title>", RegexOptions.Singleline)]
    private static partial Regex TitleRegex();

    public static async Task<ModList> LoadAsync(HttpClient http, string listUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(listUrl.Trim(), UriKind.Absolute, out var uri) ||
            !uri.Host.EndsWith("sp-mod.com", StringComparison.OrdinalIgnoreCase) ||
            !uri.AbsolutePath.StartsWith("/list/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Expected a list URL like https://sp-mod.com/list/134107/my-list", nameof(listUrl));
        }

        var html = await http.GetStringAsync(uri, ct).ConfigureAwait(false);
        return Parse(html);
    }

    public static ModList Parse(string html)
    {
        var entries = new List<ModEntry>();
        var seen = new HashSet<(ModKind, int)>();
        var matches = EntryRegex().Matches(html);

        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var kind = m.Groups["kind"].Value == "mod" ? ModKind.Mod : ModKind.Addon;
            var id = int.Parse(m.Groups["id"].Value);
            if (!seen.Add((kind, id)))
            {
                continue;
            }

            // Only look at the HTML between this entry and the next one for its details.
            var start = m.Index + m.Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : Math.Min(html.Length, start + 4000);
            var block = html[start..end];

            var version = VersionRegex().Match(block);
            var spt = SptRegex().Match(block);

            entries.Add(new ModEntry
            {
                Kind = kind,
                Id = id,
                Slug = m.Groups["slug"].Value,
                Name = WebUtility.HtmlDecode(m.Groups["name"].Value).Trim(),
                Version = version.Success ? WebUtility.HtmlDecode(version.Groups["v"].Value) : null,
                SptVersion = spt.Success ? spt.Groups["v"].Value : null,
            });
        }

        var title = TitleRegex().Match(html);
        var name = title.Success ? WebUtility.HtmlDecode(title.Groups["t"].Value).Split(" - ")[0].Trim() : "SPT mod list";

        // The list's target SPT version: the most common one among its entries.
        var targetSpt = entries
            .Where(e => e.SptVersion is not null)
            .GroupBy(e => e.SptVersion!)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

        return new ModList(name, targetSpt, entries);
    }
}

public sealed record ModList(string Name, string? TargetSptVersion, IReadOnlyList<ModEntry> Entries);
