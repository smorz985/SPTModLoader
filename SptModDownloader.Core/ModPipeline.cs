namespace SptModDownloader.Core;

/// <summary>
/// Download then install. Downloads run in parallel; installs run one at a time in list order so
/// that files shared between mods (e.g. an addon overwriting its parent mod's config) always
/// resolve the same way.
/// </summary>
public sealed class ModPipeline(ModDownloader downloader)
{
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
            var previous = ModRegistry.Find(spt, entry.Kind, entry.Id);
            var result = await Task.Run(() => ModInstaller.Install(archive, spt, ct), ct).ConfigureAwait(false);

            var manifest = new InstalledMod
            {
                Kind = entry.Kind,
                Id = entry.Id,
                Slug = entry.Slug,
                Name = entry.Name,
                Version = entry.Version,
                PageUrl = entry.PageUrl,
                Archive = Path.GetFileName(archive),
                InstalledAt = DateTimeOffset.Now,
                Files = result.Files,
            };
            ModRegistry.Save(spt, manifest);

            // Updating: remove files the old version installed that the new one no longer ships.
            var removed = 0;
            if (previous is not null)
            {
                var stale = previous.Files.Except(result.Files, StringComparer.OrdinalIgnoreCase);
                removed = ModRegistry.DeleteFiles(spt, stale, ModRegistry.ManifestPathFor(spt, entry.Kind, entry.Id)).Deleted;
            }

            entry.InstalledVersion = entry.Version;
            entry.Status = ModStatus.Installed;
            entry.Message = $"{result.Installed} files installed" +
                (result.Skipped.Count > 0 ? $", {result.Skipped.Count} extra files ignored (readme/source)" : "") +
                (removed > 0 ? $", {removed} files from {previous!.Version} removed" : "");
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
}
