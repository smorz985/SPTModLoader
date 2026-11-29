using SevenZipExtractor;
using SharpCompress.Archives;

namespace SptModDownloader.Core;

/// <summary>
/// Extracts a mod archive into an SPT install. Each archive path is mapped by finding the first
/// known top-level SPT folder in it, so wrapper folders ("MyMod/BepInEx/...") are stripped:
/// <list type="bullet">
/// <item><c>BepInEx/...</c> and <c>EscapeFromTarkov_Data/...</c> go to the SPT root.</item>
/// <item><c>SPT_Runtime/user/...</c>, <c>SPT/user/...</c> and <c>user/...</c> go to the install's server folder.</item>
/// </list>
/// Files outside those folders (readmes, source code) are skipped. Archives with nothing to map
/// are left for manual install. Extraction uses 7-Zip's native library; the managed SharpCompress
/// reader is only a fallback for archives 7z.dll cannot open.
/// </summary>
public static class ModInstaller
{
    private static readonly string[] RootAnchors = ["BepInEx", "EscapeFromTarkov_Data"];
    private static readonly string[] ServerPrefixes = ["SPT_Runtime", "SPT"];

    /// <param name="EntryKey">Path inside the archive.</param>
    /// <param name="Target">Destination relative to the SPT root.</param>
    public sealed record PlannedFile(string EntryKey, string Target, long Size);

    public sealed record InstallPlan(IReadOnlyList<PlannedFile> Files, IReadOnlyList<string> Skipped);

    public sealed record InstallResult(int Installed, IReadOnlyList<string> Skipped, IReadOnlyList<string> Files);

    /// <summary>Maps an archive entry path to a path relative to the SPT root, or null when it is not part of the mod.</summary>
    public static string? MapPath(string entryPath, SptInstall spt)
    {
        var parts = entryPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length - 1; i++)
        {
            var part = parts[i];

            if (RootAnchors.Any(a => a.Equals(part, StringComparison.OrdinalIgnoreCase)))
            {
                // Normalise the casing of the anchor ("BepinEx" -> "BepInEx"); Windows does not care, but logs read better.
                var anchor = RootAnchors.First(a => a.Equals(part, StringComparison.OrdinalIgnoreCase));
                return Path.Combine([anchor, .. parts[(i + 1)..]]);
            }

            var isServerPrefix = ServerPrefixes.Any(p => p.Equals(part, StringComparison.OrdinalIgnoreCase)) &&
                                 i + 1 < parts.Length - 1 &&
                                 parts[i + 1].Equals("user", StringComparison.OrdinalIgnoreCase);
            if (isServerPrefix || part.Equals("user", StringComparison.OrdinalIgnoreCase))
            {
                var userIndex = isServerPrefix ? i + 1 : i;
                return Path.Combine([spt.ServerRelative, "user", .. parts[(userIndex + 1)..]]);
            }
        }

        return null;
    }

    /// <summary>One file of the archive, in memory (for reading a dll's metadata). Null when absent or too big.</summary>
    public static byte[]? ReadEntry(string archivePath, string entryKey, long maxBytes = 64 * 1024 * 1024)
    {
        try
        {
            using var archive = new ArchiveFile(archivePath, NativeSevenZip.LibraryPath);
            var entry = archive.Entries.FirstOrDefault(e => !e.IsFolder && e.FileName == entryKey);
            if (entry is null || (long)entry.Size > maxBytes)
            {
                return null;
            }

            using var memory = new MemoryStream((int)entry.Size);
            entry.Extract(memory);
            return memory.ToArray();
        }
        catch (SevenZipException)
        {
            using var archive = ArchiveFactory.Open(archivePath);
            var entry = archive.Entries.FirstOrDefault(e => !e.IsDirectory && e.Key == entryKey);
            if (entry is null || entry.Size > maxBytes)
            {
                return null;
            }

            using var memory = new MemoryStream();
            using (var stream = entry.OpenEntryStream())
            {
                stream.CopyTo(memory);
            }

            return memory.ToArray();
        }
    }

    /// <summary>Reads the archive's file list (headers only, fast) and works out where each file goes.</summary>
    public static InstallPlan Plan(string archivePath, SptInstall spt)
    {
        IEnumerable<(string Key, long Size)> entries;
        try
        {
            using var archive = new ArchiveFile(archivePath, NativeSevenZip.LibraryPath);
            entries = archive.Entries.Where(e => !e.IsFolder).Select(e => (e.FileName, (long)e.Size)).ToList();
        }
        catch (SevenZipException)
        {
            using var archive = ArchiveFactory.Open(archivePath);
            entries = archive.Entries.Where(e => !e.IsDirectory && e.Key is not null).Select(e => (e.Key!, e.Size)).ToList();
        }

        var root = RootWithSeparator(spt);
        var files = new List<PlannedFile>();
        var skipped = new List<string>();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, size) in entries)
        {
            var target = MapPath(key, spt);
            if (target is null ||
                !Path.GetFullPath(Path.Combine(root, target)).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                // Not part of the mod, or a path traversal ("../") that would escape the SPT folder.
                skipped.Add(key);
                continue;
            }

            if (targets.Add(target))
            {
                files.Add(new PlannedFile(key, target, size));
            }
        }

        return new InstallPlan(files, skipped);
    }

    /// <summary>Extracts the files in <paramref name="plan"/>; reports the number of files written so far.</summary>
    public static InstallResult Install(string archivePath, SptInstall spt, InstallPlan plan, IProgress<int>? progress, CancellationToken ct)
    {
        if (plan.Files.Count == 0)
        {
            throw new ManualInstallException("No BepInEx or SPT user folder found in the archive; install it by hand.");
        }

        var root = RootWithSeparator(spt);
        var byKey = plan.Files
            .GroupBy(f => Normalise(f.EntryKey), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var done = 0;

        string? TargetFor(string key)
        {
            if (ct.IsCancellationRequested || !byKey.TryGetValue(Normalise(key), out var file))
            {
                return null;
            }

            var full = Path.Combine(root, file.Target);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            progress?.Report(++done);
            return full;
        }

        try
        {
            using var archive = new ArchiveFile(archivePath, NativeSevenZip.LibraryPath);
            // Single pass over the archive; returning null skips an entry. Cancellation is a flag rather than
            // an exception, because throwing through the native callback is not safe.
            archive.Extract(e => e.IsFolder ? null : TargetFor(e.FileName));
        }
        catch (SevenZipException)
        {
            done = 0;
            ExtractManaged(archivePath, TargetFor);
        }

        ct.ThrowIfCancellationRequested();
        return new InstallResult(plan.Files.Count, plan.Skipped, plan.Files.Select(f => f.Target).ToList());
    }

    private static void ExtractManaged(string archivePath, Func<string, string?> targetFor)
    {
        using var archive = ArchiveFactory.Open(archivePath);
        if (archive.IsSolid || archive.Type == SharpCompress.Common.ArchiveType.SevenZip)
        {
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                if (!reader.Entry.IsDirectory && reader.Entry.Key is { } key && targetFor(key) is { } target)
                {
                    using var output = File.Create(target);
                    reader.WriteEntryTo(output);
                }
            }
        }
        else
        {
            foreach (var entry in archive.Entries)
            {
                if (!entry.IsDirectory && entry.Key is { } key && targetFor(key) is { } target)
                {
                    using var output = File.Create(target);
                    entry.WriteTo(output);
                }
            }
        }
    }

    private static string Normalise(string key) => key.Replace('\\', '/').TrimStart('/');

    private static string RootWithSeparator(SptInstall spt) =>
        spt.Root.EndsWith(Path.DirectorySeparatorChar) ? spt.Root : spt.Root + Path.DirectorySeparatorChar;
}

public sealed class ManualInstallException(string message) : Exception(message);
