using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace SptModDownloader;

/// <summary>Small x:Bind functions for the row templates.</summary>
public static class Ui
{
    private static readonly Dictionary<string, BitmapImage> Thumbnails = [];

    /// <summary>A mod's thumbnail, decoded small (the originals are full-size screenshots). Downloads go through the system HTTP cache.</summary>
    public static ImageSource? Thumbnail(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!Thumbnails.TryGetValue(url, out var image))
        {
            Thumbnails[url] = image = new BitmapImage { DecodePixelWidth = 112, DecodePixelType = DecodePixelType.Physical, UriSource = uri };
        }

        return image;
    }

    public static Visibility VisibleIf(string? text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Addons get a smaller thumbnail, so they read as part of the mod above.</summary>
    public static double ThumbSize(bool addon) => addon ? 36 : 56;

    /// <summary>Addons sit indented under their mod.</summary>
    public static Thickness Indent(bool addon) => new(addon ? 28 : 0, 0, 0, 0);
}
