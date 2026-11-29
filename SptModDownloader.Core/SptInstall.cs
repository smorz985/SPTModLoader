namespace SptModDownloader.Core;

/// <summary>
/// An SPT install folder. SPT 4.x keeps the server under <c>SPT_Runtime</c> (some installs use <c>SPT</c>),
/// SPT 3.x keeps <c>user</c> at the root. The client side is always <c>BepInEx</c> at the root.
/// </summary>
public sealed record SptInstall(string Root, string ServerDir)
{
    /// <summary>Server folder relative to <see cref="Root"/>, e.g. "SPT_Runtime" or "" for SPT 3.x.</summary>
    public string ServerRelative => Path.GetRelativePath(Root, ServerDir) is "." ? "" : Path.GetRelativePath(Root, ServerDir);

    public static SptInstall? TryDetect(string? root, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            error = "SPT folder does not exist.";
            return null;
        }

        root = Path.GetFullPath(root);
        var hasClient = Directory.Exists(Path.Combine(root, "BepInEx")) ||
                        File.Exists(Path.Combine(root, "EscapeFromTarkov.exe"));

        string? server = null;
        foreach (var candidate in new[] { "SPT_Runtime", "SPT", "" })
        {
            var dir = Path.Combine(root, candidate);
            if (Directory.Exists(Path.Combine(dir, "user")))
            {
                server = dir;
                break;
            }
        }

        if (!hasClient || server is null)
        {
            error = "This does not look like an SPT folder (expected BepInEx and SPT_Runtime\\user, SPT\\user or user).";
            return null;
        }

        return new SptInstall(root, Path.GetFullPath(server));
    }
}
