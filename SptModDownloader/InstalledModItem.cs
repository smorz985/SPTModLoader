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
    public string KindLabel => Mod.Kind.ToString();
    public string Details => Mod.Incomplete
        ? $"INCOMPLETE install (interrupted) · up to {Mod.Files.Count} files · started {Mod.InstalledAt.LocalDateTime:g} · reinstall or uninstall it"
        : $"{Mod.Files.Count} files · installed {Mod.InstalledAt.LocalDateTime:g}" +
          (Mod.KeptByHand ? $" · version changed by hand (files match {Mod.Archive}), left alone by updates" : "");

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
