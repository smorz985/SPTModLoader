using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SptModDownloader.Core;
using Windows.Storage.Pickers;

namespace SptModDownloader;

public sealed partial class MainWindow : Window
{
    private readonly HttpClient _http;
    private readonly ModPipeline _pipeline;
    private readonly AppSettings _settings = AppSettings.Load();

    private readonly List<ModEntry> _all = [];
    private readonly ObservableCollection<ModEntry> _visible = [];
    private ModList? _list;
    private SptInstall? _spt;
    private CancellationTokenSource? _cts;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1250, 900));
        ModsView.ItemsSource = _visible;

        _http = ModDownloader.CreateHttpClient(wait => DispatcherQueue.TryEnqueue(() =>
            StatusText.Text = $"sp-mod.com rate limit hit; pausing {wait.TotalSeconds:0}s before continuing…"));
        _pipeline = new ModPipeline(new ModDownloader(_http));

        SptBox.Text = _settings.SptFolder ?? "";
        ListUrlBox.Text = _settings.ListUrl ?? ListUrlBox.Text;
        CacheBox.Text = _settings.CacheFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SPT Mods");

        Closed += (_, _) => SaveSettings();
    }

    // ---------- SPT folder ----------

    private void OnSptChanged(object sender, TextChangedEventArgs e)
    {
        _spt = SptInstall.TryDetect(SptBox.Text.Trim(), out var error);
        SptInfo.Text = _spt is null
            ? (string.IsNullOrWhiteSpace(SptBox.Text) ? "Choose your SPT folder." : error)
            : $"SPT found. Client mods go to BepInEx\\plugins, server mods to {Path.Combine(_spt.ServerRelative, "user", "mods")}.";
        UpdateButtons();
    }

    private async void OnBrowseSptClick(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync(PickerLocationId.ComputerFolder) is { } path)
        {
            SptBox.Text = path;
        }
    }

    private void OnOpenSptClick(object sender, RoutedEventArgs e)
    {
        if (_spt is not null)
        {
            Open(_spt.Root);
        }
    }

    private async void OnBrowseCacheClick(object sender, RoutedEventArgs e)
    {
        if (await PickFolderAsync(PickerLocationId.Downloads) is { } path)
        {
            CacheBox.Text = path;
        }
    }

    // ---------- List + selection ----------

    private async void OnLoadClick(object sender, RoutedEventArgs e)
    {
        LoadButton.IsEnabled = false;
        StatusText.Text = "Loading list…";
        try
        {
            _list = await ModListScraper.LoadAsync(_http, ListUrlBox.Text);

            foreach (var old in _all)
            {
                old.PropertyChanged -= OnEntryChanged;
            }

            _all.Clear();
            _all.AddRange(_list.Entries);
            foreach (var entry in _all)
            {
                entry.PropertyChanged += OnEntryChanged;
            }

            ApplyFilter();
            UpdateSelectedText();

            var mods = _all.Count(x => x.Kind == ModKind.Mod);
            StatusText.Text = $"{_list.Name}: {mods} mods, {_all.Count - mods} addons, target SPT {_list.TargetSptVersion ?? "unknown"}. " +
                              "Tick the ones you want, then Download & install.";
            SaveSettings();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not load list: {ex.Message}";
        }
        finally
        {
            LoadButton.IsEnabled = true;
            UpdateButtons();
        }
    }

    private void OnEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModEntry.IsSelected))
        {
            UpdateSelectedText();
            UpdateButtons();
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        var text = SearchBox.Text.Trim();
        _visible.Clear();
        foreach (var entry in _all.Where(x => text.Length == 0 || x.Name.Contains(text, StringComparison.OrdinalIgnoreCase)))
        {
            _visible.Add(entry);
        }
    }

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var entry in _visible)
        {
            entry.IsSelected = true;
        }
    }

    private void OnSelectNoneClick(object sender, RoutedEventArgs e)
    {
        foreach (var entry in _visible)
        {
            entry.IsSelected = false;
        }
    }

    private void UpdateSelectedText() =>
        SelectedText.Text = _all.Count == 0 ? "" : $"{_all.Count(x => x.IsSelected)} of {_all.Count} selected";

    // ---------- Download + install ----------

    private void OnInstallClick(object sender, RoutedEventArgs e) =>
        _ = RunAsync(_all.Where(x => x.IsSelected).ToList(), confirm: true);

    private void OnRetryClick(object sender, RoutedEventArgs e) =>
        _ = RunAsync(_all.Where(x => x.IsSelected && x.Status is ModStatus.Failed or ModStatus.Cancelled).ToList(), confirm: false);

    private async Task RunAsync(List<ModEntry> targets, bool confirm)
    {
        if (_spt is null)
        {
            StatusText.Text = "Choose a valid SPT folder first.";
            SptBox.Focus(FocusState.Programmatic);
            return;
        }

        if (targets.Count == 0)
        {
            StatusText.Text = "Nothing selected.";
            return;
        }

        var cache = CacheBox.Text.Trim();
        if (string.IsNullOrEmpty(cache))
        {
            StatusText.Text = "Choose a download cache folder first.";
            return;
        }

        if (confirm && !await ConfirmAsync(targets.Count))
        {
            return;
        }

        SaveSettings();
        foreach (var entry in targets)
        {
            entry.Status = ModStatus.Pending;
            entry.Progress = 0;
            entry.Message = "";
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        StatusText.Text = $"Downloading {targets.Count} mods, then installing into {_spt.Root}…";
        try
        {
            var parallel = double.IsNaN(ParallelBox.Value) ? 4 : (int)ParallelBox.Value;
            await _pipeline.RunAsync(targets, cache, _spt, _list?.TargetSptVersion, parallel, _cts.Token);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Stopped: {ex.Message}";
            return;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
        }

        // Entry changes are posted to the UI thread; let them land before counting.
        await Task.Yield();
        var counts = string.Join(", ", targets.GroupBy(x => x.Status).Select(g => $"{g.Key}: {g.Count()}"));
        var manual = targets.Any(x => x.Status == ModStatus.Manual)
            ? " Manual items need a browser download or a hand install; see their row."
            : "";
        StatusText.Text = $"{counts}.{manual} File lists are in {Path.Combine(_spt.Root, ModPipeline.ManifestFolder)}.";
        UpdateButtons();
    }

    private async Task<bool> ConfirmAsync(int count)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Install {count} mods?",
            Content = $"Mods will be downloaded and extracted into:\n{_spt!.Root}\n\n" +
                      "Files with the same name are overwritten. Close the SPT server, launcher and game first, " +
                      "and back up your SPT folder if you have not already.",
            PrimaryButtonText = "Install",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SetBusy(bool busy)
    {
        LoadButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        SptBox.IsEnabled = !busy;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var idle = _cts is null;
        var ready = idle && _spt is not null && _all.Any(x => x.IsSelected);
        InstallButton.IsEnabled = ready;
        RetryButton.IsEnabled = ready && _all.Any(x => x.Status is ModStatus.Failed or ModStatus.Cancelled);
    }

    // ---------- Helpers ----------

    private void OnOpenEntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ModEntry entry })
        {
            Open(entry.ManualUrl ?? entry.PageUrl);
        }
    }

    private async Task<string?> PickFolderAsync(PickerLocationId start)
    {
        var picker = new FolderPicker { SuggestedStartLocation = start };
        picker.FileTypeFilter.Add("*");
        // Unpackaged WinUI apps must bind the picker to the window handle.
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    private void SaveSettings()
    {
        _settings.SptFolder = SptBox.Text.Trim();
        _settings.ListUrl = ListUrlBox.Text.Trim();
        _settings.CacheFolder = CacheBox.Text.Trim();
        _settings.Save();
    }

    private static void Open(string target) =>
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
}
