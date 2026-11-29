namespace SptModDownloader.Core;

/// <summary>
/// Archives in the cache folder that this app did not download (put there by hand, or older
/// versions). Installed files are compared with them by size, which tells which version is really
/// on disk when it was changed by hand. The version comes from the file name ("DynamicMaps-1.2.1.zip").
/// </summary>
public sealed class CacheArchives
{
    public sealed record Archive(string Path, string FileName, string? Version, IReadOnlyDictionary<string, long> Files);

    public sealed record Match(Archive Archive, int MatchedDlls);

    private readonly List<Archive> _archives = [];

    private CacheArchives()
    {
    }

    public IReadOnlyList<Archive> All => _archives;

    public static CacheArchives Load(string? cacheDir, SptInstall spt, CancellationToken ct = default)
    {
        var result = new CacheArchives();
        if (string.IsNullOrEmpty(cacheDir) || !Directory.Exists(cacheDir))
        {
            return result;
        }

        var recorded = CacheStore.RecordedFiles(cacheDir);
        foreach (var path in Directory.EnumerateFiles(cacheDir))
        {
            ct.ThrowIfCancellationRequested();
            var name = System.IO.Path.GetFileName(path);
            if (!LocalArchive.IsArchive(path) || recorded.Contains(name))
            {
                continue;
            }

            try
            {
                var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var f in ModInstaller.Plan(path, spt).Files)
                {
                    files.TryAdd(f.Target.Replace('/', '\\'), f.Size);
                }

                if (files.Count > 0)
                {
                    result._archives.Add(new Archive(path, name, LocalArchive.ParseName(name).Version, files));
                }
            }
            catch (Exception)
            {
                // Not readable as a mod archive; ignore.
            }
        }

        return result;
    }

    /// <summary>
    /// The archive whose dlls are exactly the ones on disk among <paramref name="targets"/> (paths relative
    /// to the SPT root). Dlls are what changes between versions; configs and assets often do not.
    /// </summary>
    public Match? FindMatch(SptInstall spt, IEnumerable<string> targets)
    {
        var dlls = targets
            .Select(t => t.Replace('/', '\\'))
            .Where(t => t.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(t => (Target: t, Size: Length(System.IO.Path.Combine(spt.Root, t))))
            .Where(t => t.Size >= 0)
            .ToList();
        if (dlls.Count == 0)
        {
            return null;
        }

        return _archives
            .Select(a => (Archive: a, Shipped: dlls.Where(d => a.Files.ContainsKey(d.Target)).ToList()))
            .Where(x => x.Shipped.Count > 0 && x.Shipped.All(d => x.Archive.Files[d.Target] == d.Size))
            .OrderByDescending(x => x.Shipped.Count)
            .Select(x => new Match(x.Archive, x.Shipped.Count))
            .FirstOrDefault();
    }

    private static long Length(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : -1;
        }
        catch (IOException)
        {
            return -1;
        }
    }
}
