using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SptModDownloader.Core;

/// <summary>
/// Downloads mod files. sp-mod.com download links (/{kind}/download/{id}/{slug}/{version})
/// redirect to the real host (usually GitHub). Hosts that answer with a web page instead of a
/// file (Google Drive, Mega, ...) are marked <see cref="ModStatus.Manual"/>.
/// </summary>
public sealed class ModDownloader(HttpClient http)
{
    private const string Site = "https://sp-mod.com";

    /// <param name="onRateLimited">Called (from a background thread) when sp-mod.com answers 429; gets the wait time.</param>
    public static HttpClient CreateHttpClient(Action<TimeSpan>? onRateLimited = null)
    {
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(new SpModRateLimitHandler(sockets, onRateLimited)) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0 Safari/537.36 SptModDownloader/1.0");
        return client;
    }

    public async Task DownloadAllAsync(
        IEnumerable<ModEntry> entries,
        string outputDir,
        string? sptVersion,
        int maxParallel = 4,
        CancellationToken ct = default,
        bool downloadIfMissing = true)
    {
        Directory.CreateDirectory(outputDir);
        try
        {
            await Parallel.ForEachAsync(
                entries,
                new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct },
                async (entry, token) => await DownloadAsync(entry, outputDir, sptVersion, token, downloadIfMissing).ConfigureAwait(false))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Entries that never started stay Pending; running ones mark themselves Cancelled.
        }
    }

    /// <param name="downloadIfMissing">False: only find out which cached archive belongs to the entry (headers only).</param>
    public async Task DownloadAsync(ModEntry entry, string outputDir, string? sptVersion, CancellationToken ct, bool downloadIfMissing = true)
    {
        if (entry.Kind == ModKind.Local)
        {
            // Nothing to download: the user supplied the archive.
            var ok = entry.ArchivePath is not null && File.Exists(entry.ArchivePath);
            entry.Status = ok ? ModStatus.Downloaded : ModStatus.Failed;
            entry.Progress = ok ? 1 : 0;
            entry.Message = ok ? "Local archive" : $"Archive not found: {entry.ArchivePath}";
            return;
        }

        entry.Status = ModStatus.Downloading;
        entry.Progress = 0;
        entry.Message = "";
        entry.ManualUrl = null;
        entry.ArchivePath = null;

        // Known from an earlier run: no need to ask the site again.
        if (CacheStore.FindArchive(outputDir, entry) is { } cached)
        {
            entry.ArchivePath = cached;
            entry.FileName = Path.GetFileName(cached);
            entry.Progress = 1;
            entry.Status = ModStatus.Downloaded;
            entry.Message = "Already downloaded";
            return;
        }

        try
        {
            HttpResponseMessage? response = null;
            if (entry.Version is not null)
            {
                response = await GetAsync(BuildLink(entry, entry.Version), ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound &&
                    response.RequestMessage?.RequestUri?.Host.EndsWith("sp-mod.com", StringComparison.OrdinalIgnoreCase) == true)
                {
                    // The version shown on the list is gone from the site; fall back to the newest compatible one.
                    response.Dispose();
                    response = null;
                }
            }

            if (response is null)
            {
                var (version, link) = await GetLatestVersionAsync(entry, sptVersion, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("No downloadable version found.");
                entry.Message = $"Using version {version}";
                entry.Version = version;
                response = await GetAsync(link, ct).ConfigureAwait(false);
            }

            using (response)
            {
                await SaveAsync(entry, response, outputDir, downloadIfMissing, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            entry.Status = ModStatus.Cancelled;
        }
        catch (Exception ex)
        {
            entry.Status = ModStatus.Failed;
            entry.Message = ex.Message;
        }
    }

    private static async Task SaveAsync(ModEntry entry, HttpResponseMessage response, string outputDir, bool downloadIfMissing, CancellationToken ct)
    {
        var finalUri = response.RequestMessage?.RequestUri;

        if (!response.IsSuccessStatusCode)
        {
            entry.ManualUrl = finalUri?.ToString();
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} from {finalUri?.Host}");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        if (mediaType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            entry.Status = ModStatus.Manual;
            entry.ManualUrl = finalUri?.ToString();
            entry.Message = $"{finalUri?.Host} serves a web page; download it in a browser";
            return;
        }

        var fileName = SanitizeFileName(GetFileName(response, finalUri) ?? $"{entry.Slug}-{entry.Version}.zip");
        var path = Path.Combine(outputDir, fileName);
        entry.FileName = fileName;
        entry.ArchivePath = path;

        var length = response.Content.Headers.ContentLength;
        if (File.Exists(path) && length is > 0 && new FileInfo(path).Length == length)
        {
            entry.Progress = 1;
            entry.Status = ModStatus.Downloaded;
            entry.Message = "Already downloaded";
            CacheStore.RecordArchive(outputDir, entry, fileName);
            return;
        }

        if (!downloadIfMissing)
        {
            entry.ArchivePath = null;
            entry.Progress = 0;
            entry.Status = ModStatus.Pending;
            entry.Message = "Not downloaded";
            return;
        }

        var tempPath = path + ".part";
        try
        {
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    total += read;
                    if (length is > 0)
                    {
                        // Whole percents only, so the UI gets at most ~100 updates per file.
                        entry.Progress = Math.Min(1, Math.Floor(100.0 * total / length.Value) / 100);
                    }
                }
            }

            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }

        entry.Progress = 1;
        entry.Status = ModStatus.Downloaded;
        CacheStore.RecordArchive(outputDir, entry, fileName);
    }

    private Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct) =>
        http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);

    private static string BuildLink(ModEntry entry, string version) =>
        $"{Site}/{(entry.Kind == ModKind.Mod ? "mod" : "addon")}/download/{entry.Id}/{entry.Slug}/{Uri.EscapeDataString(version)}";

    /// <summary>Asks the sp-mod.com API for the newest version, compatible with <paramref name="sptVersion"/> when given.</summary>
    private async Task<(string Version, string Link)?> GetLatestVersionAsync(ModEntry entry, string? sptVersion, CancellationToken ct)
    {
        var kind = entry.Kind == ModKind.Mod ? "mod" : "addon";
        var url = $"{Site}/api/v0/{kind}/{entry.Id}/versions?sort=-published_at&per_page=1";
        if (sptVersion is not null && entry.Kind == ModKind.Mod)
        {
            url += $"&filter%5Bspt_version%5D={Uri.EscapeDataString(sptVersion)}";
        }

        await using var stream = await http.GetStreamAsync(url, ct).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var data = doc.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0)
        {
            return null;
        }

        var first = data[0];
        return (first.GetProperty("version").GetString()!, first.GetProperty("link").GetString()!);
    }

    private static string? GetFileName(HttpResponseMessage response, Uri? finalUri)
    {
        ContentDispositionHeaderValue? cd = response.Content.Headers.ContentDisposition;
        var name = cd?.FileNameStar ?? cd?.FileName?.Trim('"');
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var segment = finalUri?.Segments.LastOrDefault()?.Trim('/');
        return string.IsNullOrWhiteSpace(segment) ? null : Uri.UnescapeDataString(segment);
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return string.IsNullOrEmpty(clean) ? "download.bin" : clean;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
