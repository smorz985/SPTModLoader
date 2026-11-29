namespace SptModDownloader.Core;

/// <summary>
/// Compares each list entry's cached archive with the files in the SPT folder and sets its status:
/// Installed, Update available, Partial, Downloaded (not installed) or Pending (not downloaded).
/// Unfinished ones are ticked so one click on Install finishes the job. Mods whose files are all present
/// but have no record (e.g. installed by an older version that was closed early) get one written.
/// </summary>
public static class ModStatusChecker
{
    // Users and mods edit these, so a size difference does not mean the install is broken.
    private static readonly HashSet<string> EditableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonc", ".json5", ".cfg", ".ini", ".txt", ".yaml", ".yml", ".toml", ".xml",
    };

    /// <param name="online">When given, entries with no known archive are looked up on sp-mod.com (headers only, nothing downloaded).</param>
    public static async Task CheckAsync(
        IReadOnlyList<ModEntry> entries,
        string cacheDir,
        SptInstall spt,
        ModDownloader? online,
        string? sptVersion,
        CancellationToken ct)
    {
        var manifests = ModRegistry.LoadAll(spt).ToDictionary(m => (m.Kind, m.Id));

        foreach (var entry in entries)
        {
            entry.ArchivePath = CacheStore.FindArchive(cacheDir, entry) ?? FromManifest(entry, cacheDir, manifests);
        }

        var unknown = entries.Where(e => e.ArchivePath is null).ToList();
        if (online is not null && unknown.Count > 0)
        {
            await online.DownloadAllAsync(unknown, cacheDir, sptVersion, 4, ct, downloadIfMissing: false).ConfigureAwait(false);
        }

        await Task.Run(() =>
        {
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                manifests.TryGetValue((entry.Kind, entry.Id), out var manifest);
                var othersFiles = manifests.Values
                    .Where(m => m != manifest)
                    .SelectMany(m => m.Files)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                Evaluate(entry, spt, manifest, othersFiles);
            }
        }, ct).ConfigureAwait(false);
    }

    private static string? FromManifest(ModEntry entry, string cacheDir, Dictionary<(ModKind, int), InstalledMod> manifests)
    {
        if (manifests.TryGetValue((entry.Kind, entry.Id), out var m) && m.Archive is not null && m.Version == entry.Version)
        {
            var path = Path.Combine(cacheDir, m.Archive);
            if (File.Exists(path))
            {
                CacheStore.RecordArchive(cacheDir, entry, m.Archive);
                return path;
            }
        }

        return null;
    }

    private static void Evaluate(ModEntry entry, SptInstall spt, InstalledMod? manifest, HashSet<string> othersFiles)
    {
        entry.Progress = 0;
        entry.InstalledVersion = manifest is { Incomplete: false } ? manifest.Version : null;

        if (entry.ArchivePath is null)
        {
            if (entry.Status is ModStatus.Manual or ModStatus.Failed)
            {
                return; // The online lookup already explained why.
            }

            if (manifest is { Incomplete: false })
            {
                Set(entry, manifest.Version == entry.Version ? ModStatus.Installed : ModStatus.Outdated,
                    manifest.Version == entry.Version ? "Installed (archive not in cache, files not checked)" : $"Installed {manifest.Version}, list has {entry.Version}",
                    select: manifest.Version != entry.Version);
            }
            else
            {
                Set(entry, ModStatus.Pending, manifest is null ? "Not downloaded" : "Partly installed, not downloaded", select: entry.IsSelected);
            }

            return;
        }

        ModInstaller.InstallPlan plan;
        try
        {
            plan = ModInstaller.Plan(entry.ArchivePath, spt);
        }
        catch (Exception ex)
        {
            Set(entry, ModStatus.Failed, $"Cannot read archive: {ex.Message}", select: false);
            return;
        }

        if (plan.Files.Count == 0)
        {
            Set(entry, ModStatus.Manual, "Archive has no BepInEx or SPT user folder; install it by hand.", select: false);
            return;
        }

        // Files another installed mod also ships (a shared LICENSE, a parent's folder) say nothing about this one.
        var own = plan.Files.Where(f => !othersFiles.Contains(f.Target)).ToList();
        if (own.Count == 0)
        {
            own = [.. plan.Files];
        }

        var present = own.Count(f => IsPresent(spt, f));
        var total = own.Count;
        entry.Progress = (double)present / total;

        if (manifest is { Incomplete: false } && manifest.Version != entry.Version)
        {
            Set(entry, ModStatus.Outdated, $"Installed {manifest.Version}, list has {entry.Version}", select: true);
        }
        else if (present == total)
        {
            if (manifest is null or { Incomplete: true })
            {
                // Everything is on disk but untracked (or the record was never finalised): record it.
                ModRegistry.Save(spt, new InstalledMod
                {
                    Kind = entry.Kind, Id = entry.Id, Slug = entry.Slug, Name = entry.Name, Version = entry.Version,
                    PageUrl = entry.PageUrl, Archive = Path.GetFileName(entry.ArchivePath), InstalledAt = DateTimeOffset.Now,
                    Files = plan.Files.Select(f => f.Target).ToList(),
                });
                entry.InstalledVersion = entry.Version;
                Set(entry, ModStatus.Installed, $"All {total} files present; now tracked", select: false);
            }
            else
            {
                Set(entry, ModStatus.Installed, $"All {total} files present", select: false);
            }
        }
        else if (present > 0 || manifest is not null)
        {
            Set(entry, ModStatus.Partial, $"{present} of {total} files present; install to finish", select: true);
        }
        else
        {
            Set(entry, ModStatus.Downloaded, "Downloaded, not installed", select: true);
        }
    }

    private static bool IsPresent(SptInstall spt, ModInstaller.PlannedFile file)
    {
        var info = new FileInfo(Path.Combine(spt.Root, file.Target));
        return info.Exists && (info.Length == file.Size || EditableExtensions.Contains(info.Extension));
    }

    private static void Set(ModEntry entry, ModStatus status, string message, bool select)
    {
        entry.Status = status;
        entry.Message = message;
        entry.IsSelected = select;
    }
}
