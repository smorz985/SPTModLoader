using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SptModDownloader.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace SptModDownloader;

public sealed partial class MainWindow : Window
{
    private readonly HttpClient _http;
    private readonly ModDownloader _downloader;
    private readonly ModPipeline _pipeline;
    private readonly AppSettings _settings = AppSettings.Load();

    private readonly List<ModEntry> _all = [];
    private readonly ObservableCollection<ModEntry> _visible = [];
    private readonly ObservableCollection<InstalledModItem> _installed = [];
    private ModList? _list;
    private SptInstall? _spt;
    private CancellationTokenSource? _cts;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1250, 900));
        ModsView.ItemsSource = _visible;
        InstalledView.ItemsSource = _installed;

        _http = ModDownloader.CreateHttpClient(wait => DispatcherQueue.TryEnqueue(() =>
            StatusText.Text = $"sp-mod.com rate limit hit; pausing {wait.TotalSeconds:0}s before continuing…"));
        _downloader = new ModDownloader(_http);
        _pipeline = new ModPipeline(_downloader);

        SptBox.Text = _settings.SptFolder ?? "";
        ListUrlBox.Text = _settings.ListUrl ?? ListUrlBox.Text;
        CacheBox.Text = _settings.CacheFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "SPT Mods");

        Closed += (_, _) => SaveSettings();
        LoadSavedList();
    }

    // ---------- SPT folder ----------

    private void OnSptChanged(object sender, TextChangedEventArgs e)
    {
        _spt = SptInstall.TryDetect(SptBox.Text.Trim(), out var error);
        SptInfo.Text = _spt is null
            ? (string.IsNullOrWhiteSpace(SptBox.Text) ? "Choose your SPT folder." : error)
            : $"SPT found. Client mods go to BepInEx\\plugins, server mods to {Path.Combine(_spt.ServerRelative, "user", "mods")}.";
        RefreshInstalled();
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
            var url = ListUrlBox.Text.Trim();
            var list = await ModListScraper.LoadAsync(_http, url);
            ShowList(list);
            SaveSettings();

            var cache = CacheBox.Text.Trim();
            if (cache.Length > 0)
            {
                CacheStore.SaveList(cache, url, list);
            }

            await CheckStatusAsync(online: false);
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

    /// <summary>Shows the list saved by the last Load (no network), then checks it against the SPT folder.</summary>
    private async void LoadSavedList()
    {
        var cache = CacheBox.Text.Trim();
        if (cache.Length == 0 || CacheStore.LoadList(cache, ListUrlBox.Text) is not { } list)
        {
            return;
        }

        // TextChanged for the SPT box has not fired yet during startup.
        _spt ??= SptInstall.TryDetect(SptBox.Text.Trim(), out _);
        ShowList(list);
        await CheckStatusAsync(online: false);
    }

    private void ShowList(ModList list)
    {
        _list = list;
        foreach (var old in _all)
        {
            old.PropertyChanged -= OnEntryChanged;
        }

        _all.Clear();
        _all.AddRange(list.Entries);
        var cache = CacheBox.Text.Trim();
        if (_spt is not null && cache.Length > 0)
        {
            // Archives added by hand earlier, so they can be checked and reinstalled too.
            _all.AddRange(LocalArchive.FromManifests(ModRegistry.LoadAll(_spt), cache));
        }

        foreach (var entry in _all)
        {
            entry.PropertyChanged += OnEntryChanged;
        }

        MarkInstalledVersions();
        ApplyFilter();
        UpdateSelectedText();
    }

    private async void OnCheckClick(object sender, RoutedEventArgs e) => await CheckStatusAsync(online: true);

    /// <summary>
    /// Sets each row's status from the cache and the SPT folder and ticks unfinished mods.
    /// Online, archives not yet matched to a mod are looked up on sp-mod.com (nothing is downloaded).
    /// </summary>
    private async Task CheckStatusAsync(bool online)
    {
        var cache = CacheBox.Text.Trim();
        if (_spt is null || _all.Count == 0 || cache.Length == 0 || _cts is not null)
        {
            return;
        }

        await CheckEntriesAsync(_all, online);
    }

    /// <summary>Checks <paramref name="entries"/>; the summary line is only written when they are the whole list.</summary>
    private async Task CheckEntriesAsync(IReadOnlyList<ModEntry> entries, bool online)
    {
        var cache = CacheBox.Text.Trim();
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
            await ModStatusChecker.CheckAsync(entries, cache, _spt!, online ? _downloader : null, _list?.TargetSptVersion, _cts.Token);
            await Task.Yield();
            if (entries != _all)
            {
                return;
            }

            int Count(ModStatus s) => _all.Count(x => x.Status == s);
            var mods = _all.Count(x => x.Kind == ModKind.Mod);
            var addons = _all.Count(x => x.Kind == ModKind.Addon);
            var local = _all.Count - mods - addons;
            StatusText.Text =
                $"{_list?.Name}: {mods} mods, {addons} addons{(local > 0 ? $", {local} local archives" : "")}. " +
                $"Installed {Count(ModStatus.Installed)}, update available {Count(ModStatus.Outdated)}, partial {Count(ModStatus.Partial)}, " +
                $"downloaded but not installed {Count(ModStatus.Downloaded)}, not downloaded {Count(ModStatus.Pending)}" +
                (Count(ModStatus.Manual) + Count(ModStatus.Failed) > 0 ? $", needs attention {Count(ModStatus.Manual) + Count(ModStatus.Failed)}" : "") +
                ". Unfinished ones are ticked" + (online ? "." : "; use Check status to match the rest with downloaded archives.");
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
        }
    }

    private const string OtherInstanceMessage =
        "Another SPT Mod Installer is still running. Close it first so two copies don't write to the SPT folder at once.";

    private static bool OtherInstanceRunning()
    {
        var me = Environment.ProcessId;
        return Process.GetProcessesByName("SptModInstaller").Any(p => p.Id != me);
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

        if (OtherInstanceRunning())
        {
            StatusText.Text = OtherInstanceMessage;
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
        StatusText.Text = $"{counts}.{manual} Installed mods can be removed from the Installed tab.";
        RefreshInstalled();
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
        CheckButton.IsEnabled = !busy;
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

    // ---------- Installed tab ----------

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var installed = sender.SelectedItem == InstalledTab;
        var scan = sender.SelectedItem == ScanTab;
        InstallPage.Visibility = installed || scan ? Visibility.Collapsed : Visibility.Visible;
        InstalledPage.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        ScanPage.Visibility = scan ? Visibility.Visible : Visibility.Collapsed;
        if (installed)
        {
            RefreshInstalled();
        }
    }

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
        MarkInstalledVersions();
    }

    /// <summary>Shows on the list rows which mods are already installed, and at which version.</summary>
    private void MarkInstalledVersions()
    {
        var installed = _spt is null ? [] : ModRegistry.LoadAll(_spt);
        foreach (var entry in _all)
        {
            entry.InstalledVersion = installed.FirstOrDefault(m => m.Kind == entry.Kind && m.Id == entry.Id)?.Version;
        }
    }

    private void OnSelectAllInstalledClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _installed)
        {
            item.IsSelected = true;
        }
    }

    private void OnSelectNoneInstalledClick(object sender, RoutedEventArgs e)
    {
        foreach (var item in _installed)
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
            var cache = CacheBox.Text.Trim() is { Length: > 0 } c ? c : null;
            var list = _all.ToList();
            // GUIDs come from sp-mod.com once (two small API calls for ~100 mods), then from the cache.
            var guids = await ModGuidLookup.GetAsync(_http, list, cache, CancellationToken.None);
            _scan = await Task.Run(() => ModScanner.Scan(spt, list, cache, guids));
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
            $"name only {N(ScanConfidence.Likely)}, not on the list {N(ScanConfidence.Unlisted)}, unknown {N(ScanConfidence.Unknown)}. " +
            $"List mods not installed: {N(ScanConfidence.Missing)}." +
            (differs > 0 ? $" Version differs from the list: {differs}." : "");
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
    /// Copies the archives into the cache and puts them at the top of the list (an archive that is a
    /// list mod's download becomes that row), checks them against the SPT folder, then offers to install.
    /// </summary>
    private async Task AddArchivesAsync(List<string> paths)
    {
        var archives = paths.Where(LocalArchive.IsArchive).ToList();
        if (archives.Count == 0)
        {
            StatusText.Text = paths.Count == 0 ? StatusText.Text : "Only .zip, .7z, .rar and .tar archives can be installed.";
            return;
        }

        var cache = CacheBox.Text.Trim();
        if (_spt is null || cache.Length == 0)
        {
            StatusText.Text = _spt is null ? "Choose a valid SPT folder first." : "Choose a download cache folder first.";
            return;
        }

        if (_cts is not null)
        {
            StatusText.Text = "Wait for the current download or install to finish first.";
            return;
        }

        Tabs.SelectedItem = InstallTab;
        SearchBox.Text = "";
        StatusText.Text = $"Copying {archives.Count} archives into {cache}…";

        var added = new List<ModEntry>();
        var errors = new List<string>();
        foreach (var path in archives)
        {
            try
            {
                var fileName = Path.GetFileName(path);
                var listRow = _all.FirstOrDefault(x => x.Kind != ModKind.Local &&
                    string.Equals(Path.GetFileName(CacheStore.FindArchive(cache, x)), fileName, StringComparison.OrdinalIgnoreCase));
                if (listRow is not null)
                {
                    added.Add(listRow);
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
