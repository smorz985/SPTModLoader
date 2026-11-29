namespace SptModDownloader.Core;

/// <summary>
/// Provides 7-Zip's native 7z.dll (from the SevenZipExtractor package, embedded in this assembly)
/// as a real file, because a single-file app cannot load a native library from inside itself.
/// </summary>
internal static class NativeSevenZip
{
    private const string ResourceName = "7z.dll";
    private static readonly Lazy<string> Path_ = new(ExtractLibrary);

    public static string LibraryPath => Path_.Value;

    private static string ExtractLibrary()
    {
        using var resource = typeof(NativeSevenZip).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("Embedded 7z.dll is missing.");

        // Versioned by size, so an updated dll never collides with one an older app version extracted.
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SptModDownloader", $"7z-{resource.Length}");
        var path = Path.Combine(dir, ResourceName);
        if (File.Exists(path) && new FileInfo(path).Length == resource.Length)
        {
            return path;
        }

        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
        using (var file = File.Create(temp))
        {
            resource.CopyTo(file);
        }

        try
        {
            File.Move(temp, path, overwrite: false);
        }
        catch (IOException)
        {
            // Another instance extracted it first.
            File.Delete(temp);
        }

        return path;
    }
}
