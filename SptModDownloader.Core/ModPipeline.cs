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
        entry.Progress = 0;
        try
        {
            var archive = entry.ArchivePath!;
            var plan = await Task.Run(() => ModInstaller.Plan(archive, spt), ct).ConfigureAwait(false);
            if (plan.Files.Count == 0)
            {
                throw new ManualInstallException("No BepInEx or SPT user folder found in the archive; install it by hand.");
            }

            var previous = ModRegistry.Find(spt, entry.Kind, entry.Id);
            var planned = plan.Files.Select(f => f.Target).ToList();

            InstalledMod Manifest(IReadOnlyList<string> files, bool incomplete) => new()
            {
                Kind = entry.Kind,
                Id = entry.Id,
                Slug = entry.Slug,
                Name = entry.Name,
                Version = entry.Version,
                PageUrl = entry.PageUrl,
                Archive = Path.GetFileName(archive),
                InstalledAt = DateTimeOffset.Now,
                Files = files,
                Incomplete = incomplete,
            };

            // Record what is about to be written before writing it, so an interrupted install
            // (app closed, crash) can still be uninstalled or repaired. Includes the old version's
            // files so an interrupted update can be fully removed too.
            ModRegistry.Save(spt, Manifest(
                [.. planned.Union(previous?.Files ?? [], StringComparer.OrdinalIgnoreCase)], incomplete: true));

            var total = plan.Files.Count;
            var lastPercent = -1;
            var progress = new InlineProgress(done =>
            {
                // Called on the extraction thread; ModEntry marshals the change to the UI.
                var percent = done * 100 / total;
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    entry.Progress = percent / 100.0;
                    entry.Message = $"Installing {done}/{total} files";
                }
            });
            var result = await Task.Run(() => ModInstaller.Install(archive, spt, plan, progress, ct), ct).ConfigureAwait(false);

            ModRegistry.Save(spt, Manifest(result.Files, incomplete: false));

            // Updating: remove files the old version installed that the new one no longer ships.
            var removed = 0;
            if (previous is not null)
            {
                var stale = previous.Files.Except(result.Files, StringComparer.OrdinalIgnoreCase);
                removed = ModRegistry.DeleteFiles(spt, stale, ModRegistry.ManifestPathFor(spt, entry.Kind, entry.Id)).Deleted;
            }

            entry.InstalledVersion = entry.Version;
            entry.Progress = 1;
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
            entry.Message = "Install interrupted; files may be partly copied. Install again to finish it.";
        }
        catch (Exception ex)
        {
            entry.Status = ModStatus.Failed;
            entry.Message = $"Install failed: {ex.Message}";
        }
    }

    private sealed class InlineProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }
}
