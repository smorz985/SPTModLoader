using System.ComponentModel;
using SptModDownloader.Core;

namespace SptModDownloader;

/// <summary>Row in the Installed tab.</summary>
public sealed class InstalledModItem(InstalledMod mod) : INotifyPropertyChanged
{
    private bool _isSelected;

    public InstalledMod Mod { get; } = mod;
    public string Name => Mod.Name;
    public string Version => Mod.Version ?? "";
    public string KindLabel => Mod.Kind == ModKind.Mod ? "Mod" : "Addon";
    public string Details => $"{Mod.Files.Count} files · installed {Mod.InstalledAt.LocalDateTime:g}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
