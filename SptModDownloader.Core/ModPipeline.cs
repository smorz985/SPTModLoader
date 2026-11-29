namespace SptModDownloader.Core;

/// <summary>
/// Download then install. Downloads run in parallel; installs run one at a time in list order so
/// that files shared between mods (e.g. an addon overwriting its parent mod's config) always
/// resolve the same way.
/// </summary>
public sealed class ModPipeline(ModDownloader downloader)
{
    /// <summary>Folder inside the SPT root holding one file list per installed mod.</summary>
    public const string ManifestFolder = "SptModDownloader.installed";

    public async Task RunAsync(
        IReadOnlyList<ModEntry> entries,
        string cacheDir,
        SptInstall spt,
        string? sptVersion,
        int maxParallel,
        CancellationToken ct)
    {
        await downloader.DownloadAllAsync(entries, cacheDir, sptVersion, maxParallel, ct).ConfigureAwait(false);

        foreach (var entry in entries)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (entry.Status != ModStatus.Downloaded || entry.ArchivePath is null)
            {
                continue;
            }

            await InstallAsync(entry, spt, ct).ConfigureAwait(false);
        }
    }

    public static async Task InstallAsync(ModEntry entry, SptInstall spt, CancellationToken ct)
    {
        entry.Status = ModStatus.Installing;
        try
        {
            var archive = entry.ArchivePath!;
            var result = await Task.Run(() => ModInstaller.Install(archive, spt, ct), ct).ConfigureAwait(false);
            await WriteManifestAsync(entry, spt, result, ct).ConfigureAwait(false);

            entry.Status = ModStatus.Installed;
            entry.Message = result.Skipped.Count == 0
                ? $"{result.Installed} files installed"
                : $"{result.Installed} files installed, {result.Skipped.Count} extra files ignored (readme/source)";
        }
        catch (ManualInstallException ex)
        {
            entry.Status = ModStatus.Manual;
            entry.Message = $"{ex.Message} Archive: {entry.ArchivePath}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            entry.Status = ModStatus.Cancelled;
            entry.Message = "Install interrupted; files may be partly copied. Run install again.";
        }
        catch (Exception ex)
        {
            entry.Status = ModStatus.Failed;
            entry.Message = $"Install failed: {ex.Message}";
        }
    }

    private static Task WriteManifestAsync(ModEntry entry, SptInstall spt, ModInstaller.InstallResult result, CancellationToken ct)
    {
        var dir = Path.Combine(spt.Root, ManifestFolder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{entry.KindLabel.ToLowerInvariant()}-{entry.Id}-{entry.Slug}.txt");
        string[] lines =
        [
            $"# {entry.Name} {entry.Version}",
            $"# {entry.PageUrl}",
            $"# Installed {DateTimeOffset.Now:O} from {Path.GetFileName(entry.ArchivePath)}",
            .. result.Files,
        ];
        return File.WriteAllLinesAsync(path, lines, ct);
    }
}
