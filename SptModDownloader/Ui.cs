using Microsoft.UI.Xaml;

namespace SptModDownloader;

/// <summary>Small x:Bind functions for the row templates.</summary>
public static class Ui
{
    public static Visibility VisibleIf(string? text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Addons sit indented under their mod.</summary>
    public static Thickness Indent(bool addon) => new(addon ? 28 : 0, 0, 0, 0);
}
