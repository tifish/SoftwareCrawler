using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using JeekTools;
using JeekTools.Agents;
using JeekTools.Agents.Avalonia;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Models;
using SoftwareCrawler.Services;
using ZLogger;

namespace SoftwareCrawler;

public sealed class FallbackAgentItem : INotifyPropertyChanged
{
    private bool _isEnabled;

    public FallbackAgentItem(string id, string displayName, bool isEnabled)
    {
        Id = id;
        DisplayName = displayName;
        _isEnabled = isEnabled;
    }

    public string Id { get; }
    public string DisplayName { get; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
                return;
            _isEnabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class SettingsWindow : Window
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(SettingsWindow));
    private const string DefaultOptionLabel = "(Default)";

    private readonly AppSettings _settings;

    private sealed record ColorModeOption(string DisplayName, AppColorMode Mode)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record StorageLocationOption(string DisplayName, StorageLocation Location)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record UpdateCheckOption(string DisplayName, UpdateCheckFrequency Frequency)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record AgentPickerOption(string Id, string DisplayName, AgentProviderOption? Info)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record ModelPickerOption(string? Id, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private static readonly ColorModeOption[] ColorModeOptions =
    [
        new("Follow system", AppColorMode.System),
        new("Dark", AppColorMode.Dark),
        new("Light", AppColorMode.Classic),
    ];

    private static readonly StorageLocationOption[] StorageLocationOptions =
    [
        new("Default (AppData)", StorageLocation.UserDirectory),
        new("Portable (program folder)", StorageLocation.ProgramDirectory),
        new("Custom folder", StorageLocation.CustomDirectory),
    ];

    private static readonly UpdateCheckOption[] UpdateCheckOptions =
    [
        new("Never", UpdateCheckFrequency.Never),
        new("Every 6 hours", UpdateCheckFrequency.EverySixHours),
        new("Daily", UpdateCheckFrequency.Daily),
        new("Weekly", UpdateCheckFrequency.Weekly),
    ];

    private readonly Dictionary<string, AgentModelChoice> _workingAgentModels =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<FallbackAgentItem> _fallbackItems = [];
    private List<string> _workingFallbacks = [];
    private IReadOnlyList<AgentModelInfo> _currentProviderModels = [];
    private string _activeModelProviderId = "";
    private bool _suppressAgentEvents;

    public bool Saved { get; private set; }

    public SettingsWindow()
    {
        InitializeComponent();
        Icon = App.AppIcon;
        _settings = Settings;

        ColorModeComboBox.ItemsSource = ColorModeOptions;
        ColorModeComboBox.SelectedItem =
            ColorModeOptions.FirstOrDefault(o => o.Mode == _settings.ColorMode)
            ?? ColorModeOptions[0];

        StorageLocationComboBox.ItemsSource = StorageLocationOptions;
        StorageLocationComboBox.SelectedItem =
            StorageLocationOptions.FirstOrDefault(o =>
                o.Location == SettingsStore.CurrentStorageLocation
            ) ?? StorageLocationOptions[0];

        UpdateCheckComboBox.ItemsSource = UpdateCheckOptions;
        UpdateCheckComboBox.SelectedItem =
            UpdateCheckOptions.FirstOrDefault(o => o.Frequency == _settings.UpdateCheckFrequency)
            ?? UpdateCheckOptions[2];

        VersionValueTextBlock.Text = AutoUpdateService.GetDisplayVersion();
        CheckUpdateButton.IsEnabled = !DebugInstanceContext.IsDebugBuild;

        ProxyTextBox.Text = _settings.Proxy;
        DownloadRetryCountUpDown.Value = _settings.DownloadRetryCount;
        DownloadRetryIntervalUpDown.Value = _settings.DownloadRetryInterval;
        LoadPageEndTimeoutUpDown.Value = _settings.LoadPageEndTimeout;
        TryClickCountUpDown.Value = _settings.TryClickCount;
        TryClickIntervalUpDown.Value = _settings.TryClickInterval;
        StartDownloadTimeoutUpDown.Value = _settings.StartDownloadTimeout;
        DownloadTimeoutUpDown.Value = _settings.DownloadTimeout;
        ExternalJavascriptEditorTextBox.Text = _settings.ExternalJavascriptEditor;
        DefaultDownloadDirectoryTextBox.Text = _settings.DefaultDownloadDirectory;
        CustomStoragePathTextBox.Text = _settings.CustomStoragePath ?? "";
        ScheduledTimesTextBox.Text = DownloadSchedulePlanner.FormatTimeList(
            _settings.ScheduledDownloadTimes
        );
        FrequentCheckIntervalUpDown.Value = _settings.FrequentCheckIntervalMinutes;
        RunAtStartupCheckBox.IsChecked = StartupService.IsEnabled;

        UpdateStorageControls();

        // Populate AI Agent state & controls
        FallbackAgentsListBox.ItemsSource = _fallbackItems;
        foreach (var (id, choice) in _settings.AutoFixAgentModels)
            _workingAgentModels[id] = new AgentModelChoice
            {
                Model = choice.Model,
                Effort = choice.Effort,
            };
        _workingFallbacks = [.. _settings.AutoFixFallbackAgents];
        AutoFixTimeoutUpDown.Value = Math.Clamp(_settings.AutoFixTimeoutMinutes, 5, 720);
        AutoFixRepositoryTextBox.Text = _settings.AutoFixRepository;

        AgentCatalogService.RefreshIfChanged();
        ReloadAgentControls(_settings.AutoFixAgentId);

        AgentCatalogService.ModelsUpdated += OnCatalogModelsUpdated;
        AgentCatalogService.Changed += OnCatalogChanged;
        Closed += (_, _) =>
        {
            AgentCatalogService.ModelsUpdated -= OnCatalogModelsUpdated;
            AgentCatalogService.Changed -= OnCatalogChanged;
        };

        _ = AgentCatalogService.RefreshAcpModelsAsync(
            string.IsNullOrWhiteSpace(_settings.AutoFixRepository)
                ? null
                : _settings.AutoFixRepository,
            force: false
        );
    }

    public void SelectAiAgentTab() => SettingsTabControl.SelectedItem = AiAgentTabItem;

    public void SelectGeneralTab() => SettingsTabControl.SelectedItem = GeneralTabItem;

    private string SelectedAgentId =>
        AutoFixAgentComboBox.SelectedItem is AgentPickerOption opt ? opt.Id : "";

    private StorageLocation SelectedStorageLocation =>
        StorageLocationComboBox.SelectedItem is StorageLocationOption opt
            ? opt.Location
            : StorageLocation.UserDirectory;

    private void OnCatalogModelsUpdated()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded)
                return;
            CommitActiveModelSelection();
            PopulateModelsAndEfforts(SelectedAgentId);
        });
    }

    private void OnCatalogChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsLoaded)
                return;
            CommitActiveModelSelection();
            ReloadAgentControls(SelectedAgentId);
        });
    }

    private void ReloadAgentControls(string? desiredProviderId)
    {
        var providers = AgentCatalogService.GetAvailableProviders();
        var normalizedDesired = AgentCatalogService.NormalizeProviderId(desiredProviderId);

        _suppressAgentEvents = true;
        try
        {
            var items = new List<AgentPickerOption> { new("", "Off (disabled)", null) };
            AgentPickerOption? selected = items[0];

            foreach (var p in providers)
            {
                var opt = new AgentPickerOption(p.Id, p.Label, p);
                items.Add(opt);
                if (p.Id.Equals(normalizedDesired, StringComparison.OrdinalIgnoreCase))
                    selected = opt;
            }

            if (normalizedDesired.Length > 0 && ReferenceEquals(selected, items[0]))
            {
                selected = new AgentPickerOption(
                    normalizedDesired,
                    $"{AgentCatalogService.DisplayName(normalizedDesired)} ({normalizedDesired}) (not found)",
                    null
                );
                items.Add(selected);
            }

            AutoFixAgentComboBox.ItemsSource = items;
            AutoFixAgentComboBox.SelectedItem = selected;

            SharedProvidersSummaryTextBlock.Text =
                $"{AgentCatalogService.SummaryText()}\nFolder: {AgentCatalogService.SharedDirectory}";
        }
        finally
        {
            _suppressAgentEvents = false;
        }

        _activeModelProviderId = SelectedAgentId;
        UpdateSelectedAgentDetails();
        PopulateModelsAndEfforts(_activeModelProviderId);
        RebuildFallbackList(providers, _activeModelProviderId);
    }

    private void UpdateSelectedAgentDetails()
    {
        var selected = AutoFixAgentComboBox.SelectedItem as AgentPickerOption;
        var hasAgent = selected is not null && selected.Id.Length > 0;

        AutoFixModelComboBox.IsEnabled = hasAgent;
        AutoFixEffortComboBox.IsEnabled = hasAgent;
        FallbackAgentsListBox.IsEnabled = hasAgent;
        FallbackUpButton.IsEnabled = hasAgent;
        FallbackDownButton.IsEnabled = hasAgent;

        if (!hasAgent)
        {
            AgentStatusTextBlock.Text =
                "Auto-fix is turned off. Failed scheduled rounds will not launch an agent.";
            return;
        }

        if (selected?.Info is { } info)
        {
            if (info.IsAvailable)
            {
                AgentStatusTextBlock.Text = string.IsNullOrWhiteSpace(info.ExecutablePath)
                    ? $"Ready ({info.ModeBadge} via JeekTools runtime)."
                    : $"Ready ({info.ModeBadge}): {info.ExecutablePath}";
            }
            else
            {
                AgentStatusTextBlock.Text =
                    $"Unavailable: {info.UnavailableReason ?? "Not installed or missing configuration."}";
            }
        }
        else
        {
            AgentStatusTextBlock.Text =
                "This provider ID is not currently enabled in JeekTools shared config or T3 Code.";
        }
    }

    private void PopulateModelsAndEfforts(string providerId)
    {
        _suppressAgentEvents = true;
        try
        {
            if (string.IsNullOrWhiteSpace(providerId))
            {
                _currentProviderModels = [];
                var def = new ModelPickerOption(null, DefaultOptionLabel);
                AutoFixModelComboBox.ItemsSource = new[] { def };
                AutoFixModelComboBox.SelectedItem = def;
                AutoFixEffortComboBox.ItemsSource = new[] { def };
                AutoFixEffortComboBox.SelectedItem = def;
                return;
            }

            _currentProviderModels = AgentCatalogService.GetModels(providerId);
            _workingAgentModels.TryGetValue(providerId, out var choice);
            var savedModel = choice?.Model;

            var modelItems = new List<ModelPickerOption> { new(null, DefaultOptionLabel) };
            ModelPickerOption? selectedModelOpt = modelItems[0];

            foreach (var model in _currentProviderModels)
            {
                var label =
                    string.IsNullOrWhiteSpace(model.DisplayName)
                    || string.Equals(model.DisplayName, model.Id, StringComparison.OrdinalIgnoreCase)
                        ? model.Id
                        : $"{model.DisplayName} ({model.Id})";
                var opt = new ModelPickerOption(model.Id, label);
                modelItems.Add(opt);
                if (
                    !string.IsNullOrWhiteSpace(savedModel)
                    && model.Id.Equals(savedModel, StringComparison.OrdinalIgnoreCase)
                )
                    selectedModelOpt = opt;
            }

            if (!string.IsNullOrWhiteSpace(savedModel) && ReferenceEquals(selectedModelOpt, modelItems[0]))
            {
                selectedModelOpt = new ModelPickerOption(savedModel, savedModel);
                modelItems.Add(selectedModelOpt);
            }

            AutoFixModelComboBox.ItemsSource = modelItems;
            AutoFixModelComboBox.SelectedItem = selectedModelOpt;
            AutoFixModelComboBox.Text = selectedModelOpt.DisplayName;

            PopulateEffortsOnly(providerId, savedModel, choice?.Effort);
        }
        finally
        {
            _suppressAgentEvents = false;
        }
    }

    private void PopulateEffortsOnly(string providerId, string? selectedModel, string? savedEffort)
    {
        var efforts = AgentCatalogService.GetEfforts(providerId, _currentProviderModels, selectedModel);
        var effortItems = new List<ModelPickerOption> { new(null, DefaultOptionLabel) };
        ModelPickerOption? selectedOpt = effortItems[0];

        foreach (var effort in efforts)
        {
            var opt = new ModelPickerOption(effort, effort);
            effortItems.Add(opt);
            if (
                !string.IsNullOrWhiteSpace(savedEffort)
                && effort.Equals(savedEffort, StringComparison.OrdinalIgnoreCase)
            )
                selectedOpt = opt;
        }

        if (!string.IsNullOrWhiteSpace(savedEffort) && ReferenceEquals(selectedOpt, effortItems[0]))
        {
            selectedOpt = new ModelPickerOption(savedEffort, savedEffort);
            effortItems.Add(selectedOpt);
        }

        AutoFixEffortComboBox.ItemsSource = effortItems;
        AutoFixEffortComboBox.SelectedItem = selectedOpt;
        AutoFixEffortComboBox.IsEnabled =
            !string.IsNullOrWhiteSpace(providerId) && effortItems.Count > 1;
    }

    private string? ReadSelectedModelFromControl()
    {
        if (AutoFixModelComboBox.SelectedItem is ModelPickerOption opt)
            return opt.Id;

        var raw = (AutoFixModelComboBox.Text ?? "").Trim();
        if (raw.Length == 0 || raw.Equals(DefaultOptionLabel, StringComparison.OrdinalIgnoreCase))
            return null;

        if (AutoFixModelComboBox.ItemsSource is IEnumerable<ModelPickerOption> list)
        {
            foreach (var item in list)
            {
                if (item.DisplayName.Equals(raw, StringComparison.OrdinalIgnoreCase))
                    return item.Id;
            }
        }

        return raw;
    }

    private string? ReadSelectedEffortFromControl() =>
        AutoFixEffortComboBox.SelectedItem is ModelPickerOption opt ? opt.Id : null;

    private void CommitActiveModelSelection()
    {
        if (string.IsNullOrWhiteSpace(_activeModelProviderId))
            return;

        var model = ReadSelectedModelFromControl();
        var effort = ReadSelectedEffortFromControl();
        if (model is null && effort is null)
            _workingAgentModels.Remove(_activeModelProviderId);
        else
            _workingAgentModels[_activeModelProviderId] = new AgentModelChoice
            {
                Model = model,
                Effort = effort,
            };
    }

    private void RebuildFallbackList(
        IReadOnlyList<AgentProviderOption> providers,
        string primaryId
    )
    {
        _suppressAgentEvents = true;
        try
        {
            foreach (var old in _fallbackItems)
                old.PropertyChanged -= OnFallbackItemPropertyChanged;
            _fallbackItems.Clear();

            var byId = providers.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(primaryId))
                seen.Add(primaryId);

            foreach (var fallbackId in _workingFallbacks)
            {
                if (string.IsNullOrWhiteSpace(fallbackId) || !seen.Add(fallbackId))
                    continue;
                var label = byId.TryGetValue(fallbackId, out var p)
                    ? p.Label
                    : $"{AgentCatalogService.DisplayName(fallbackId)} ({fallbackId})";
                var item = new FallbackAgentItem(fallbackId, label, isEnabled: true);
                item.PropertyChanged += OnFallbackItemPropertyChanged;
                _fallbackItems.Add(item);
            }

            foreach (var p in providers)
            {
                if (!seen.Add(p.Id))
                    continue;
                var item = new FallbackAgentItem(p.Id, p.Label, isEnabled: false);
                item.PropertyChanged += OnFallbackItemPropertyChanged;
                _fallbackItems.Add(item);
            }
        }
        finally
        {
            _suppressAgentEvents = false;
        }
    }

    private void OnFallbackItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_suppressAgentEvents)
            CaptureFallbackOrder();
    }

    private void CaptureFallbackOrder() =>
        _workingFallbacks = _fallbackItems.Where(i => i.IsEnabled).Select(i => i.Id).ToList();

    private void FallbackUpButton_Click(object? sender, RoutedEventArgs e) =>
        MoveSelectedFallback(-1);

    private void FallbackDownButton_Click(object? sender, RoutedEventArgs e) =>
        MoveSelectedFallback(1);

    private void MoveSelectedFallback(int delta)
    {
        var index = FallbackAgentsListBox.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _fallbackItems.Count)
            return;

        _fallbackItems.Move(index, target);
        FallbackAgentsListBox.SelectedIndex = target;
        CaptureFallbackOrder();
    }

    private void AutoFixAgentComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressAgentEvents)
            return;

        CommitActiveModelSelection();
        _activeModelProviderId = SelectedAgentId;
        UpdateSelectedAgentDetails();
        PopulateModelsAndEfforts(_activeModelProviderId);
        RebuildFallbackList(AgentCatalogService.GetAvailableProviders(), _activeModelProviderId);
    }

    private void AutoFixModelComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e) =>
        HandleModelChanged();

    private void AutoFixModelComboBox_LostFocus(object? sender, RoutedEventArgs e) =>
        HandleModelChanged();

    private void HandleModelChanged()
    {
        if (_suppressAgentEvents || string.IsNullOrWhiteSpace(_activeModelProviderId))
            return;

        var model = ReadSelectedModelFromControl();
        var currentEffort = ReadSelectedEffortFromControl();
        _suppressAgentEvents = true;
        try
        {
            PopulateEffortsOnly(_activeModelProviderId, model, currentEffort);
        }
        finally
        {
            _suppressAgentEvents = false;
        }

        CommitActiveModelSelection();
    }

    private void AutoFixEffortComboBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_suppressAgentEvents)
            CommitActiveModelSelection();
    }

    private async void RefreshAgentsButton_Click(object? sender, RoutedEventArgs e)
    {
        RefreshAgentsButton.IsEnabled = false;
        try
        {
            CommitActiveModelSelection();
            var selectedId = SelectedAgentId;
            await Task.Run(AgentCatalogService.Reload);
            ReloadAgentControls(selectedId);
            await AgentCatalogService.RefreshAcpModelsAsync(
                string.IsNullOrWhiteSpace(AutoFixRepositoryTextBox.Text)
                    ? null
                    : AutoFixRepositoryTextBox.Text.Trim(),
                force: true
            );
            PopulateModelsAndEfforts(SelectedAgentId);
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to refresh JeekTools agent catalog");
        }
        finally
        {
            RefreshAgentsButton.IsEnabled = true;
        }
    }

    private async void ManageSharedProvidersButton_Click(object? sender, RoutedEventArgs e)
    {
        CommitActiveModelSelection();
        var currentId = SelectedAgentId;
        try
        {
            var (baseline, t3Ids) = AgentCatalogService.GetBaselineForEditor();
            var saved = await AgentConfigDialog.ShowAsync(
                this,
                store: AgentCatalogService.OpenSharedStore(),
                baseline: baseline,
                t3ProviderIds: t3Ids,
                defaultDiscoverT3Acp: true,
                resolveDetectedPath: AgentCatalogService.ResolveDetectedPath,
                strings: AgentConfigStrings.English,
                initialProviderId: string.IsNullOrWhiteSpace(currentId) ? null : currentId
            );
            if (saved)
            {
                await Task.Run(AgentCatalogService.Reload);
                ReloadAgentControls(currentId);
                _ = AgentCatalogService.RefreshAcpModelsAsync(force: true);
            }
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to open JeekTools shared provider config dialog");
            await MessageDialog.ShowErrorAsync(this, "Shared Providers", ex.Message);
        }
    }

    private async void OpenSharedProvidersFolderButton_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var dir = AgentCatalogService.SharedDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            await MessageDialog.ShowWarningAsync(this, Title ?? "Settings", ex.Message);
        }
    }

    private void StorageLocationComboBox_SelectionChanged(
        object? sender,
        SelectionChangedEventArgs e
    ) => UpdateStorageControls();

    private void UpdateStorageControls()
    {
        CustomStoragePathPanel.IsVisible =
            SelectedStorageLocation == StorageLocation.CustomDirectory;
    }

    private async void BrowseEditorButton_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(
            new FilePickerOpenOptions
            {
                Title = "Select External JavaScript Editor",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Executable files") { Patterns = ["*.exe"] },
                    FilePickerFileTypes.All,
                ],
            }
        );
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            ExternalJavascriptEditorTextBox.Text = path;
    }

    private async void BrowseDefaultDownloadDirButton_Click(object? sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync("Select default download directory");
        if (!string.IsNullOrWhiteSpace(path))
            DefaultDownloadDirectoryTextBox.Text = path;
    }

    private async void BrowseStoragePathButton_Click(object? sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync("Select the folder that will hold the Config folder");
        if (!string.IsNullOrWhiteSpace(path))
            CustomStoragePathTextBox.Text = path;
    }

    private async void BrowseAutoFixRepositoryButton_Click(object? sender, RoutedEventArgs e)
    {
        var path = await PickFolderAsync("Select the git checkout the agent fixes and pushes from");
        if (!string.IsNullOrWhiteSpace(path))
            AutoFixRepositoryTextBox.Text = path;
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false }
        );
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private async void OkButton_Click(object? sender, RoutedEventArgs e)
    {
        CommitActiveModelSelection();
        CaptureFallbackOrder();

        _settings.Proxy = ProxyTextBox.Text ?? "";
        _settings.DownloadRetryCount = (int)(DownloadRetryCountUpDown.Value ?? 5);
        _settings.DownloadRetryInterval = (int)(DownloadRetryIntervalUpDown.Value ?? 3);
        _settings.LoadPageEndTimeout = (int)(LoadPageEndTimeoutUpDown.Value ?? 60);
        _settings.TryClickCount = (int)(TryClickCountUpDown.Value ?? 10);
        _settings.TryClickInterval = (int)(TryClickIntervalUpDown.Value ?? 1);
        _settings.StartDownloadTimeout = (int)(StartDownloadTimeoutUpDown.Value ?? 60);
        _settings.DownloadTimeout = (int)(DownloadTimeoutUpDown.Value ?? 900);
        _settings.ExternalJavascriptEditor = ExternalJavascriptEditorTextBox.Text ?? "";
        _settings.DefaultDownloadDirectory = DefaultDownloadDirectoryTextBox.Text ?? "";
        _settings.UpdateCheckFrequency =
            (UpdateCheckComboBox.SelectedItem as UpdateCheckOption)?.Frequency
            ?? UpdateCheckFrequency.Daily;

        _settings.AutoFixAgentId = SelectedAgentId;
        _settings.AutoFixAgentModels = SettingsService.NormalizeAgentModels(_workingAgentModels);
        _settings.AutoFixFallbackAgents = SettingsService.NormalizeFallbackAgents(
            _workingFallbacks,
            _settings.AutoFixAgentId
        );
        _settings.AutoFixTimeoutMinutes = (int)(AutoFixTimeoutUpDown.Value ?? 120);
        _settings.AutoFixRepository = (AutoFixRepositoryTextBox.Text ?? "").Trim();

        if (
            !DownloadSchedulePlanner.TryParseTimeList(
                ScheduledTimesTextBox.Text ?? "",
                out var scheduledTimes,
                out var badTime
            )
        )
        {
            SelectGeneralTab();
            await MessageDialog.ShowWarningAsync(
                this,
                "Download all at",
                $"'{badTime}' is not a time of day. Use 24-hour HH:mm, separated by spaces, commas or semicolons."
            );
            ScheduledTimesTextBox.Focus();
            return;
        }

        ScheduledTimesTextBox.Text = DownloadSchedulePlanner.FormatTimeList(scheduledTimes);
        _settings.ScheduledDownloadTimes = scheduledTimes;
        _settings.FrequentCheckIntervalMinutes = (int)(FrequentCheckIntervalUpDown.Value ?? 10);

        var wantStartup = RunAtStartupCheckBox.IsChecked == true;
        if (
            wantStartup != StartupService.IsEnabled
            && !StartupService.Apply(wantStartup, out var startupError)
        )
        {
            await MessageDialog.ShowWarningAsync(
                this,
                "Start with Windows",
                $"Could not update the startup entry: {startupError}"
            );
            return;
        }

        _settings.RunAtStartup = StartupService.IsEnabled;

        if (!await ApplyStorageLocationAsync())
            return;

        var colorMode =
            (ColorModeComboBox.SelectedItem as ColorModeOption)?.Mode ?? AppColorMode.System;
        _settings.ColorMode = colorMode;

        await Task.Run(() => SettingsStore.SaveIfChanged());
        App.ApplyTheme(Settings.ColorMode);

        Saved = true;
        Close();
    }

    private async Task<bool> ApplyStorageLocationAsync()
    {
        var currentLocation = SettingsStore.CurrentStorageLocation;
        var currentCustomPath = _settings.CustomStoragePath;
        var newLocation = SelectedStorageLocation;
        var newCustomPath = (CustomStoragePathTextBox.Text ?? "").Trim();

        if (newLocation == StorageLocation.CustomDirectory && newCustomPath.Length == 0)
        {
            SelectGeneralTab();
            await MessageDialog.ShowWarningAsync(
                this,
                "Settings storage",
                "Choose a folder for the custom storage location."
            );
            return false;
        }

        var sourceRoot = SettingsService.ResolveConfigRoot(currentLocation, currentCustomPath);
        var destRoot = SettingsService.ResolveConfigRoot(
            newLocation,
            newLocation == StorageLocation.CustomDirectory ? newCustomPath : null
        );

        if (string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase))
        {
            _settings.StorageLocation = newLocation;
            _settings.CustomStoragePath =
                newLocation == StorageLocation.CustomDirectory ? newCustomPath : null;
            return true;
        }

        var mustMove = currentLocation == StorageLocation.ProgramDirectory;
        var prompt = mustMove
            ? $"Move the existing settings from\n{sourceRoot}\nto\n{destRoot}?\n\n"
                + "Leaving portable mode requires moving the folder; otherwise the app switches back to portable on the next start."
            : $"Move the existing settings from\n{sourceRoot}\nto\n{destRoot}?\n\n"
                + "Choose No to leave the files in place and just use the new location.";

        var answer = mustMove
            ? await MessageDialog.ShowOkCancelAsync(this, "Settings storage", prompt)
            : await MessageDialog.ShowYesNoCancelAsync(this, "Settings storage", prompt);

        if (answer == MessageDialogResult.Cancel)
            return false;

        var move = answer is MessageDialogResult.Yes or MessageDialogResult.Ok;
        if (move)
        {
            try
            {
                SettingsService.MoveConfigRoot(sourceRoot, destRoot);
                if (
                    currentLocation == StorageLocation.ProgramDirectory
                    && !SettingsService.TryDeleteProgramConfig(out var error)
                )
                {
                    Log.ZLogWarning($"Could not remove the portable Config folder: {error}");
                }
            }
            catch (Exception ex)
            {
                Log.ZLogError(ex, $"Failed to move the Config folder");
                await MessageDialog.ShowErrorAsync(
                    this,
                    "Settings storage",
                    $"Could not move the settings folder:\n{ex.Message}"
                );
                return false;
            }
        }

        _settings.StorageLocation = newLocation;
        _settings.CustomStoragePath =
            newLocation == StorageLocation.CustomDirectory ? newCustomPath : null;

        if (newLocation == StorageLocation.ProgramDirectory)
            Directory.CreateDirectory(destRoot);

        ConfigChangeMonitor.Watch(
            destRoot,
            SettingsService.MachineConfigRoot,
            SoftwareManager.WatchedTemplateFolder
        );
        return true;
    }

    private async void CheckUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            var outcome = await AutoUpdateService.HasUpdateAsync();
            switch (outcome)
            {
                case UpdateCheckOutcome.UpToDate:
                    await MessageDialog.ShowInfoAsync(
                        this,
                        "Check for updates",
                        "You are running the latest version."
                    );
                    return;
                case UpdateCheckOutcome.Failed:
                    await MessageDialog.ShowWarningAsync(
                        this,
                        "Check for updates",
                        $"Could not check for updates: {AutoUpdateService.FailureReason}"
                    );
                    return;
            }

            var install = await MessageDialog.ShowYesNoAsync(
                this,
                "Check for updates",
                $"Version {AutoUpdateService.RemoteCommitCount} is available "
                    + $"(current: {AutoUpdateService.LocalCommitCount}).\n\n"
                    + "Download and install it now? The app will restart."
            );
            if (!install)
                return;

            var staged = await AutoUpdateService.DownloadAndStageAsync();
            if (staged is null || !AutoUpdateService.LaunchInstall(staged))
            {
                await MessageDialog.ShowErrorAsync(
                    this,
                    "Check for updates",
                    $"Could not download the update: {AutoUpdateService.FailureReason}"
                );
                return;
            }

            MainWindow.Current?.ExitApplication();
        }
        finally
        {
            CheckUpdateButton.IsEnabled = !DebugInstanceContext.IsDebugBuild;
        }
    }

    private void CancelButton_Click(object? sender, RoutedEventArgs e) => Close();
}
