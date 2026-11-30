using System.ComponentModel;
using SptModDownloader.Core;

namespace SptModDownloader;

/// <summary>Row in the Installed tab.</summary>
public sealed class InstalledModItem(InstalledMod mod) : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _updateNote = "";

    /// <summary>From sp-mod.com's update check: the version to update to, when there is one.</summary>
    public string? UpdateVersion { get; set; }

    /// <summary>"Update to 1.5.0", "Up to date", "Update blocked: …".</summary>
    public string UpdateNote
    {
        get => _updateNote;
        set
        {
            if (_updateNote != value)
            {
                _updateNote = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UpdateNote)));
            }
        }
    }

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
