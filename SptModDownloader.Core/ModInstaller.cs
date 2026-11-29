using SharpCompress.Archives;
using SharpCompress.Common;

namespace SptModDownloader.Core;

/// <summary>
/// Extracts a mod archive into an SPT install. Each archive path is mapped by finding the first
/// known top-level SPT folder in it, so wrapper folders ("MyMod/BepInEx/...") are stripped:
/// <list type="bullet">
/// <item><c>BepInEx/...</c> and <c>EscapeFromTarkov_Data/...</c> go to the SPT root.</item>
/// <item><c>SPT_Runtime/user/...</c>, <c>SPT/user/...</c> and <c>user/...</c> go to the install's server folder.</item>
/// </list>
/// Files outside those folders (readmes, source code) are skipped. Archives with nothing to map
/// are left for manual install.
/// </summary>
public static class ModInstaller
{
    private static readonly string[] RootAnchors = ["BepInEx", "EscapeFromTarkov_Data"];
    private static readonly string[] ServerPrefixes = ["SPT_Runtime", "SPT"];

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

    public static InstallResult Install(string archivePath, SptInstall spt, CancellationToken ct = default)
    {
        var root = spt.Root.EndsWith(Path.DirectorySeparatorChar) ? spt.Root : spt.Root + Path.DirectorySeparatorChar;
        var skipped = new List<string>();
        var files = new List<string>();

        using var archive = ArchiveFactory.Open(archivePath);

        // Check the mapping before writing anything, so an unrecognised archive leaves the install untouched.
        var plan = archive.Entries
            .Where(e => !e.IsDirectory && e.Key is not null)
            .Select(e => (e.Key!, Target: MapPath(e.Key!, spt)))
            .ToList();
        if (plan.All(p => p.Target is null))
        {
            throw new ManualInstallException("No BepInEx or SPT user folder found in the archive; install it by hand.");
        }

        if (archive.IsSolid || archive.Type == ArchiveType.SevenZip)
        {
            // Sequential reader: random access into solid 7z archives decompresses from the start every time.
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                ct.ThrowIfCancellationRequested();
                Extract(reader.Entry, s => reader.WriteEntryTo(s));
            }
        }
        else
        {
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                Extract(entry, s => entry.WriteTo(s));
            }
        }

        return new InstallResult(files.Count, skipped, files);

        void Extract(IEntry entry, Action<Stream> write)
        {
            if (entry.IsDirectory || entry.Key is null)
            {
                return;
            }

            var relative = MapPath(entry.Key, spt);
            if (relative is null)
            {
                skipped.Add(entry.Key);
                return;
            }

            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                // Path traversal ("../") in the archive: never write outside the SPT folder.
                skipped.Add(entry.Key);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var output = File.Create(target))
            {
                write(output);
            }

            files.Add(Path.GetRelativePath(spt.Root, target));
        }
    }
}

public sealed class ManualInstallException(string message) : Exception(message);
