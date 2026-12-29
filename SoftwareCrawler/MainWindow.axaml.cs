using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using JeekTools;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Models;
using SoftwareCrawler.Services;
using ZLogger;

namespace SoftwareCrawler;

public sealed class StatusToBrushConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DownloadingStatus status)
            return AvaloniaProperty.UnsetValue;

        var key = status switch
        {
            DownloadingStatus.Failed => "StatusFailedBrush",
            DownloadingStatus.Downloaded
            or DownloadingStatus.SameFileAlreadyDownloaded
            or DownloadingStatus.HasUpdate => "StatusSuccessBrush",
            DownloadingStatus.Idle => "TextMutedBrush",
            _ => "TextPrimaryBrush",
        };

        if (
            Application.Current is { } app
            && app.TryGetResource(key, app.ActualThemeVariant, out var res)
            && res is IBrush brush
        )
            return brush;

        return Brushes.Gray;
    }

    public object? ConvertBack(
        object? value,
        Type targetType,
        object? parameter,
        CultureInfo culture
    ) => throw new NotSupportedException();
}

public partial class MainWindow : Window
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(MainWindow));

    private static readonly string[] SearchablePropertyNames =
    [
        nameof(SoftwareItem.Name),
        nameof(SoftwareItem.Status),
        nameof(SoftwareItem.Progress),
        nameof(SoftwareItem.WebPage),
        nameof(SoftwareItem.XPathOrScript1),
        nameof(SoftwareItem.XPathOrScript2),
        nameof(SoftwareItem.XPathOrScript3),
        nameof(SoftwareItem.XPathOrScript4),
        nameof(SoftwareItem.XPathOrScript5),
        nameof(SoftwareItem.Frames),
        nameof(SoftwareItem.DownloadDirectory),
        nameof(SoftwareItem.DownloadDirectory2),
        nameof(SoftwareItem.SaveAsFileName),
        nameof(SoftwareItem.FilePatternToDeleteBeforeDownload),
        nameof(SoftwareItem.FilePatternToDeleteBeforeExtraction),
        nameof(SoftwareItem.ErrorMessage),
    ];

    private SearchWindow? _searchWindow;
    private List<SoftwareItem> _searchResults = [];
    private int _currentSearchResultIndex = -1;
    private DispatcherTimer? _updateCheckTimer;
    private GridViewState? _pendingGridViewState;
    private bool _reloadAfterBatchPending;
    private bool _gridRebindPending;
    private readonly Queue<IReadOnlyList<SoftwareItem>> _queuedDownloads = new();
    private ObservableCollection<SoftwareItem> _gridItems = [];
    private SoftwareItem? _observedErrorItem;
    private CancellationTokenSource? _searchCts;

    private sealed record GridViewState(IReadOnlySet<string> SelectedNames, string? CurrentName);

    public MainWindow()
    {
        InitializeComponent();
        Icon = App.AppIcon;
        Current = this;
        Title = DebugInstanceContext.DecorateTitle(Title ?? "Software Crawler");

        ConfigChangeMonitor.ConfigChanged += OnConfigChanged;
        SoftwareManager.Reloaded += OnSoftwareListReloaded;

        Closing += MainWindow_Closing;
        Closed += MainWindow_Closed;
        KeyDown += MainWindow_KeyDown;
    }

    private sealed class DownloadUIDisabler : IDisposable
    {
        private readonly MainWindow _window;

        public DownloadUIDisabler(MainWindow window)
        {
            _window = window;
            _window.DownloadAllMenuItem.IsEnabled = false;
            _window.TestSelectedMenuItem.IsEnabled = false;
            _window.TestAllMenuItem.IsEnabled = false;
            _window.ReloadMenuItem.IsEnabled = false;
            _window.CleanUpLocalSettingsMenuItem.IsEnabled = false;
            _window.CancelMenuItem.IsEnabled = true;
        }

        public void Dispose()
        {
            _window.DownloadAllMenuItem.IsEnabled = true;
            _window.TestSelectedMenuItem.IsEnabled = true;
            _window.TestAllMenuItem.IsEnabled = true;
            _window.ReloadMenuItem.IsEnabled = true;
            _window.CleanUpLocalSettingsMenuItem.IsEnabled = true;
            _window.CancelMenuItem.IsEnabled = false;
        }
    }

    private void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (HandleCloseToTray(e))
            return;

        ConfigChangeMonitor.ConfigChanged -= OnConfigChanged;
        SoftwareManager.Reloaded -= OnSoftwareListReloaded;

        _updateCheckTimer?.Stop();
        _updateCheckTimer = null;

        _scheduler?.Stop();
        DisposeTrayIcon();

        if (_browserHostWindow is { IsClosed: false } host)
        {
            host.AllowClose = true;
            host.Close();
        }

        try
        {
            SoftwareManager.FlushAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed to flush software list on closing");
        }

        DownloadHistoryStore.Flush();
    }

    private void MainWindow_Closed(object? sender, EventArgs e)
    {
        if (ReferenceEquals(Current, this))
            Current = null;
    }

    private bool _initializationStarted;
    private readonly TaskCompletionSource<bool> _onLoadTaskCompletionSource = new();

    internal Task<bool> EnsureInitializedAsync()
    {
        if (!_initializationStarted)
        {
            _initializationStarted = true;
            _ = InitializeAsync();
        }

        return _onLoadTaskCompletionSource.Task;
    }

    private async Task InitializeAsync()
    {
        try
        {
            await SoftwareManager.Load();

            _browserHostWindow = new BrowserHostWindow();
            _browserHostWindow.HideRequested += (_, _) => HideBrowserWindow();
            ApplyBrowserHostPlacement();

            await Browser.Init(_browserHostWindow);

            SetUpTrayIcon();
            StartScheduler();
            ApplyBackgroundPriority();

            _onLoadTaskCompletionSource.TrySetResult(true);

            StartUpdateChecks();
        }
        catch (Exception ex)
        {
            Log.ZLogError(ex, $"Failed during window initialization");
            ErrorMessageTextBlock.Text = ex.Message;
            _onLoadTaskCompletionSource.TrySetResult(false);
        }
    }

    private void StartUpdateChecks()
    {
        if (Settings.CheckUpdateOnStartup)
            _ = CheckForUpdatesAsync();

        var interval = AutoUpdateService.GetCheckInterval(Settings.UpdateCheckFrequency);
        if (interval is null)
            return;

        _updateCheckTimer?.Stop();
        _updateCheckTimer = new DispatcherTimer { Interval = interval.Value };
        _updateCheckTimer.Tick += (_, _) => _ = CheckForUpdatesAsync();
        _updateCheckTimer.Start();
    }

    private async Task CheckForUpdatesAsync()
    {
        try
        {
            if (await AutoUpdateService.CheckAndInstallAsync())
                ExitApplication();
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Update check failed");
        }
    }

    private void OnConfigChanged(IReadOnlyList<string> changedPaths)
    {
        var names = changedPaths.Select(Path.GetFileName).ToArray();
        var settingsChanged = names.Contains("settings.json", StringComparer.OrdinalIgnoreCase);
        var listChanged =
            names.Contains("Software.tab", StringComparer.OrdinalIgnoreCase)
            || names.Contains("LocalSettings.tab", StringComparer.OrdinalIgnoreCase);
        if (!settingsChanged && !listChanged)
            return;

        Dispatcher.UIThread.Post(async () =>
        {
            if (settingsChanged)
            {
                SettingsStore.ReloadRoamingSettings();
                App.ApplyTheme(Settings.ColorMode);
                Log.ZLogInformation($"Reloaded roaming settings after an outside edit");
            }

            if (listChanged)
            {
                if (DownloadBatch.IsRunning)
                {
                    _reloadAfterBatchPending = true;
                    Log.ZLogInformation(
                        $"Deferred the software list reload until the running batch finishes"
                    );
                    return;
                }

                await Reload();
                Log.ZLogInformation($"Reloaded the software list after an outside edit");
            }
        });
    }

    private Task Reload()
    {
        if (DownloadBatch.IsRunning)
        {
            _reloadAfterBatchPending = true;
            return Task.CompletedTask;
        }

        _pendingGridViewState = CaptureGridViewState();
        return SoftwareManager.Load();
    }

    internal void ReloadSoftwareListFromDebug() => Reload().GetAwaiter().GetResult();

    private void OnSoftwareListReloaded()
    {
        if (Dispatcher.UIThread.CheckAccess())
            BindSoftwareListOrDefer();
        else
            Dispatcher.UIThread.Post(BindSoftwareListOrDefer);
    }

    private void BindSoftwareListOrDefer()
    {
        foreach (var item in SoftwareManager.Items)
            item.LoadDownloadHistory();

        if (!IsVisible && _residentMode)
        {
            _gridRebindPending = true;
            return;
        }

        BindSoftwareList();
    }

    internal void FlushPendingGridRebind()
    {
        if (!_gridRebindPending)
            return;
        _gridRebindPending = false;
        BindSoftwareList();
    }

    private void BindSoftwareList()
    {
        _gridRebindPending = false;
        var viewState = _pendingGridViewState ?? CaptureGridViewState();
        _pendingGridViewState = null;

        _gridItems = new ObservableCollection<SoftwareItem>(SoftwareManager.Items);
        SoftwareListDataGrid.ItemsSource = _gridItems;

        RestoreGridViewState(viewState);
    }

    private GridViewState CaptureGridViewState()
    {
        var selectedNames = SoftwareListDataGrid
            .SelectedItems.OfType<SoftwareItem>()
            .Select(item => item.Name)
            .Where(name => !string.IsNullOrEmpty(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var currentName = (SoftwareListDataGrid.SelectedItem as SoftwareItem)?.Name;
        return new GridViewState(selectedNames, currentName);
    }

    private void RestoreGridViewState(GridViewState state)
    {
        if (_gridItems.Count == 0)
            return;

        SoftwareListDataGrid.SelectedItems.Clear();

        SoftwareItem? current = null;
        foreach (var item in _gridItems)
        {
            if (state.SelectedNames.Contains(item.Name))
                SoftwareListDataGrid.SelectedItems.Add(item);
            if (
                state.CurrentName is not null
                && item.Name.Equals(state.CurrentName, StringComparison.OrdinalIgnoreCase)
            )
                current = item;
        }

        if (current is not null)
        {
            SoftwareListDataGrid.SelectedItem = current;
            SoftwareListDataGrid.ScrollIntoView(current, null);
        }
        else if (SoftwareListDataGrid.SelectedItems.Count == 0)
        {
            SoftwareListDataGrid.SelectedItem = _gridItems[0];
        }
    }

    internal DownloadBatch DownloadBatch { get; } = new();

    public Task<bool> DownloadAll() =>
        RunBatchAsync(
            SoftwareManager.Items,
            retryCount: Settings.DownloadRetryCount,
            operation: "DownloadAll"
        );

    public Task<bool> DownloadSelected()
    {
        var items = GetSelectedItems();
        if (items.Count == 0)
            return Task.FromResult(false);

        if (DownloadBatch.IsRunning)
        {
            _queuedDownloads.Enqueue(items);
            return Task.FromResult(false);
        }

        return RunBatchAsync(
            items,
            retryCount: Settings.DownloadRetryCount,
            operation: "DownloadSelected"
        );
    }

    internal async Task<bool> RunBatchAsync(
        IEnumerable<SoftwareItem> items,
        bool testOnly = false,
        int retryCount = 0,
        string operation = "Download"
    )
    {
        await _onLoadTaskCompletionSource.Task;

        var batchItems = items.ToList();

        try
        {
            bool succeeded;
            using (new DownloadUIDisabler(this))
                succeeded = await DownloadBatch.RunAsync(
                    batchItems,
                    testOnly,
                    retryCount,
                    operation
                );

            if (!operation.StartsWith("Scheduled", StringComparison.Ordinal))
                _ = AutoFixService.OnTimeoutsFinishedAsync(batchItems, DownloadBatch.HasCancelled);
            return succeeded;
        }
        finally
        {
            await ReloadDeferredAfterBatchAsync();
            if (!DownloadBatch.IsRunning && _queuedDownloads.Count != 0)
            {
                var next = _queuedDownloads.Dequeue();
                _ = RunBatchAsync(
                    next,
                    retryCount: Settings.DownloadRetryCount,
                    operation: "DownloadQueued"
                );
            }
        }
    }

    private async Task ReloadDeferredAfterBatchAsync()
    {
        if (!_reloadAfterBatchPending || DownloadBatch.IsRunning)
            return;

        _reloadAfterBatchPending = false;
        await Reload();
        Log.ZLogInformation($"Reloaded the software list after the batch finished");
    }

    internal List<SoftwareItem> GetSelectedItems()
    {
        var selected = SoftwareListDataGrid.SelectedItems.OfType<SoftwareItem>().ToHashSet();
        return _gridItems.Where(item => selected.Contains(item)).ToList();
    }

    internal int GridRowCount => _gridRebindPending ? SoftwareManager.Items.Count : _gridItems.Count;

    internal IReadOnlyList<string> GridSelectedNames =>
        GetSelectedItems()
            .Select(item => item.Name)
            .Where(name => !string.IsNullOrEmpty(name))
            .ToArray();

    internal string? GridFirstDisplayedName =>
        (SoftwareListDataGrid.SelectedItem as SoftwareItem)?.Name
        ?? _gridItems.FirstOrDefault()?.Name;

    private async void DownloadSelectedMenuItem_Click(object? sender, RoutedEventArgs e) =>
        await DownloadSelected();

    private async void DownloadAllMenuItem_Click(object? sender, RoutedEventArgs e) =>
        await DownloadAll();

    private async void TestSelectedMenuItem_Click(object? sender, RoutedEventArgs e) =>
        await RunBatchAsync(GetSelectedItems(), testOnly: true, operation: "TestSelected");

    private async void TestAllMenuItem_Click(object? sender, RoutedEventArgs e) =>
        await RunBatchAsync(SoftwareManager.Items, testOnly: true, operation: "TestAll");

    private async void ReloadMenuItem_Click(object? sender, RoutedEventArgs e) => await Reload();

    private async void EditScriptMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (SoftwareListDataGrid.SelectedItem is not SoftwareItem item)
            return;

        var session = new ScriptEditSession(item);

        if (
            session.HasUnappliedFile
            && await MessageDialog.ShowYesNoAsync(
                this,
                "Edit script",
                "The script file already exists. Press Yes to reload or No to override?"
            )
        )
        {
            if (await session.ApplyAsync())
                await SoftwareManager.Save();
            return;
        }

        await session.WriteAsync();

        using var editor = session.StartEditor();
        if (editor == null)
            return;

        await MessageDialog.ShowInfoAsync(
            this,
            "Edit script",
            "Edit the script and save it. Then click OK to reload the script."
        );

        if (await session.ApplyAsync())
            await SoftwareManager.Save();
    }

    private void SoftwareListDataGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_observedErrorItem is not null)
            _observedErrorItem.PropertyChanged -= ObservedErrorItem_PropertyChanged;

        _observedErrorItem = SoftwareListDataGrid.SelectedItem as SoftwareItem;
        if (_observedErrorItem is not null)
            _observedErrorItem.PropertyChanged += ObservedErrorItem_PropertyChanged;

        ErrorMessageTextBlock.Text = _observedErrorItem?.ErrorMessage ?? "";
    }

    private void ObservedErrorItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SoftwareItem.ErrorMessage) or null)
        {
            Dispatcher.UIThread.Post(() =>
                ErrorMessageTextBlock.Text = _observedErrorItem?.ErrorMessage ?? ""
            );
        }
    }

    private async void SoftwareListDataGrid_CellEditEnded(
        object? sender,
        DataGridCellEditEndedEventArgs e
    )
    {
        if (e.EditAction == DataGridEditAction.Commit)
            await SoftwareManager.Save();
    }

    private void ShowBrowserButton_Click(object? sender, RoutedEventArgs e) => ToggleBrowserWindow();

    private void ShowDevToolsButton_Click(object? sender, RoutedEventArgs e) =>
        Browser.ShowDevTools();

    private async void ClearCookiesButton_Click(object? sender, RoutedEventArgs e) =>
        await Browser.ClearCookies();

    private async void SettingsButton_Click(object? sender, RoutedEventArgs e)
    {
        var configRootBefore = SettingsStore.ResolveConfigRoot();
        var window = new SettingsWindow();
        await window.ShowDialog(this);
        ScheduleMemoryTrim();

        if (!window.Saved)
            return;

        var configRootAfter = SettingsStore.ResolveConfigRoot();
        if (!string.Equals(configRootBefore, configRootAfter, StringComparison.OrdinalIgnoreCase))
            await Reload();
    }

    private async void OpenWebPageMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (SoftwareListDataGrid.SelectedItem is not SoftwareItem item)
            return;

        await Browser.EnsureProxy(item.EffectiveProxy);
        ShowBrowserWindow();
        await Browser.Load(item.WebPage);
    }

    private void OpenWebPageInBrowserMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (SoftwareListDataGrid.SelectedItem is not SoftwareItem item)
            return;
        if (string.IsNullOrWhiteSpace(item.WebPage))
            return;

        Process.Start(new ProcessStartInfo { FileName = item.WebPage, UseShellExecute = true });
    }

    private void OpenDownloadDirectoryMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        if (SoftwareListDataGrid.SelectedItem is not SoftwareItem item)
            return;

        foreach (var dir in new[] { item.FinalDownloadDirectory, item.DownloadDirectory2 })
        {
            if (string.IsNullOrEmpty(dir))
                continue;
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
    }

    private async void CleanUpLocalSettingsMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var unclaimed = SoftwareManager.UnclaimedLocalSettingNames;
        const string caption = "Clean up unused local settings";

        if (unclaimed.Count == 0)
        {
            await MessageDialog.ShowInfoAsync(
                this,
                caption,
                "Every saved setting belongs to an item in the list; there is nothing to clean up."
            );
            return;
        }

        var confirmed = await MessageDialog.ShowYesNoAsync(
            this,
            caption,
            $"These {unclaimed.Count} name(s) are no longer in the software list, but their saved settings are still on file:"
                + Environment.NewLine
                + Environment.NewLine
                + string.Join(Environment.NewLine, unclaimed)
                + Environment.NewLine
                + Environment.NewLine
                + "Delete them? This cannot be undone.",
            defaultNo: true
        );
        if (!confirmed)
            return;

        if (await SoftwareManager.RemoveUnclaimedLocalSettings())
            await MessageDialog.ShowInfoAsync(
                this,
                caption,
                $"Removed the unused settings for {unclaimed.Count} name{(unclaimed.Count == 1 ? "." : "s.")}"
            );
        else
            await MessageDialog.ShowWarningAsync(
                this,
                caption,
                "Nothing was removed: the list could not be saved. Check the log, reload the list and try again."
            );
    }

    private void CancelMenuItem_Click(object? sender, RoutedEventArgs e) => DownloadBatch.Cancel();

    private async void InsertNewMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var insertIndex = SoftwareListDataGrid.SelectedIndex;
        if (insertIndex < 0 || insertIndex > _gridItems.Count)
            insertIndex = _gridItems.Count;

        var newItem = new SoftwareItem { Name = "New Software" };
        SoftwareManager.Items.Insert(insertIndex, newItem);
        _gridItems.Insert(insertIndex, newItem);
        SoftwareListDataGrid.SelectedItem = newItem;
        SoftwareListDataGrid.ScrollIntoView(newItem, null);
        await SoftwareManager.Save();
    }

    private async void DuplicateMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var selected = GetSelectedItems();
        if (selected.Count == 0)
            return;

        var lastIndex = _gridItems.IndexOf(selected[^1]);
        var insertIndex = lastIndex >= 0 ? lastIndex + 1 : _gridItems.Count;
        var clones = new List<SoftwareItem>();

        foreach (var item in selected)
        {
            var cloned = item.Clone();
            SoftwareManager.Items.Insert(insertIndex, cloned);
            _gridItems.Insert(insertIndex, cloned);
            clones.Add(cloned);
            insertIndex++;
        }

        SoftwareListDataGrid.SelectedItems.Clear();
        foreach (var clone in clones)
            SoftwareListDataGrid.SelectedItems.Add(clone);
        SoftwareListDataGrid.SelectedItem = clones[0];
        SoftwareListDataGrid.ScrollIntoView(clones[0], null);
        await SoftwareManager.Save();
    }

    private async void DeleteMenuItem_Click(object? sender, RoutedEventArgs e)
    {
        var selected = GetSelectedItems();
        if (selected.Count == 0)
            return;

        var confirmed = await MessageDialog.ShowYesNoAsync(
            this,
            "Confirm Delete",
            $"Are you sure you want to delete {selected.Count} selected item(s)?",
            defaultNo: true
        );
        if (!confirmed)
            return;

        foreach (var item in selected)
        {
            SoftwareManager.Items.Remove(item);
            _gridItems.Remove(item);
        }

        await SoftwareManager.Save();
    }

    private async void MoveUpMenuItem_Click(object? sender, RoutedEventArgs e) =>
        await MoveSelectedItemAsync(-1);

    private async void MoveDownMenuItem_Click(object? sender, RoutedEventArgs e) =>
        await MoveSelectedItemAsync(1);

    private async Task MoveSelectedItemAsync(int delta)
    {
        var index = SoftwareListDataGrid.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _gridItems.Count)
            return;

        var item = _gridItems[index];
        SoftwareManager.Items.RemoveAt(index);
        SoftwareManager.Items.Insert(target, item);
        _gridItems.Move(index, target);
        SoftwareListDataGrid.SelectedItem = item;
        SoftwareListDataGrid.ScrollIntoView(item, null);
        await SoftwareManager.Save();
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key == Key.F)
        {
            ShowSearchWindow();
            e.Handled = true;
        }
        else if (e.Key == Key.F3)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
                NavigateSearchPrevious();
            else
                NavigateSearchNext();
            e.Handled = true;
        }
    }

    private void ShowSearchWindow()
    {
        if (_searchWindow is not null)
        {
            _searchWindow.Activate();
            _searchWindow.FocusSearchInput();
            return;
        }

        _searchWindow = new SearchWindow();
        _searchWindow.SearchTextChanged += (_, _) => _ = PerformSearchAsync();
        _searchWindow.SearchNext += (_, _) => NavigateSearchNext();
        _searchWindow.SearchPrevious += (_, _) => NavigateSearchPrevious();
        _searchWindow.Closed += (_, _) =>
        {
            _searchWindow = null;
            _searchResults.Clear();
            _currentSearchResultIndex = -1;
        };
        _searchWindow.Show(this);
    }

    private void NavigateSearchNext()
    {
        if (_searchResults.Count == 0)
            return;
        _currentSearchResultIndex = (_currentSearchResultIndex + 1) % _searchResults.Count;
        NavigateToSearchResult();
    }

    private void NavigateSearchPrevious()
    {
        if (_searchResults.Count == 0)
            return;
        _currentSearchResultIndex =
            _currentSearchResultIndex <= 0
                ? _searchResults.Count - 1
                : _currentSearchResultIndex - 1;
        NavigateToSearchResult();
    }

    private async Task PerformSearchAsync()
    {
        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        var searchWindow = _searchWindow;
        if (searchWindow is null)
            return;

        var searchText = searchWindow.SearchText;
        var matchCase = searchWindow.MatchCase;
        var firstMatchPerRow = searchWindow.FirstMatchPerRow;

        if (string.IsNullOrEmpty(searchText))
        {
            _searchResults.Clear();
            _currentSearchResultIndex = -1;
            searchWindow.SetResultStatus("");
            return;
        }

        try
        {
            await Task.Delay(150, token);
            var props = SearchablePropertyNames
                .Select(name => typeof(SoftwareItem).GetProperty(name))
                .OfType<PropertyInfo>()
                .ToArray();
            var snapshot = _gridItems.ToList();

            var matches = await Task.Run(
                () =>
                {
                    var cmp = matchCase
                        ? StringComparison.Ordinal
                        : StringComparison.OrdinalIgnoreCase;
                    var list = new List<SoftwareItem>();
                    foreach (var item in snapshot)
                    {
                        foreach (var prop in props)
                        {
                            var value = prop.GetValue(item)?.ToString() ?? "";
                            if (value.Contains(searchText, cmp))
                            {
                                list.Add(item);
                                if (firstMatchPerRow)
                                    break;
                            }
                        }
                    }
                    return list;
                },
                token
            );

            token.ThrowIfCancellationRequested();

            _searchResults = matches;
            _currentSearchResultIndex = matches.Count > 0 ? 0 : -1;
            searchWindow.SetResultStatus(
                matches.Count == 0
                    ? "No matches"
                    : $"1 / {matches.Count}"
            );
            if (matches.Count > 0)
                NavigateToSearchResult();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search input.
        }
    }

    private void NavigateToSearchResult()
    {
        if (
            _currentSearchResultIndex < 0
            || _currentSearchResultIndex >= _searchResults.Count
        )
            return;

        var item = _searchResults[_currentSearchResultIndex];
        SoftwareListDataGrid.SelectedItem = item;
        SoftwareListDataGrid.ScrollIntoView(item, null);
        _searchWindow?.SetResultStatus(
            $"{_currentSearchResultIndex + 1} / {_searchResults.Count}"
        );
    }
}
