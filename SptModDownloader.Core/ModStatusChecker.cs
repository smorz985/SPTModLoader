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

        // Only rows that matter (installed or ticked): asking for every catalog row would be ~1000 requests.
        var unknown = entries.Where(e => e.ArchivePath is null && e.Kind != ModKind.Local &&
                                         (e.IsSelected || manifests.ContainsKey((e.Kind, e.Id)))).ToList();
        if (online is not null && unknown.Count > 0)
        {
            await online.DownloadAllAsync(unknown, cacheDir, sptVersion, 4, ct, downloadIfMissing: false).ConfigureAwait(false);
        }

        await Task.Run(() =>
        {
            var extras = CacheArchives.Load(cacheDir, spt, ct);
            // Which manifests list each file, to tell a mod's own files from ones another mod also ships.
            var fileOwners = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifests.Values.SelectMany(m => m.Files.Distinct(StringComparer.OrdinalIgnoreCase)))
            {
                fileOwners[file] = fileOwners.GetValueOrDefault(file) + 1;
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                manifests.TryGetValue((entry.Kind, entry.Id), out var manifest);
                if (entry.ArchivePath is null && manifest is null)
                {
                    // Most catalog rows: never downloaded, never installed.
                    Evaluate(entry, spt, null, _ => false);
                    continue;
                }

                if (CheckChangedByHand(entry, spt, cacheDir, manifest, extras))
                {
                    continue;
                }

                var own = manifest?.Files.ToHashSet(StringComparer.OrdinalIgnoreCase);
                Evaluate(entry, spt, manifest, f => fileOwners.GetValueOrDefault(f) > (own?.Contains(f) == true ? 1 : 0));
            }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A mod this app installed whose dlls no longer match the list version's archive (or that archive is
    /// gone), but do match another archive in the cache: the user swapped versions by hand. Its record is
    /// corrected and it is not ticked, so Install does not undo the change. True when it set the status.
    /// </summary>
    private static bool CheckChangedByHand(ModEntry entry, SptInstall spt, string cacheDir, InstalledMod? manifest, CacheArchives extras)
    {
        if (manifest is not { Incomplete: false })
        {
            return false;
        }

        if (entry.ArchivePath is not null && ListArchiveDllsOnDisk(entry.ArchivePath, spt))
        {
            return false; // On disk is exactly what the list's archive ships.
        }

        var match = extras.FindMatch(spt, manifest.Files);
        var onDisk = match?.Archive.Version;
        if (match is null || onDisk is null)
        {
            if (manifest.KeptByHand && !SameVersion(manifest.Version, entry.Version))
            {
                Kept(entry, manifest.Version, "earlier");
                return true;
            }

            return false;
        }

        if (SameVersion(onDisk, entry.Version))
        {
            // The list's version, just from an archive this app did not download: adopt the archive.
            entry.ArchivePath ??= match.Archive.Path;
            CacheStore.RecordArchive(cacheDir, entry, match.Archive.FileName);
            if (manifest.KeptByHand)
            {
                ModRegistry.Save(spt, manifest with { KeptByHand = false, Archive = match.Archive.FileName });
            }

            return false;
        }

        if (!SameVersion(onDisk, manifest.Version) || !manifest.KeptByHand || manifest.Archive != match.Archive.FileName)
        {
            ModRegistry.Save(spt, manifest with
            {
                Version = onDisk,
                Archive = match.Archive.FileName,
                KeptByHand = true,
                Files = [.. manifest.Files.Union(match.Archive.Files.Keys.Where(f => File.Exists(Path.Combine(spt.Root, f))), StringComparer.OrdinalIgnoreCase)],
            });
        }

        Kept(entry, onDisk, match.Archive.FileName);
        return true;
    }

    private static void Kept(ModEntry entry, string? onDisk, string source)
    {
        entry.Progress = 1;
        entry.InstalledVersion = onDisk;
        Set(entry, ModStatus.Outdated,
            $"{onDisk} on disk, changed by hand (files match {source}); left alone. Tick it to update to {entry.Version}.",
            select: false);
    }

    /// <summary>Every dll the list's archive ships is on disk with the same size.</summary>
    private static bool ListArchiveDllsOnDisk(string archivePath, SptInstall spt)
    {
        try
        {
            var dlls = ModInstaller.Plan(archivePath, spt).Files.Where(f => f.Target.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).ToList();
            return dlls.Count > 0 && dlls.All(f => new FileInfo(Path.Combine(spt.Root, f.Target)) is { Exists: true } fi && fi.Length == f.Size);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool SameVersion(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(a.Trim().TrimStart('v', 'V'), b.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);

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

    /// <param name="othersFile">Whether another installed mod's record lists the file.</param>
    private static void Evaluate(ModEntry entry, SptInstall spt, InstalledMod? manifest, Func<string, bool> othersFile)
    {
        entry.Progress = 0;
        entry.InstalledVersion = manifest is { Incomplete: false } ? manifest.Version : null;

        if (entry.ArchivePath is null)
        {
            if (entry.Status is ModStatus.Manual or ModStatus.Failed)
            {
                return; // The online lookup already explained why.
            }

            if (manifest is { Incomplete: false } && InstalledIsNewer(manifest, entry))
            {
                Set(entry, ModStatus.Installed, NewerMessage(manifest, entry), select: entry.IsSelected);
            }
            else if (manifest is { Incomplete: false })
            {
                Set(entry, manifest.Version == entry.Version ? ModStatus.Installed : ModStatus.Outdated,
                    manifest.Version == entry.Version ? "Installed (archive not in cache, files not checked)" : $"Installed {manifest.Version}, {entry.Version} available",
                    select: entry.IsSelected);
            }
            else
            {
                Set(entry, ModStatus.Pending, manifest is null ? "" : "Partly installed, not downloaded", select: entry.IsSelected);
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
        var own = plan.Files.Where(f => !othersFile(f.Target)).ToList();
        if (own.Count == 0)
        {
            own = [.. plan.Files];
        }

        var present = own.Count(f => IsPresent(spt, f));
        var total = own.Count;
        entry.Progress = (double)present / total;

        if (manifest is { Incomplete: false } && InstalledIsNewer(manifest, entry))
        {
            Set(entry, ModStatus.Installed, NewerMessage(manifest, entry), select: entry.IsSelected);
        }
        else if (manifest is { Incomplete: false } && manifest.Version != entry.Version)
        {
            // Not ticked: updating is the user's call (friends playing together keep the same versions).
            Set(entry, ModStatus.Outdated, $"Installed {manifest.Version}, {entry.Version} available", select: entry.IsSelected);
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
            Set(entry, ModStatus.Downloaded, "Downloaded, not installed", select: entry.IsSelected);
        }
    }

    /// <summary>
    /// Installed version is newer than the row's: e.g. the author marked it for one exact SPT version by
    /// mistake ("4.1.3" instead of "~4.1.3"), so an older one is the newest that strictly fits. Not an update.
    /// </summary>
    private static bool InstalledIsNewer(InstalledMod manifest, ModEntry entry) => SemVer.Compare(manifest.Version, entry.Version) > 0;

    private static string NewerMessage(InstalledMod manifest, ModEntry entry) =>
        $"Installed {manifest.Version}, newer than {entry.Version}, the newest marked for this SPT version";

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
