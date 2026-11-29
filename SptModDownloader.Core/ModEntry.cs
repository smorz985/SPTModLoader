using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SptModDownloader.Core;

/// <summary>Local: an archive the user dropped in, not from sp-mod.com.</summary>
public enum ModKind { Mod, Addon, Local }

public enum ModStatus { Pending, Downloading, Downloaded, Installing, Installed, Partial, Outdated, Manual, Failed, Cancelled }

/// <summary>
/// One mod or addon from a list. Property changes are raised on the synchronization
/// context of whoever subscribed to <see cref="PropertyChanged"/> (the UI thread for bindings),
/// so the downloader can update the entry from background threads.
/// </summary>
public sealed class ModEntry : INotifyPropertyChanged
{
    private SynchronizationContext? _context;
    private PropertyChangedEventHandler? _propertyChanged;

    private bool _isSelected;
    private ModStatus _status = ModStatus.Pending;
    private double _progress;
    private string _message = "";
    private string? _fileName;
    private string? _manualUrl;
    private string? _installedVersion;

    public required ModKind Kind { get; init; }
    public required int Id { get; init; }
    public required string Slug { get; init; }
    public required string Name { get; init; }
    public string? Version { get; set; }
    public string? SptVersion { get; init; }

    private readonly string? _pageUrl;

    public string KindLabel => Kind.ToString();

    /// <summary>The sp-mod.com page, or for a local archive the folder it is kept in.</summary>
    public string PageUrl
    {
        get => _pageUrl ?? $"https://sp-mod.com/{(Kind == ModKind.Addon ? "addon" : "mod")}/{Id}/{Slug}";
        init => _pageUrl = value;
    }

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public ModStatus Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value))
            {
                Raise(nameof(StatusLabel));
            }
        }
    }

    public string StatusLabel => Status switch
    {
        ModStatus.Downloading or ModStatus.Installing => $"{Status} {Progress:P0}",
        ModStatus.Outdated => "Update available",
        _ => Status.ToString(),
    };

    /// <summary>0..1</summary>
    public double Progress
    {
        get => _progress;
        set
        {
            if (Set(ref _progress, value))
            {
                Raise(nameof(ProgressPercent));
                Raise(nameof(StatusLabel));
            }
        }
    }

    public double ProgressPercent => Progress * 100;

    public string Message { get => _message; set => Set(ref _message, value); }

    public string? FileName { get => _fileName; set => Set(ref _fileName, value); }

    /// <summary>Version currently installed in the SPT folder (from its manifest), or null.</summary>
    public string? InstalledVersion
    {
        get => _installedVersion;
        set
        {
            if (Set(ref _installedVersion, value))
            {
                Raise(nameof(InstalledLabel));
            }
        }
    }

    public string InstalledLabel => _installedVersion is null
        ? ""
        : _installedVersion == Version ? "installed" : $"installed {_installedVersion}";

    /// <summary>Local path of the downloaded archive.</summary>
    public string? ArchivePath { get; set; }

    /// <summary>Set when the host serves a web page instead of a file; the user must download it in a browser.</summary>
    public string? ManualUrl { get => _manualUrl; set => Set(ref _manualUrl, value); }

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add
        {
            // Entries are often created off the UI thread (after an awaited HTTP call), so the
            // context is captured from the subscriber, which for x:Bind is the UI thread.
            _context ??= SynchronizationContext.Current;
            _propertyChanged += value;
        }
        remove => _propertyChanged -= value;
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    private void Raise(string? name)
    {
        var handler = _propertyChanged;
        if (handler is null)
        {
            return;
        }

        var args = new PropertyChangedEventArgs(name);
        if (_context is null || SynchronizationContext.Current == _context)
        {
            handler(this, args);
        }
        else
        {
            _context.Post(_ => handler(this, args), null);
        }
    }
}
