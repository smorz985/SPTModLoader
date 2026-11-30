using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SptModDownloader.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace SptModDownloader;

public sealed partial class MainWindow : Window
{
    private const string AllCategories = "All categories";

    private readonly HttpClient _http;
    private readonly ModDownloader _downloader;
    private readonly ModPipeline _pipeline;
    private readonly AppSettings _settings = AppSettings.Load();

    /// <summary>Every row: the catalog for this SPT version, shared-list mods not in it, local archives.</summary>
    private readonly List<ModEntry> _all = [];
    private List<ModEntry> _visible = [];
    private readonly List<InstalledModItem> _installed = [];
    private readonly ObservableCollection<InstalledModItem> _installedShown = [];

    private Catalog? _catalog;
    private bool _catalogBusy;
    private bool _rebuildPending;
    private ModList? _list;
    private readonly List<ModEntry> _listEntries = [];
    private Dictionary<string, string>? _diskGuids;
    private bool _suppressFilter;
    private HashSet<ModEntry> _catalogRows = [];

    private SptInstall? _spt;
    private string? _sptVersion;
    private CancellationTokenSource? _cts;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1300, 950));
        InstalledView.ItemsSource = _installedShown;

        _http = ModDownloader.CreateHttpClient(wait => DispatcherQueue.TryEnqueue(() =>
            StatusText.Text = $"sp-mod.com rate limit hit; pausing {wait.TotalSeconds:0}s before continuing…"));
        _downloader = new ModDownloader(_http);
        _pipeline = new ModPipeline(_downloader);

        ListUrlBox.Text = _settings.ListUrl ?? "";
        CacheBox.Text = _settings.CacheFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SPT Mods");
        if (CacheDir() is { } cache && ListUrlBox.Text.Length > 0)
        {
            _list = CacheStore.LoadList(cache, ListUrlBox.Text);
        }

        // TextChanged is not raised for this first assignment, so apply it here; that loads the catalog.
        SptBox.Text = _settings.SptFolder ?? "";
        ApplySptFolder();

        Closed += (_, _) => SaveSettings();
    }

    private string? CacheDir() => CacheBox.Text.Trim() is { Length: > 0 } c ? c : null;

    // ---------- SPT folder ----------

    private void OnSptChanged(object sender, TextChangedEventArgs e) => ApplySptFolder();

    private void ApplySptFolder()
    {
        _spt = SptInstall.TryDetect(SptBox.Text.Trim(), out var error);
        var version = _spt is null ? null : ModCompatibility.SptVersion(_spt);
        SptInfo.Text = _spt is null
            ? (string.IsNullOrWhiteSpace(SptBox.Text) ? "Choose your SPT folder." : error)
            : $"SPT {version ?? "(version unknown)"} found. Client mods go to BepInEx\\plugins, server mods to {Path.Combine(_spt.ServerRelative, "user", "mods")}.";
        RefreshInstalled();
        UpdateButtons();

        if (version != _sptVersion || _catalog is null)
        {
            _sptVersion = version;
            _ = LoadCatalogAsync(online: true, full: false);
        }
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

    // ---------- Catalog ----------

    private async void OnRefreshCatalogClick(object sender, RoutedEventArgs e) => await LoadCatalogAsync(online: true, full: true);

    /// <summary>
    /// Shows the saved catalog for this SPT version straight away, then (online) brings it up to date:
    /// only mods changed since the last fetch, unless <paramref name="full"/>. Skipped when fetched within the hour.
    /// </summary>
    private async Task LoadCatalogAsync(bool online, bool full)
    {
        var version = _sptVersion;
        if (version is null)
        {
            _catalog = null;
            await BuildEntriesAsync();
            CatalogInfo.Text = _spt is null
                ? "Choose your SPT folder to see the mods made for its SPT version."
                : "SPT version not found (SPT_Runtime\\SPTarkov.Server.Core.dll), so the catalog cannot be filtered.";
            return;
        }

        var cache = CacheDir();
        var saved = ModCatalog.Load(cache, version);
        if (_catalog?.SptVersion != version || (saved is not null && saved.FetchedAt > _catalog.FetchedAt))
        {
            _catalog = saved;
            await BuildEntriesAsync();
        }

        if (!online || _catalogBusy)
        {
            ShowCatalogInfo();
            return;
        }

        if (!full && saved is not null && DateTimeOffset.UtcNow - saved.FetchedAt < TimeSpan.FromHours(1))
        {
            ShowCatalogInfo();
            return;
        }

        _catalogBusy = true;
        RefreshCatalogButton.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(t => CatalogInfo.Text = t);
            var fresh = await ModCatalog.FetchAsync(_http, version, saved, full, cache, progress, CancellationToken.None);
            if (_sptVersion != version)
            {
                return;
            }

            _catalog = fresh;
            if (_cts is null)
            {
                await BuildEntriesAsync();
            }
            else
            {
                _rebuildPending = true; // Not while a download or check uses the current rows.
            }

            ShowCatalogInfo();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or IOException)
        {
            CatalogInfo.Text = saved is null
                ? $"Could not fetch the mod catalog from sp-mod.com: {ex.Message}"
                : $"Showing the catalog saved {saved.FetchedAt.LocalDateTime:g}; refreshing failed: {ex.Message}";
        }
        finally
        {
            _catalogBusy = false;
            RefreshCatalogButton.IsEnabled = true;
        }
    }

    private void ShowCatalogInfo()
    {
        if (_catalog is null)
        {
            return;
        }

        CatalogInfo.Text = $"{_catalog.Mods.Count} mods and {_all.Count(x => x.Parent is not null)} addons for SPT {_catalog.SptVersion} · " +
                           $"from sp-mod.com {_catalog.FetchedAt.LocalDateTime:g}";
    }

    /// <summary>
    /// Rebuilds the rows from the catalog, the shared list and the local archives, keeping what was ticked,
    /// then checks them against the SPT folder.
    /// </summary>
    private async Task BuildEntriesAsync()
    {
        _rebuildPending = false;
        var ticked = _all.Where(x => x.IsSelected).Select(x => (x.Kind, x.Id)).ToHashSet();
        foreach (var old in _all)
        {
            old.PropertyChanged -= OnEntryChanged;
        }

        _all.Clear();
        if (_catalog is not null && _sptVersion is not null)
        {
            _all.AddRange(ModCatalog.ToEntries(_catalog, _sptVersion));
        }

        _catalogRows = [.. _all];

        var byKey = _all.GroupBy(x => (x.Kind, x.Id)).ToDictionary(g => g.Key, g => g.First());
        _listEntries.Clear();
        foreach (var entry in _list?.Entries ?? [])
        {
            // A list mod not in the catalog (made for another SPT version, or hidden): its own row.
            if (!byKey.TryGetValue((entry.Kind, entry.Id), out var row))
            {
                byKey[(entry.Kind, entry.Id)] = row = entry;
                _all.Add(entry);
            }

            _listEntries.Add(row);
        }

        if (_spt is not null && CacheDir() is { } cache)
        {
            // Archives added by hand earlier, so they can be checked and reinstalled too.
            _all.AddRange(LocalArchive.FromManifests(ModRegistry.LoadAll(_spt), cache).Where(l => !byKey.ContainsKey((l.Kind, l.Id))));
        }

        foreach (var entry in _all)
        {
            entry.IsSelected = ticked.Contains((entry.Kind, entry.Id));
            entry.PropertyChanged += OnEntryChanged;
        }

        UpdateCategories();
        MarkInstalledVersions();
        ApplyFilter();
        SharedListView.ItemsSource = _listEntries.ToList();
        UpdateSelectedText();
        UpdateButtons();

        await CheckStatusAsync(online: false);
        await UpdateDiskBadgesAsync();
    }

    private void UpdateCategories()
    {
        var current = CategoryBox.SelectedItem as string ?? AllCategories;
        var categories = _all.Select(x => x.Category).OfType<string>().Distinct().Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        _suppressFilter = true;
        CategoryBox.ItemsSource = new List<string> { AllCategories }.Concat(categories).ToList();
        CategoryBox.SelectedItem = categories.Contains(current) ? current : AllCategories;
        _suppressFilter = false;
    }

    /// <summary>Marks catalog mods found on disk by their dll GUID that this app did not install (by hand, another tool).</summary>
    private async Task UpdateDiskBadgesAsync()
    {
        var spt = _spt;
        if (spt is null)
        {
            _diskGuids = null;
            return;
        }

        try
        {
            _diskGuids = await Task.Run(() => ModCompatibility.GuidVersions(ModCompatibility.FindInstalled(spt)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var entry in _all)
        {
            entry.OnDisk = entry.InstalledVersion is null && entry.Guid is { } guid && _diskGuids.TryGetValue(guid.Trim(), out var v) ? v : null;
        }

        if (ShowBox.SelectedIndex is 1 or 3)
        {
            ApplyFilter();
        }
    }

    // ---------- Filter + selection ----------

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressFilter)
        {
            ApplyFilter();
        }
    }

    private void OnFilterClick(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (ModsView is null)
        {
            return; // Combo boxes raise SelectionChanged during InitializeComponent.
        }

        var text = SearchBox.Text.Trim();
        var category = CategoryBox.SelectedItem as string is { } c && c != AllCategories ? c : null;
        var fika = FikaBox.IsChecked == true;
        var show = ShowBox.SelectedIndex;

        bool Matches(ModEntry e) =>
            (text.Length == 0 || e.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
             e.Teaser?.Contains(text, StringComparison.CurrentCultureIgnoreCase) == true) &&
            (category is null || e.Category == category) &&
            (!fika || e.FikaCompatible) &&
            show switch
            {
                1 => e.InstalledVersion is not null || e.OnDisk is not null,
                2 => e.Status == ModStatus.Outdated,
                3 => e.InstalledVersion is null && e.OnDisk is null,
                4 => e.IsSelected,
                _ => true,
            };

        var tops = _all.Where(x => x.Parent is null).OrderBy(x => x.Kind == ModKind.Local ? 0 : 1);
        tops = SortBox.SelectedIndex switch
        {
            1 => tops.ThenByDescending(x => x.Updated ?? DateTimeOffset.MinValue),
            2 => tops.ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => tops.ThenByDescending(x => x.Downloads),
        };
        var addons = _all.Where(x => x.Parent is not null).ToLookup(x => x.Parent!);

        // Each addon right under its mod; a mod is shown when it or one of its addons matches.
        var visible = new List<ModEntry>();
        foreach (var top in tops)
        {
            var shownAddons = addons[top].Where(Matches).ToList();
            if (Matches(top) || shownAddons.Count > 0)
            {
                visible.Add(top);
                visible.AddRange(shownAddons);
            }
        }

        _visible = visible;
        ModsView.ItemsSource = visible;
        UpdateSelectedText();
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

    private void OnEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ModEntry.IsSelected))
        {
            UpdateSelectedText();
            UpdateButtons();
        }
    }

    private void UpdateSelectedText() =>
        SelectedText.Text = _all.Count == 0 ? "" : $"{_all.Count(x => x.IsSelected)} ticked · {_visible.Count} shown";

    // ---------- Status ----------

    private async void OnCheckClick(object sender, RoutedEventArgs e) => await CheckStatusAsync(online: true);

    /// <summary>
    /// Sets each row's status from the cache and the SPT folder. Online, installed or ticked rows whose
    /// archive is not known yet are looked up on sp-mod.com (nothing is downloaded).
    /// </summary>
    private async Task CheckStatusAsync(bool online)
    {
        if (_spt is null || _all.Count == 0 || CacheDir() is null || _cts is not null)
        {
            return;
        }

        await CheckEntriesAsync(_all, online);
    }

    /// <summary>Checks <paramref name="entries"/>; the summary line is only written when they are all rows.</summary>
    private async Task CheckEntriesAsync(IReadOnlyList<ModEntry> entries, bool online)
    {
        var cache = CacheDir()!;
        if (OtherInstanceRunning())
        {
            StatusText.Text = OtherInstanceMessage;
            return;
        }

        _cts = new CancellationTokenSource();
        SetBusy(true);
        StatusText.Text = online ? "Checking downloads and installed files (looking up unmatched archives online)…" : "Checking installed files…";
        try
        {
            await ModStatusChecker.CheckAsync(entries, cache, _spt!, online ? _downloader : null, _sptVersion ?? _list?.TargetSptVersion, _cts.Token);
            await Task.Yield();
            if (entries != _all)
            {
                return;
            }

            int Count(ModStatus s) => _all.Count(x => x.Status == s);
            var attention = Count(ModStatus.Manual) + Count(ModStatus.Failed);
            StatusText.Text =
                $"Installed {Count(ModStatus.Installed)}, update available {Count(ModStatus.Outdated)}, partly installed {Count(ModStatus.Partial)}, " +
                $"downloaded but not installed {Count(ModStatus.Downloaded)}" +
                (attention > 0 ? $", needs attention {attention}" : "") +
                ". Tick mods and press Download & install; mods they need are added for you.";
            if (ShowBox.SelectedIndex is 1 or 2 or 3)
            {
                ApplyFilter();
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Check cancelled.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Check failed: {ex.Message}";
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetBusy(false);
            RefreshInstalled();
            if (_rebuildPending)
            {
                // A catalog refresh finished during the check; show it once this call has unwound.
                DispatcherQueue.TryEnqueue(() => _ = BuildEntriesAsync());
            }
        }
    }

    private const string OtherInstanceMessage =
        "Another SPT Mod Installer is still running. Close it first so two copies don't write to the SPT folder at once.";

    private static bool OtherInstanceRunning()
    {
        var me = Environment.ProcessId;
        return Process.GetProcessesByName("SptModInstaller").Any(p => p.Id != me);
    }

    // ---------- Download + install ----------

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if (_spt is null)
        {
            StatusText.Text = "Choose a valid SPT folder first.";
            return;
        }

        var targets = _all.Where(x => x.IsSelected).ToList();
        InstallButton.IsEnabled = false;
        StatusText.Text = "Checking which mods the ticked ones need…";
        var (added, warnings) = await AddRequirementsAsync(targets);

        // Addons after their mod, required mods in catalog order like the rest.
        var order = _all.Select((x, i) => (x, i)).ToDictionary(p => p.x, p => p.i);
        targets = [.. targets.OrderBy(t => order.GetValueOrDefault(t, int.MaxValue))];

        var note = (added.Count > 0
                       ? $"Also installed, because the ticked mods need them:\n{string.Join("\n", added.Select(a => $"• {a.Name} {a.Version}"))}\n\n"
                       : "") +
                   (warnings.Count > 0 ? $"{string.Join("\n", warnings.Select(w => $"⚠ {w}"))}\n\n" : "");
        await RunAsync(targets, confirm: true, note);
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) =>
        _ = RunAsync(_all.Where(x => x.IsSelected && x.Status is ModStatus.Failed or ModStatus.Cancelled).ToList(), confirm: false);

    /// <summary>
    /// Ticks what the ticked mods need: an addon's mod, and the dependencies sp-mod.com resolves for this
    /// SPT version, unless installed already (by this app, or found on disk by GUID).
    /// </summary>
    private async Task<(List<ModEntry> Added, List<string> Warnings)> AddRequirementsAsync(List<ModEntry> targets)
    {
        var added = new List<ModEntry>();
        var warnings = new List<string>();
        bool Have(ModEntry e) => targets.Contains(e) || e.InstalledVersion is not null || e.OnDisk is not null;
        void Add(ModEntry e)
        {
            e.IsSelected = true;
            targets.Add(e);
            added.Add(e);
        }

        foreach (var addon in targets.Where(t => t.Parent is not null).ToList())
        {
            if (!Have(addon.Parent!))
            {
                Add(addon.Parent!);
            }
        }

        var mods = targets.Where(t => t.Kind == ModKind.Mod && t.Version is not null).ToList();
        if (_sptVersion is null || mods.Count == 0)
        {
            return (added, warnings);
        }

        try
        {
            var required = await ModApi.DependenciesAsync(_http, mods, _sptVersion, CancellationToken.None);
            var byId = _all.Where(x => x.Kind == ModKind.Mod).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
            foreach (var dep in required)
            {
                if (dep.Conflict)
                {
                    warnings.Add($"{dep.Name}: the ticked mods need versions of it that no single version satisfies.");
                }

                var onDisk = dep.Guid is not null && _diskGuids?.ContainsKey(dep.Guid) == true;
                if (!byId.TryGetValue(dep.Id, out var entry))
                {
                    if (!onDisk)
                    {
                        warnings.Add($"{dep.Name} (needed by {dep.RequiredBy}) has no version for SPT {_sptVersion}.");
                    }

                    continue;
                }

                if (Have(entry) || onDisk)
                {
                    continue;
                }

                if (dep.Version is not null)
                {
                    entry.Version = dep.Version; // The newest version every ticked mod accepts.
                }

                Add(entry);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            warnings.Add($"Could not ask sp-mod.com which mods these need ({ex.Message}); check their pages.");
        }

        return (added, warnings);
    }

    private async Task RunAsync(List<ModEntry> targets, bool confirm, string note = "")
    {
        if (_spt is null)
        {
            StatusText.Text = "Choose a valid SPT folder first.";
            SptBox.Focus(FocusState.Programmatic);
            UpdateButtons();
            return;
        }

        if (targets.Count == 0)
        {
            StatusText.Text = "Nothing ticked.";
            UpdateButtons();
            return;
        }

        if (CacheDir() is not { } cache)
        {
            StatusText.Text = "Choose a download cache folder first.";
            UpdateButtons();
            return;
        }

        if (OtherInstanceRunning())
        {
            StatusText.Text = OtherInstanceMessage;
            UpdateButtons();
            return;
        }

        if (confirm && !await ConfirmAsync(targets, note))
        {
            StatusText.Text = "Install cancelled.";
            UpdateButtons();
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
            await _pipeline.RunAsync(targets, cache, _spt, _sptVersion ?? _list?.TargetSptVersion, parallel, _cts.Token);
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
        foreach (var entry in targets.Where(x => x.Status == ModStatus.Installed))
        {
            entry.IsSelected = false;
        }

        var counts = string.Join(", ", targets.GroupBy(x => x.Status).Select(g => $"{g.Key}: {g.Count()}"));
        var manual = targets.Any(x => x.Status == ModStatus.Manual)
            ? " Manual items need a browser download or a hand install; see their row."
            : "";
        StatusText.Text = $"{counts}.{manual} Installed mods can be removed from the Installed tab.";
        RefreshInstalled();
        UpdateButtons();
        if (_rebuildPending)
        {
            await BuildEntriesAsync();
        }
        else
        {
            await UpdateDiskBadgesAsync();
        }
    }

    private async Task<bool> ConfirmAsync(List<ModEntry> targets, string note)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Install {targets.Count} mods?",
            Content = new ScrollViewer
            {
                MaxHeight = 420,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    Text = note +
                           $"Mods are downloaded and extracted into:\n{_spt!.Root}\n\n" +
                           "Files with the same name are overwritten. Close the SPT server, launcher and game first, " +
                           "and back up your SPT folder if you have not already.",
                },
            },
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
        CheckButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        SptBox.IsEnabled = !busy;
        UpdateButton.IsEnabled = !busy;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var idle = _cts is null;
        var ready = idle && _spt is not null && _all.Any(x => x.IsSelected);
        InstallButton.IsEnabled = ready;
        RetryButton.IsEnabled = ready && _all.Any(x => x.Status is ModStatus.Failed or ModStatus.Cancelled);
    }

    // ---------- Tabs ----------

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tab = sender.SelectedItem;
        BrowsePage.Visibility = tab == BrowseTab ? Visibility.Visible : Visibility.Collapsed;
        InstalledPage.Visibility = tab == InstalledTab ? Visibility.Visible : Visibility.Collapsed;
        ListsPage.Visibility = tab == ListsTab ? Visibility.Visible : Visibility.Collapsed;
        ScanPage.Visibility = tab == ScanTab ? Visibility.Visible : Visibility.Collapsed;
        if (tab == InstalledTab)
        {
            RefreshInstalled();
        }
        else if (tab == BrowseTab && ShowBox.SelectedIndex == 4)
        {
            ApplyFilter();
        }
    }

    // ---------- Installed tab ----------

    private void OnRefreshInstalledClick(object sender, RoutedEventArgs e) => RefreshInstalled();

    private void RefreshInstalled()
    {
        _installed.Clear();
        if (_spt is not null)
        {
            foreach (var mod in ModRegistry.LoadAll(_spt))
            {
                _installed.Add(new InstalledModItem(mod));
            }
        }

        InstalledCountText.Text = _spt is null
            ? "Choose your SPT folder."
            : $"{_installed.Count} mods installed by this app";
        ApplyInstalledFilter();
        MarkInstalledVersions();
    }

    private void OnInstalledSearchChanged(object sender, TextChangedEventArgs e) => ApplyInstalledFilter();

    private void ApplyInstalledFilter()
    {
        var text = InstalledSearchBox.Text.Trim();
        _installedShown.Clear();
        foreach (var item in _installed.Where(i => text.Length == 0 ||
                                                   i.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase) ||
                                                   i.UpdateNote.Contains(text, StringComparison.CurrentCultureIgnoreCase)))
        {
            _installedShown.Add(item);
        }
    }

    /// <summary>Shows on the rows which mods are already installed, and at which version.</summary>
    private void MarkInstalledVersions()
    {
        var installed = (_spt is null ? [] : ModRegistry.LoadAll(_spt))
            .Where(m => !m.Incomplete)
            .GroupBy(m => (m.Kind, m.Id))
            .ToDictionary(g => g.Key, g => g.First().Version);
        foreach (var entry in _all)
        {
            entry.InstalledVersion = installed.GetValueOrDefault((entry.Kind, entry.Id));
            if (entry.InstalledVersion is not null)
            {
                entry.OnDisk = null;
            }
        }
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        if (_sptVersion is null)
        {
            InstalledCountText.Text = "Choose your SPT folder first (its SPT version decides which updates fit).";
            return;
        }

        var items = _installed.ToList();
        var mods = items.Where(i => i.Mod.Kind == ModKind.Mod && !string.IsNullOrEmpty(i.Mod.Version)).ToList();
        CheckUpdatesButton.IsEnabled = false;
        InstalledCountText.Text = "Asking sp-mod.com…";
        try
        {
            var answers = (await ModApi.UpdatesAsync(_http, mods.Select(i => (i.Mod.Id, i.Mod.Version!)).ToList(), _sptVersion, CancellationToken.None))
                .GroupBy(u => u.ModId)
                .ToDictionary(g => g.Key, g => g.First());
            var updates = 0;
            foreach (var item in items)
            {
                item.UpdateVersion = null;
                if (item.Mod.Kind == ModKind.Addon)
                {
                    // Addons are not in the update check: compare with the catalog's version for this SPT.
                    var row = _all.FirstOrDefault(x => x.Kind == ModKind.Addon && x.Id == item.Mod.Id);
                    item.UpdateNote = row?.Version is { } v && SemVer.Compare(v, item.Mod.Version) > 0 ? $"Update to {v}" : "";
                    item.UpdateVersion = item.UpdateNote.Length > 0 ? row!.Version : null;
                }
                else if (item.Mod.Kind == ModKind.Local)
                {
                    item.UpdateNote = "";
                }
                else if (!answers.TryGetValue(item.Mod.Id, out var u))
                {
                    item.UpdateNote = "sp-mod.com does not know this version, so it cannot say";
                }
                else
                {
                    item.UpdateNote = u.State switch
                    {
                        "update" => $"Update to {u.NewVersion}",
                        "blocked" => $"{u.NewVersion} is out, but updating would break another installed mod ({u.Reason})",
                        "current" => "Up to date",
                        "incompatible" => $"Not made for SPT {_sptVersion}",
                        _ => u.State,
                    };
                    item.UpdateVersion = u.State == "update" ? u.NewVersion : null;
                }

                if (item.UpdateVersion is not null)
                {
                    updates++;
                    if (item.Mod.KeptByHand)
                    {
                        item.UpdateNote += " (you changed its version by hand, so it is not ticked)";
                    }
                    else
                    {
                        item.IsSelected = true;
                    }
                }
            }

            InstalledCountText.Text = $"{_installed.Count} mods installed by this app · {updates} updates for SPT {_sptVersion}" +
                                      (updates > 0 ? " (ticked; press Update ticked)" : "");
            ApplyInstalledFilter(); // Notes changed; a search for "update" now finds them.
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            InstalledCountText.Text = $"Update check failed: {ex.Message}";
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        var items = _installed.Where(i => i.IsSelected && i.UpdateVersion is not null).ToList();
        if (items.Count == 0)
        {
            InstalledCountText.Text = "Press Check for updates, then tick mods that have one.";
            return;
        }

        var targets = new List<ModEntry>();
        foreach (var item in items)
        {
            if (_all.FirstOrDefault(x => x.Kind == item.Mod.Kind && x.Id == item.Mod.Id) is { } entry)
            {
                entry.Version = item.UpdateVersion;
                entry.IsSelected = true;
                targets.Add(entry);
            }
        }

        if (targets.Count == 0)
        {
            InstalledCountText.Text = "Those mods are not in the catalog for this SPT version.";
            return;
        }

        // Progress shows on the Browse rows.
        Tabs.SelectedItem = BrowseTab;
        ShowBox.SelectedIndex = 4;
        var (added, warnings) = await AddRequirementsAsync(targets);
        var note = (added.Count > 0 ? $"Also installed, because the updates need them:\n{string.Join("\n", added.Select(a => $"• {a.Name} {a.Version}"))}\n\n" : "") +
                   (warnings.Count > 0 ? $"{string.Join("\n", warnings.Select(w => $"⚠ {w}"))}\n\n" : "");
        await RunAsync(targets, confirm: true, note);
    }

    private void OnSelectAllInstalledClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _installedShown)
        {
            item.IsSelected = true;
        }
    }

    private void OnSelectNoneInstalledClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _installedShown)
        {
            item.IsSelected = false;
        }
    }

    private async void OnUninstallClick(object sender, RoutedEventArgs e)
    {
        var spt = _spt;
        var targets = _installed.Where(x => x.IsSelected).Select(x => x.Mod).ToList();
        if (spt is null || targets.Count == 0)
        {
            StatusText.Text = spt is null ? "Choose a valid SPT folder first." : "Tick the mods to uninstall.";
            return;
        }

        if (_cts is not null)
        {
            StatusText.Text = "Wait for the current install to finish first.";
            return;
        }

        if (OtherInstanceRunning())
        {
            StatusText.Text = OtherInstanceMessage;
            return;
        }

        var names = string.Join(Environment.NewLine, targets.Take(15).Select(m => $"• {m.Name} {m.Version}")) +
                    (targets.Count > 15 ? $"{Environment.NewLine}…and {targets.Count - 15} more" : "");
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = $"Uninstall {targets.Count} mods?",
            Content = new ScrollViewer
            {
                MaxHeight = 400,
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = names + Environment.NewLine + Environment.NewLine +
                           "The files these mods installed are deleted, except files another installed mod also uses. " +
                           "Settings and data the mods created later (configs, caches) are left in place. " +
                           "Close the SPT server and game first.",
                },
            },
            PrimaryButtonText = "Uninstall",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        UninstallButton.IsEnabled = false;
        StatusText.Text = $"Uninstalling {targets.Count} mods…";
        int removed = 0, files = 0, kept = 0;
        var failed = new List<string>();
        try
        {
            foreach (var mod in targets)
            {
                var result = await Task.Run(() => ModRegistry.Uninstall(spt, mod));
                files += result.Deleted;
                kept += result.KeptShared.Count;
                if (result.Failed.Count == 0)
                {
                    removed++;
                }
                else
                {
                    failed.Add($"{mod.Name}: {result.Failed[0]}");
                }
            }
        }
        catch (Exception ex)
        {
            failed.Add(ex.Message);
        }
        finally
        {
            UninstallButton.IsEnabled = true;
            RefreshInstalled();
        }

        StatusText.Text = $"Uninstalled {removed} of {targets.Count} mods, {files} files deleted" +
                          (kept > 0 ? $", {kept} shared files kept for other mods" : "") +
                          (failed.Count > 0 ? $". Could not remove (is SPT running?): {string.Join("; ", failed)}" : ".");
        foreach (var entry in _all.Where(x => targets.Any(t => t.Kind == x.Kind && t.Id == x.Id)))
        {
            entry.Status = ModStatus.Pending;
            entry.Progress = 0;
            entry.Message = "Uninstalled";
        }

        await UpdateDiskBadgesAsync();
    }

    // ---------- Shared lists ----------

    private async void OnLoadClick(object sender, RoutedEventArgs e)
    {
        LoadButton.IsEnabled = false;
        ListInfo.Text = "Loading list…";
        try
        {
            var url = ListUrlBox.Text.Trim();
            _list = await ModListScraper.LoadAsync(_http, url);
            SaveSettings();
            if (CacheDir() is { } cache)
            {
                CacheStore.SaveList(cache, url, _list);
            }

            await BuildEntriesAsync();
            TickList();
        }
        catch (Exception ex)
        {
            ListInfo.Text = $"Could not load list: {ex.Message}";
        }
        finally
        {
            LoadButton.IsEnabled = _cts is null;
            UpdateButtons();
        }
    }

    private void OnTickListClick(object sender, RoutedEventArgs e) => TickList();

    private void OnShowTickedClick(object sender, RoutedEventArgs e)
    {
        Tabs.SelectedItem = BrowseTab;
        SearchBox.Text = "";
        CategoryBox.SelectedItem = AllCategories;
        ShowBox.SelectedIndex = 4;
        ApplyFilter();
    }

    /// <summary>Ticks the list's mods that are not installed yet (or only partly).</summary>
    private void TickList()
    {
        if (_list is null)
        {
            ListInfo.Text = "Load a list first.";
            return;
        }

        var ticked = 0;
        foreach (var entry in _listEntries)
        {
            entry.IsSelected = entry.Status == ModStatus.Partial || (entry.InstalledVersion is null && entry.OnDisk is null);
            ticked += entry.IsSelected ? 1 : 0;
        }

        var inCatalog = _listEntries.Count(_catalogRows.Contains);
        var notInCatalog = _listEntries.Count - inCatalog;
        ListInfo.Text =
            $"{_list.Name}: {_listEntries.Count} mods and addons" +
            (_list.TargetSptVersion is { } listSpt && _sptVersion is not null && listSpt != _sptVersion ? $", made for SPT {listSpt} (you have {_sptVersion})" : "") +
            (notInCatalog > 0 ? $"; {notInCatalog} are not in the catalog for your SPT version and use the list's version" : "") +
            $". {ticked} not installed yet are ticked in Browse mods; the others are installed already. " +
            "Install them there (Show ticked in Browse), where mods they need are added too.";
        UpdateSelectedText();
        ApplyFilter();
    }

    // ---------- Scan folders ----------

    private ScanReport? _scan;

    private async void OnScanClick(object sender, RoutedEventArgs e)
    {
        var spt = _spt;
        if (spt is null)
        {
            ScanSummary.Text = "Choose a valid SPT folder first.";
            return;
        }

        ScanButton.IsEnabled = false;
        ScanSummary.Text = "Scanning…";
        try
        {
            var cache = CacheDir();
            var list = _all.ToList();
            var guids = list.Where(x => x.Guid is not null).ToDictionary(x => x, x => x.Guid!);
            // Shared-list mods outside the catalog: their GUIDs come from sp-mod.com once, then from the cache.
            foreach (var (entry, guid) in await ModGuidLookup.GetAsync(_http, list.Where(x => x.Kind == ModKind.Mod && x.Guid is null).ToList(), cache, CancellationToken.None))
            {
                guids[entry] = guid;
            }

            var wanted = _listEntries.ToHashSet();
            _scan = await Task.Run(() => ModScanner.Scan(spt, list, cache, guids, CancellationToken.None, wanted));
            ShowScan();
        }
        catch (Exception ex)
        {
            ScanSummary.Text = $"Scan failed: {ex.Message}";
        }
        finally
        {
            ScanButton.IsEnabled = true;
        }
    }

    private void OnScanFilterClick(object sender, RoutedEventArgs e) => ShowScan();

    private void ShowScan()
    {
        if (_scan is not { } scan)
        {
            return;
        }

        var hide = HideVerifiedBox.IsChecked == true;
        var problemsOnly = ProblemsOnlyBox.IsChecked == true;
        ScanView.ItemsSource = scan.Items
            .Where(i => !hide || i.Confidence != ScanConfidence.Verified || i.VersionDiffers || i.HasProblems)
            .Where(i => !problemsOnly || i.HasProblems)
            // Compatibility problems first, then things that need a look, then version mismatches.
            .OrderByDescending(i => i.HasProblems)
            .ThenByDescending(i => i.Confidence)
            .ThenByDescending(i => i.VersionDiffers)
            .ThenBy(i => i.Side)
            .ThenBy(i => i.Item, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var items = scan.Items.Where(i => i.Confidence != ScanConfidence.Missing && !i.Embedded).ToList();
        int N(ScanConfidence c) => scan.Count(c);
        var differs = scan.Items.Count(i => i.VersionDiffers);
        ScanSummary.Text =
            (scan.ProblemCount > 0
                ? $"{scan.ProblemCount} compatibility problems (shown first). "
                : "No compatibility problems: SPT version, dependencies and incompatibilities all check out. ") +
            (scan.SptVersion is null ? "" : $"SPT {scan.SptVersion}. ") +
            $"{items.Count(i => i.Side == ScanSide.Client)} client plugins, {items.Count(i => i.Side == ScanSide.Server)} server mods on disk. " +
            $"Verified {N(ScanConfidence.Verified)}, tracked {N(ScanConfidence.Tracked)}, identified from dll {N(ScanConfidence.Identified)}, " +
            $"name only {N(ScanConfidence.Likely)}, not on sp-mod.com for this SPT {N(ScanConfidence.Unlisted)}, unknown {N(ScanConfidence.Unknown)}." +
            (_listEntries.Count > 0 ? $" Shared-list mods not installed: {N(ScanConfidence.Missing)}." : "") +
            (differs > 0 ? $" Version differs from the catalog: {differs}." : "");
    }

    private void OnCopyScanClick(object sender, RoutedEventArgs e)
    {
        if (_scan is null)
        {
            return;
        }

        var text = new System.Text.StringBuilder(ScanSummary.Text).AppendLine().AppendLine();
        foreach (var i in _scan.Items.OrderBy(i => i.Confidence).ThenBy(i => i.Side).ThenBy(i => i.Item, StringComparer.OrdinalIgnoreCase))
        {
            text.AppendLine($"{i.ConfidenceLabel}\t{i.SideLabel}\t{i.ItemLabel}\t{i.DisplayName}\t{i.DiskVersionLabel}\t{i.VersionNote}\t{string.Join(" | ", i.Problems)}\t{i.Evidence}");
        }

        var package = new DataPackage();
        package.SetText(text.ToString());
        Clipboard.SetContent(package);
        ScanSummary.Text += " Report copied.";
    }

    // ---------- Local archives (drag and drop / Add archives) ----------

    private void OnArchiveDragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Install mod archives";
        }
    }

    private async void OnArchiveDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        List<string> paths;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            paths = [.. items.OfType<StorageFile>().Select(f => f.Path)];
        }
        finally
        {
            deferral.Complete();
        }

        await AddArchivesAsync(paths);
    }

    private async void OnAddArchivesClick(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        foreach (var ext in new[] { ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz" })
        {
            picker.FileTypeFilter.Add(ext);
        }

        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var files = await picker.PickMultipleFilesAsync();
        await AddArchivesAsync([.. files.Select(f => f.Path)]);
    }

    /// <summary>
    /// Copies the archives into the cache and puts them at the top (an archive that is a catalog or list
    /// mod's download becomes that row), checks them against the SPT folder, then offers to install.
    /// </summary>
    private async Task AddArchivesAsync(List<string> paths)
    {
        var archives = paths.Where(LocalArchive.IsArchive).ToList();
        if (archives.Count == 0)
        {
            StatusText.Text = paths.Count == 0 ? StatusText.Text : "Only .zip, .7z, .rar and .tar archives can be installed.";
            return;
        }

        var cache = CacheDir();
        if (_spt is null || cache is null)
        {
            StatusText.Text = _spt is null ? "Choose a valid SPT folder first." : "Choose a download cache folder first.";
            return;
        }

        if (_cts is not null)
        {
            StatusText.Text = "Wait for the current download or install to finish first.";
            return;
        }

        Tabs.SelectedItem = BrowseTab;
        SearchBox.Text = "";
        ShowBox.SelectedIndex = 0;
        CategoryBox.SelectedItem = AllCategories;
        StatusText.Text = $"Copying {archives.Count} archives into {cache}…";

        var added = new List<ModEntry>();
        var errors = new List<string>();
        foreach (var path in archives)
        {
            try
            {
                var fileName = Path.GetFileName(path);
                var row = _all.FirstOrDefault(x => x.Kind != ModKind.Local &&
                    string.Equals(Path.GetFileName(CacheStore.FindArchive(cache, x)), fileName, StringComparison.OrdinalIgnoreCase));
                if (row is not null)
                {
                    added.Add(row);
                    continue;
                }

                var entry = await Task.Run(() => LocalArchive.Import(path, cache));
                var old = _all.FindIndex(x => x.Kind == ModKind.Local && x.Id == entry.Id);
                if (old >= 0)
                {
                    _all[old].PropertyChanged -= OnEntryChanged;
                    _all.RemoveAt(old);
                }

                entry.PropertyChanged += OnEntryChanged;
                _all.Insert(0, entry);
                added.Add(entry);
            }
            catch (Exception ex)
            {
                errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
            }
        }

        ApplyFilter();
        MarkInstalledVersions();
        if (added.Count == 0)
        {
            StatusText.Text = $"Could not add: {string.Join("; ", errors)}";
            return;
        }

        await CheckEntriesAsync(added, online: false);
        foreach (var entry in added)
        {
            // Dropping an archive means "install this", even when it looks complete already.
            entry.IsSelected = entry.Status is not (ModStatus.Manual or ModStatus.Failed);
        }

        UpdateSelectedText();
        var ready = added.Where(x => x.IsSelected).ToList();
        var notes = added.Where(x => !x.IsSelected).Select(x => $"{x.Name}: {x.Message}").Concat(errors).ToList();
        var notInstallable = notes.Count > 0 ? $" Not installable: {string.Join("; ", notes)}" : "";
        if (ready.Count == 0)
        {
            StatusText.Text = notInstallable.Trim();
            return;
        }

        await RunAsync(ready, confirm: true);
        StatusText.Text += notInstallable;
    }

    // ---------- Helpers ----------

    private void OnOpenEntryClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ModEntry entry })
        {
            if (entry.Kind == ModKind.Local && entry.ArchivePath is not null)
            {
                Process.Start("explorer.exe", $"/select,\"{entry.ArchivePath}\"");
                return;
            }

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
