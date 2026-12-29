using System.Diagnostics;
using JeekTools;
using JeekTools.Agents;
using Microsoft.Extensions.Logging;
using SoftwareCrawler.Models;
using SoftwareCrawler.Services;
using ZLogger;

namespace SoftwareCrawler;

public partial class SettingsForm : Form
{
    private static readonly ILogger Log = LogManager.CreateLogger(nameof(SettingsForm));
    private const string DefaultOptionLabel = "(Default)";

    private readonly AppSettings _settings;

    private sealed record ColorModeOption(string DisplayName, SystemColorMode Mode);

    private sealed record StorageLocationOption(string DisplayName, StorageLocation Location);

    private sealed record UpdateCheckOption(string DisplayName, UpdateCheckFrequency Frequency);

    private sealed record AgentPickerOption(string Id, string DisplayName, AgentProviderOption? Info)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record ModelPickerOption(string? Id, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private sealed record FallbackProviderItem(string Id, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }

    private static readonly ColorModeOption[] ColorModeOptions =
    [
        new("Follow system", SystemColorMode.System),
        new("Dark", SystemColorMode.Dark),
        new("Light", SystemColorMode.Classic),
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

    private readonly TabControl _settingsTabControl;
    private readonly TabPage _generalTabPage;
    private readonly TabPage _aiAgentTabPage;
    private readonly Button _refreshAgentsButton;
    private readonly Label _agentStatusLabel;
    private readonly ComboBox _agentModelComboBox;
    private readonly ComboBox _agentEffortComboBox;
    private readonly CheckedListBox _fallbackAgentsListBox;
    private readonly Button _fallbackUpButton;
    private readonly Button _fallbackDownButton;
    private readonly NumericUpDown _autoFixTimeoutNumericUpDown;
    private readonly Label _sharedProvidersSummaryLabel;
    private readonly Button _manageSharedProvidersButton;
    private readonly Button _openSharedProvidersFolderButton;

    private readonly Dictionary<string, AgentModelChoice> _workingAgentModels =
        new(StringComparer.OrdinalIgnoreCase);
    private List<string> _workingFallbacks = [];
    private IReadOnlyList<AgentModelInfo> _currentProviderModels = [];
    private string _activeModelProviderId = "";
    private bool _suppressAgentEvents;

    public SettingsForm()
    {
        InitializeComponent();
        _settings = Settings;

        // Build two-tab layout (General + AI Agent) with a persistent footer bar.
        SuspendLayout();
        AutoSize = false;
        MinimumSize = new Size(680, 600);
        ClientSize = new Size(720, 670);

        Controls.Remove(rootTableLayoutPanel);
        rootTableLayoutPanel.Controls.Remove(autoFixAgentLabel);
        rootTableLayoutPanel.Controls.Remove(autoFixAgentComboBox);
        rootTableLayoutPanel.Controls.Remove(autoFixRepositoryLabel);
        rootTableLayoutPanel.Controls.Remove(autoFixRepositoryFlowLayoutPanel);
        rootTableLayoutPanel.Controls.Remove(toolButtonFlowLayoutPanel);

        // Collapse the two removed AutoFix rows and old footer row so General has no empty gaps.
        if (rootTableLayoutPanel.RowStyles.Count > 19)
        {
            rootTableLayoutPanel.RowStyles[15] = new RowStyle(SizeType.Absolute, 0);
            rootTableLayoutPanel.RowStyles[16] = new RowStyle(SizeType.Absolute, 0);
            rootTableLayoutPanel.RowStyles[19] = new RowStyle(SizeType.Absolute, 0);
        }

        rootTableLayoutPanel.Dock = DockStyle.Top;

        _generalTabPage = new TabPage("General")
        {
            Name = "generalTabPage",
            AutoScroll = true,
            Padding = new Padding(4),
        };
        _generalTabPage.Controls.Add(rootTableLayoutPanel);

        _aiAgentTabPage = new TabPage("AI Agent")
        {
            Name = "aiAgentTabPage",
            AutoScroll = true,
            Padding = new Padding(10),
        };

        var aiLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2,
            Name = "aiAgentTableLayoutPanel",
        };
        aiLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        aiLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        var aiRow = 0;

        // Row 0: Primary agent + Refresh
        var agentRowPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            Margin = new Padding(0, 2, 0, 2),
        };
        agentRowPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        agentRowPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        autoFixAgentComboBox.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        autoFixAgentComboBox.Dock = DockStyle.Fill;
        autoFixAgentComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
        autoFixAgentComboBox.SelectedIndexChanged += autoFixAgentComboBox_SelectedIndexChanged;

        _refreshAgentsButton = new Button
        {
            Name = "refreshAgentsButton",
            Text = "Refresh",
            AutoSize = true,
            UseVisualStyleBackColor = true,
            Margin = new Padding(6, 0, 0, 0),
        };
        _refreshAgentsButton.Click += refreshAgentsButton_Click;

        agentRowPanel.Controls.Add(autoFixAgentComboBox, 0, 0);
        agentRowPanel.Controls.Add(_refreshAgentsButton, 1, 0);
        AddAiRow(aiLayout, ref aiRow, "Primary agent", agentRowPanel);

        // Row 1: Provider status hint
        _agentStatusLabel = new Label
        {
            Name = "agentStatusLabel",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            MaximumSize = new Size(480, 0),
            Margin = new Padding(3, 0, 3, 6),
        };
        aiLayout.Controls.Add(_agentStatusLabel, 1, aiRow++);

        // Row 2: Model
        _agentModelComboBox = new ComboBox
        {
            Name = "autoFixModelComboBox",
            Dock = DockStyle.Fill,
            DropDownStyle = ComboBoxStyle.DropDown,
            FormattingEnabled = true,
            Margin = new Padding(3, 3, 3, 3),
        };
        _agentModelComboBox.SelectedIndexChanged += agentModelComboBox_Changed;
        _agentModelComboBox.Leave += agentModelComboBox_Changed;
        AddAiRow(aiLayout, ref aiRow, "Model", _agentModelComboBox);

        // Row 3: Reasoning effort
        _agentEffortComboBox = new ComboBox
        {
            Name = "autoFixEffortComboBox",
            Anchor = AnchorStyles.Left,
            Width = 200,
            DropDownStyle = ComboBoxStyle.DropDownList,
            FormattingEnabled = true,
            Margin = new Padding(3, 3, 3, 3),
        };
        _agentEffortComboBox.SelectedIndexChanged += agentEffortComboBox_SelectedIndexChanged;
        AddAiRow(aiLayout, ref aiRow, "Reasoning effort", _agentEffortComboBox);

        // Row 4: Fallback agents (check + reorder)
        var fallbackPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            Margin = new Padding(3, 3, 3, 3),
        };
        fallbackPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        fallbackPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        _fallbackAgentsListBox = new CheckedListBox
        {
            Name = "autoFixFallbackAgentsListBox",
            Dock = DockStyle.Fill,
            CheckOnClick = true,
            IntegralHeight = false,
            Height = 110,
        };
        _fallbackAgentsListBox.ItemCheck += fallbackAgentsListBox_ItemCheck;

        var fallbackButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            Margin = new Padding(6, 0, 0, 0),
        };
        _fallbackUpButton = new Button
        {
            Name = "fallbackUpButton",
            Text = "Up",
            Width = 64,
            UseVisualStyleBackColor = true,
        };
        _fallbackUpButton.Click += (_, _) => MoveSelectedFallback(-1);

        _fallbackDownButton = new Button
        {
            Name = "fallbackDownButton",
            Text = "Down",
            Width = 64,
            UseVisualStyleBackColor = true,
        };
        _fallbackDownButton.Click += (_, _) => MoveSelectedFallback(1);
        fallbackButtons.Controls.AddRange([_fallbackUpButton, _fallbackDownButton]);

        fallbackPanel.Controls.Add(_fallbackAgentsListBox, 0, 0);
        fallbackPanel.Controls.Add(fallbackButtons, 1, 0);
        AddAiRow(aiLayout, ref aiRow, "Fallback order", fallbackPanel);

        // Row 5: Session timeout
        var timeoutFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Margin = new Padding(3, 3, 3, 3),
        };
        _autoFixTimeoutNumericUpDown = new NumericUpDown
        {
            Name = "autoFixTimeoutNumericUpDown",
            Minimum = 5,
            Maximum = 720,
            Width = 80,
        };
        timeoutFlow.Controls.Add(_autoFixTimeoutNumericUpDown);
        timeoutFlow.Controls.Add(
            new Label
            {
                AutoSize = true,
                Text = "minutes (5–720)",
                Margin = new Padding(6, 5, 0, 0),
            }
        );
        AddAiRow(aiLayout, ref aiRow, "Session timeout", timeoutFlow);

        // Row 6: Repository to fix in
        autoFixRepositoryFlowLayoutPanel.Margin = new Padding(3, 3, 3, 3);
        AddAiRow(aiLayout, ref aiRow, "Repository to fix in", autoFixRepositoryFlowLayoutPanel);

        // Row 7: Shared JeekTools Providers management
        var sharedGroup = new GroupBox
        {
            Name = "sharedProvidersGroupBox",
            Text = "Shared JeekTools Providers",
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(10, 8, 10, 10),
            Margin = new Padding(0, 10, 0, 4),
        };
        var sharedTable = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
        };
        _sharedProvidersSummaryLabel = new Label
        {
            Name = "sharedProvidersSummaryLabel",
            AutoSize = true,
            MaximumSize = new Size(580, 0),
            Margin = new Padding(0, 0, 0, 6),
        };
        var sharedButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = true,
            Margin = Padding.Empty,
        };
        _manageSharedProvidersButton = new Button
        {
            Name = "manageSharedProvidersButton",
            Text = "Manage Shared Providers...",
            AutoSize = true,
            UseVisualStyleBackColor = true,
            Margin = new Padding(0, 0, 8, 0),
        };
        _manageSharedProvidersButton.Click += manageSharedProvidersButton_Click;

        _openSharedProvidersFolderButton = new Button
        {
            Name = "openSharedProvidersFolderButton",
            Text = "Open Shared Folder",
            AutoSize = true,
            UseVisualStyleBackColor = true,
        };
        _openSharedProvidersFolderButton.Click += openSharedProvidersFolderButton_Click;

        sharedButtons.Controls.AddRange([_manageSharedProvidersButton, _openSharedProvidersFolderButton]);
        sharedTable.Controls.Add(_sharedProvidersSummaryLabel, 0, 0);
        sharedTable.Controls.Add(sharedButtons, 0, 1);
        sharedGroup.Controls.Add(sharedTable);

        aiLayout.Controls.Add(sharedGroup, 0, aiRow);
        aiLayout.SetColumnSpan(sharedGroup, 2);

        _aiAgentTabPage.Controls.Add(aiLayout);

        _settingsTabControl = new TabControl
        {
            Name = "settingsTabControl",
            Dock = DockStyle.Fill,
            Margin = new Padding(8, 8, 8, 4),
        };
        _settingsTabControl.TabPages.Add(_generalTabPage);
        _settingsTabControl.TabPages.Add(_aiAgentTabPage);

        var shell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(8),
        };
        shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        shell.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        toolButtonFlowLayoutPanel.Anchor = AnchorStyles.Right;
        toolButtonFlowLayoutPanel.Margin = new Padding(0, 8, 0, 0);

        shell.Controls.Add(_settingsTabControl, 0, 0);
        shell.Controls.Add(toolButtonFlowLayoutPanel, 0, 1);
        Controls.Add(shell);

        AcceptButton = okButton;
        CancelButton = cancelButton;
        ResumeLayout(true);

        // Populate general settings controls
        colorModeComboBox.DisplayMember = nameof(ColorModeOption.DisplayName);
        colorModeComboBox.ValueMember = nameof(ColorModeOption.Mode);
        colorModeComboBox.DataSource = ColorModeOptions;
        colorModeComboBox.SelectedValue = _settings.ColorMode;

        storageLocationComboBox.DisplayMember = nameof(StorageLocationOption.DisplayName);
        storageLocationComboBox.ValueMember = nameof(StorageLocationOption.Location);
        storageLocationComboBox.DataSource = StorageLocationOptions;
        storageLocationComboBox.SelectedValue = SettingsStore.CurrentStorageLocation;

        updateCheckComboBox.DisplayMember = nameof(UpdateCheckOption.DisplayName);
        updateCheckComboBox.ValueMember = nameof(UpdateCheckOption.Frequency);
        updateCheckComboBox.DataSource = UpdateCheckOptions;
        updateCheckComboBox.SelectedValue = _settings.UpdateCheckFrequency;

        versionValueLabel.Text = AutoUpdateService.GetDisplayVersion();
        checkUpdateButton.Enabled = !DebugInstanceContext.IsDebugBuild;

        proxyTextBox.Text = _settings.Proxy;
        downloadRetryCountNumericUpDown.Value = _settings.DownloadRetryCount;
        downloadRetryIntervalNumericUpDown.Value = _settings.DownloadRetryInterval;
        loadPageEndTimeoutNumericUpDown.Value = _settings.LoadPageEndTimeout;
        tryClickCountNumericUpDown.Value = _settings.TryClickCount;
        tryClickIntervalNumericUpDown.Value = _settings.TryClickInterval;
        startDownloadTimeoutNumericUpDown.Value = _settings.StartDownloadTimeout;
        downloadTimeoutNumericUpDown.Value = _settings.DownloadTimeout;
        externalJavascriptEditorTextBox.Text = _settings.ExternalJavascriptEditor;
        defaultDownloadDirectoryTextBox.Text = _settings.DefaultDownloadDirectory;
        customStoragePathTextBox.Text = _settings.CustomStoragePath ?? "";
        scheduledTimesTextBox.Text = DownloadSchedulePlanner.FormatTimeList(
            _settings.ScheduledDownloadTimes
        );
        frequentCheckIntervalNumericUpDown.Value = _settings.FrequentCheckIntervalMinutes;
        runAtStartupCheckBox.Checked = StartupService.IsEnabled;

        UpdateStorageControls();

        // Populate AI Agent working state & controls
        foreach (var (id, choice) in _settings.AutoFixAgentModels)
            _workingAgentModels[id] = new AgentModelChoice
            {
                Model = choice.Model,
                Effort = choice.Effort,
            };
        _workingFallbacks = [.. _settings.AutoFixFallbackAgents];
        _autoFixTimeoutNumericUpDown.Value = Math.Clamp(_settings.AutoFixTimeoutMinutes, 5, 720);
        autoFixRepositoryTextBox.Text = _settings.AutoFixRepository;

        AgentCatalogService.RefreshIfChanged();
        ReloadAgentControls(_settings.AutoFixAgentId);

        AgentCatalogService.ModelsUpdated += OnCatalogModelsUpdated;
        AgentCatalogService.Changed += OnCatalogChanged;
        FormClosed += (_, _) =>
        {
            AgentCatalogService.ModelsUpdated -= OnCatalogModelsUpdated;
            AgentCatalogService.Changed -= OnCatalogChanged;
        };

        // Kick off non-blocking ACP model cache discovery so ACP providers like Nexus Antigravity
        // populate their live model and reasoning-effort options automatically.
        _ = AgentCatalogService.RefreshAcpModelsAsync(
            string.IsNullOrWhiteSpace(_settings.AutoFixRepository)
                ? null
                : _settings.AutoFixRepository,
            force: false
        );
    }

    public void SelectAiAgentTab() => _settingsTabControl.SelectedTab = _aiAgentTabPage;

    public void SelectGeneralTab() => _settingsTabControl.SelectedTab = _generalTabPage;

    private static void AddAiRow(TableLayoutPanel table, ref int row, string labelText, Control control)
    {
        table.Controls.Add(
            new Label
            {
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Text = labelText,
                Margin = new Padding(0, 6, 10, 4),
            },
            0,
            row
        );
        table.Controls.Add(control, 1, row);
        row++;
    }

    private string SelectedAgentId =>
        autoFixAgentComboBox.SelectedItem is AgentPickerOption opt ? opt.Id : "";

    private void OnCatalogModelsUpdated()
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed)
                    return;
                CommitActiveModelSelection();
                PopulateModelsAndEfforts(SelectedAgentId);
            });
        }
        catch (ObjectDisposedException)
        {
            // Form closed mid-refresh.
        }
    }

    private void OnCatalogChanged()
    {
        if (IsDisposed || !IsHandleCreated)
            return;

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed)
                    return;
                CommitActiveModelSelection();
                ReloadAgentControls(SelectedAgentId);
            });
        }
        catch (ObjectDisposedException)
        {
            // Form closed mid-refresh.
        }
    }

    private void ReloadAgentControls(string? desiredProviderId)
    {
        var providers = AgentCatalogService.GetAvailableProviders();
        var normalizedDesired = AgentCatalogService.NormalizeProviderId(desiredProviderId);

        _suppressAgentEvents = true;
        try
        {
            autoFixAgentComboBox.BeginUpdate();
            autoFixAgentComboBox.Items.Clear();
            autoFixAgentComboBox.Items.Add(new AgentPickerOption("", "Off (disabled)", null));

            var selectedIndex = 0;
            foreach (var p in providers)
            {
                var idx = autoFixAgentComboBox.Items.Add(new AgentPickerOption(p.Id, p.Label, p));
                if (p.Id.Equals(normalizedDesired, StringComparison.OrdinalIgnoreCase))
                    selectedIndex = idx;
            }

            if (normalizedDesired.Length > 0 && selectedIndex == 0)
            {
                selectedIndex = autoFixAgentComboBox.Items.Add(
                    new AgentPickerOption(
                        normalizedDesired,
                        $"{AgentCatalogService.DisplayName(normalizedDesired)} ({normalizedDesired}) (not found)",
                        null
                    )
                );
            }

            autoFixAgentComboBox.SelectedIndex = selectedIndex;
            autoFixAgentComboBox.EndUpdate();

            _sharedProvidersSummaryLabel.Text =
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
        var selected = autoFixAgentComboBox.SelectedItem as AgentPickerOption;
        var hasAgent = selected is not null && selected.Id.Length > 0;

        _agentModelComboBox.Enabled = hasAgent;
        _agentEffortComboBox.Enabled = hasAgent;
        _fallbackAgentsListBox.Enabled = hasAgent;
        _fallbackUpButton.Enabled = hasAgent;
        _fallbackDownButton.Enabled = hasAgent;

        if (!hasAgent)
        {
            _agentStatusLabel.Text = "Auto-fix is turned off. Failed scheduled rounds will not launch an agent.";
            return;
        }

        if (selected?.Info is { } info)
        {
            if (info.IsAvailable)
            {
                _agentStatusLabel.Text = string.IsNullOrWhiteSpace(info.ExecutablePath)
                    ? $"Ready ({info.ModeBadge} via JeekTools runtime)."
                    : $"Ready ({info.ModeBadge}): {info.ExecutablePath}";
            }
            else
            {
                _agentStatusLabel.Text =
                    $"Unavailable: {info.UnavailableReason ?? "Not installed or missing configuration."}";
            }
        }
        else
        {
            _agentStatusLabel.Text =
                "This provider ID is not currently enabled in JeekTools shared config or T3 Code.";
        }
    }

    private void PopulateModelsAndEfforts(string providerId)
    {
        _suppressAgentEvents = true;
        try
        {
            _agentModelComboBox.Items.Clear();
            _agentEffortComboBox.Items.Clear();

            if (string.IsNullOrWhiteSpace(providerId))
            {
                _currentProviderModels = [];
                _agentModelComboBox.Items.Add(new ModelPickerOption(null, DefaultOptionLabel));
                _agentModelComboBox.SelectedIndex = 0;
                _agentEffortComboBox.Items.Add(new ModelPickerOption(null, DefaultOptionLabel));
                _agentEffortComboBox.SelectedIndex = 0;
                return;
            }

            _currentProviderModels = AgentCatalogService.GetModels(providerId);
            _workingAgentModels.TryGetValue(providerId, out var choice);
            var savedModel = choice?.Model;

            _agentModelComboBox.Items.Add(new ModelPickerOption(null, DefaultOptionLabel));
            var selectedModelIndex = 0;
            foreach (var model in _currentProviderModels)
            {
                var label =
                    string.IsNullOrWhiteSpace(model.DisplayName)
                    || string.Equals(model.DisplayName, model.Id, StringComparison.OrdinalIgnoreCase)
                        ? model.Id
                        : $"{model.DisplayName} ({model.Id})";
                var idx = _agentModelComboBox.Items.Add(new ModelPickerOption(model.Id, label));
                if (
                    !string.IsNullOrWhiteSpace(savedModel)
                    && model.Id.Equals(savedModel, StringComparison.OrdinalIgnoreCase)
                )
                    selectedModelIndex = idx;
            }

            if (!string.IsNullOrWhiteSpace(savedModel) && selectedModelIndex == 0)
            {
                selectedModelIndex = _agentModelComboBox.Items.Add(
                    new ModelPickerOption(savedModel, savedModel)
                );
            }

            _agentModelComboBox.SelectedIndex = selectedModelIndex;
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

        _agentEffortComboBox.Items.Clear();
        _agentEffortComboBox.Items.Add(new ModelPickerOption(null, DefaultOptionLabel));

        var selectedEffortIndex = 0;
        foreach (var effort in efforts)
        {
            var idx = _agentEffortComboBox.Items.Add(new ModelPickerOption(effort, effort));
            if (
                !string.IsNullOrWhiteSpace(savedEffort)
                && effort.Equals(savedEffort, StringComparison.OrdinalIgnoreCase)
            )
                selectedEffortIndex = idx;
        }

        if (!string.IsNullOrWhiteSpace(savedEffort) && selectedEffortIndex == 0)
        {
            selectedEffortIndex = _agentEffortComboBox.Items.Add(
                new ModelPickerOption(savedEffort, savedEffort)
            );
        }

        _agentEffortComboBox.SelectedIndex = selectedEffortIndex;
        _agentEffortComboBox.Enabled =
            !string.IsNullOrWhiteSpace(providerId) && _agentEffortComboBox.Items.Count > 1;
    }

    private string? ReadSelectedModelFromControl()
    {
        if (_agentModelComboBox.SelectedItem is ModelPickerOption opt)
            return opt.Id;

        var raw = _agentModelComboBox.Text.Trim();
        if (raw.Length == 0 || raw.Equals(DefaultOptionLabel, StringComparison.OrdinalIgnoreCase))
            return null;

        // If user left the display label of a known model intact, map back to its ID.
        foreach (var item in _agentModelComboBox.Items.OfType<ModelPickerOption>())
        {
            if (item.DisplayName.Equals(raw, StringComparison.OrdinalIgnoreCase))
                return item.Id;
        }

        return raw;
    }

    private string? ReadSelectedEffortFromControl() =>
        _agentEffortComboBox.SelectedItem is ModelPickerOption opt ? opt.Id : null;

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
            var byId = providers.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<(string Id, string Label, bool Checked)>();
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
                ordered.Add((fallbackId, label, true));
            }

            foreach (var p in providers)
            {
                if (seen.Add(p.Id))
                    ordered.Add((p.Id, p.Label, false));
            }

            _fallbackAgentsListBox.BeginUpdate();
            _fallbackAgentsListBox.Items.Clear();
            foreach (var entry in ordered)
            {
                var idx = _fallbackAgentsListBox.Items.Add(
                    new FallbackProviderItem(entry.Id, entry.Label)
                );
                _fallbackAgentsListBox.SetItemChecked(idx, entry.Checked);
            }
            _fallbackAgentsListBox.EndUpdate();
        }
        finally
        {
            _suppressAgentEvents = false;
        }
    }

    private void CaptureFallbackOrder(int? pendingIndex = null, CheckState? pendingState = null)
    {
        var list = new List<string>();
        for (var i = 0; i < _fallbackAgentsListBox.Items.Count; i++)
        {
            var isChecked =
                pendingIndex == i
                    ? pendingState == CheckState.Checked
                    : _fallbackAgentsListBox.GetItemChecked(i);
            if (isChecked && _fallbackAgentsListBox.Items[i] is FallbackProviderItem item)
                list.Add(item.Id);
        }

        _workingFallbacks = list;
    }

    private void MoveSelectedFallback(int delta)
    {
        var index = _fallbackAgentsListBox.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _fallbackAgentsListBox.Items.Count)
            return;

        _suppressAgentEvents = true;
        try
        {
            var item = _fallbackAgentsListBox.Items[index];
            var isChecked = _fallbackAgentsListBox.GetItemChecked(index);
            _fallbackAgentsListBox.Items.RemoveAt(index);
            _fallbackAgentsListBox.Items.Insert(target, item);
            _fallbackAgentsListBox.SetItemChecked(target, isChecked);
            _fallbackAgentsListBox.SelectedIndex = target;
        }
        finally
        {
            _suppressAgentEvents = false;
        }

        CaptureFallbackOrder();
    }

    private void autoFixAgentComboBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressAgentEvents)
            return;

        CommitActiveModelSelection();
        _activeModelProviderId = SelectedAgentId;
        UpdateSelectedAgentDetails();
        PopulateModelsAndEfforts(_activeModelProviderId);
        RebuildFallbackList(AgentCatalogService.GetAvailableProviders(), _activeModelProviderId);
    }

    private void agentModelComboBox_Changed(object? sender, EventArgs e)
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

    private void agentEffortComboBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressAgentEvents)
            return;
        CommitActiveModelSelection();
    }

    private void fallbackAgentsListBox_ItemCheck(object? sender, ItemCheckEventArgs e)
    {
        if (_suppressAgentEvents)
            return;
        CaptureFallbackOrder(e.Index, e.NewValue);
    }

    private async void refreshAgentsButton_Click(object? sender, EventArgs e)
    {
        _refreshAgentsButton.Enabled = false;
        try
        {
            CommitActiveModelSelection();
            var selectedId = SelectedAgentId;
            await Task.Run(() => AgentCatalogService.Reload());
            ReloadAgentControls(selectedId);
            await AgentCatalogService.RefreshAcpModelsAsync(
                string.IsNullOrWhiteSpace(autoFixRepositoryTextBox.Text)
                    ? null
                    : autoFixRepositoryTextBox.Text.Trim(),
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
            if (!IsDisposed)
                _refreshAgentsButton.Enabled = true;
        }
    }

    private void manageSharedProvidersButton_Click(object? sender, EventArgs e)
    {
        CommitActiveModelSelection();
        var currentId = SelectedAgentId;
        using var dialog = new AgentProvidersForm(
            string.IsNullOrWhiteSpace(currentId) ? null : currentId
        );
        if (dialog.ShowDialog(this) == DialogResult.OK)
            ReloadAgentControls(currentId);
    }

    private void openSharedProvidersFolderButton_Click(object? sender, EventArgs e)
    {
        try
        {
            var dir = AgentCatalogService.SharedDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private StorageLocation SelectedStorageLocation =>
        (StorageLocation)storageLocationComboBox.SelectedValue!;

    private void UpdateStorageControls()
    {
        var isCustom = SelectedStorageLocation == StorageLocation.CustomDirectory;
        customStoragePathTextBox.Visible = isCustom;
        browseStoragePathButton.Visible = isCustom;
    }

    private void storageLocationComboBox_SelectedIndexChanged(object sender, EventArgs e) =>
        UpdateStorageControls();

    private void browseAutoFixRepositoryButton_Click(object sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Select the git checkout the agent fixes and pushes from",
            UseDescriptionForTitle = true,
            SelectedPath = autoFixRepositoryTextBox.Text,
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
            autoFixRepositoryTextBox.Text = dialog.SelectedPath;
    }

    private void browseStoragePathButton_Click(object sender, EventArgs e)
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Select the folder that will hold the Config folder",
            UseDescriptionForTitle = true,
            SelectedPath = customStoragePathTextBox.Text,
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
            customStoragePathTextBox.Text = dialog.SelectedPath;
    }

    private async void okButton_Click(object sender, EventArgs e)
    {
        CommitActiveModelSelection();
        CaptureFallbackOrder();

        // Save control values to settings
        _settings.Proxy = proxyTextBox.Text;
        _settings.DownloadRetryCount = (int)downloadRetryCountNumericUpDown.Value;
        _settings.DownloadRetryInterval = (int)downloadRetryIntervalNumericUpDown.Value;
        _settings.LoadPageEndTimeout = (int)loadPageEndTimeoutNumericUpDown.Value;
        _settings.TryClickCount = (int)tryClickCountNumericUpDown.Value;
        _settings.TryClickInterval = (int)tryClickIntervalNumericUpDown.Value;
        _settings.StartDownloadTimeout = (int)startDownloadTimeoutNumericUpDown.Value;
        _settings.DownloadTimeout = (int)downloadTimeoutNumericUpDown.Value;
        _settings.ExternalJavascriptEditor = externalJavascriptEditorTextBox.Text;
        _settings.DefaultDownloadDirectory = defaultDownloadDirectoryTextBox.Text;
        _settings.UpdateCheckFrequency = (UpdateCheckFrequency)updateCheckComboBox.SelectedValue!;

        _settings.AutoFixAgentId = SelectedAgentId;
        _settings.AutoFixAgentModels = SettingsService.NormalizeAgentModels(_workingAgentModels);
        _settings.AutoFixFallbackAgents = SettingsService.NormalizeFallbackAgents(
            _workingFallbacks,
            _settings.AutoFixAgentId
        );
        _settings.AutoFixTimeoutMinutes = (int)_autoFixTimeoutNumericUpDown.Value;
        _settings.AutoFixRepository = autoFixRepositoryTextBox.Text.Trim();

        if (
            !DownloadSchedulePlanner.TryParseTimeList(
                scheduledTimesTextBox.Text,
                out var scheduledTimes,
                out var badTime
            )
        )
        {
            // Refusing beats silently dropping it: a time nobody can parse is a run
            // that never happens, and the dialog would close looking like it worked.
            _settingsTabControl.SelectedTab = _generalTabPage;
            MessageBox.Show(
                this,
                $"'{badTime}' is not a time of day. Use 24-hour HH:mm, "
                    + "separated by spaces, commas or semicolons.",
                "Download all at",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            );
            scheduledTimesTextBox.Focus();
            return;
        }

        // Show the normalized form back, so the one shape the app keeps is visible
        // if anything below sends the user back to the dialog.
        scheduledTimesTextBox.Text = DownloadSchedulePlanner.FormatTimeList(scheduledTimes);
        _settings.ScheduledDownloadTimes = scheduledTimes;
        _settings.FrequentCheckIntervalMinutes = (int)frequentCheckIntervalNumericUpDown.Value;

        if (
            runAtStartupCheckBox.Checked != StartupService.IsEnabled
            && !StartupService.Apply(runAtStartupCheckBox.Checked, out var startupError)
        )
        {
            MessageBox.Show(
                this,
                $"Could not update the startup entry: {startupError}",
                "Start with Windows",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            );
            return;
        }

        _settings.RunAtStartup = StartupService.IsEnabled;

        if (!ApplyStorageLocation())
            return;

        var colorMode = (SystemColorMode)colorModeComboBox.SelectedValue!;
        var colorModeChanged = _settings.ColorMode != colorMode;
        _settings.ColorMode = colorMode;

        await Task.Run(() => SettingsStore.SaveIfChanged());
        Application.SetColorMode(Settings.ColorMode);

        if (colorModeChanged)
        {
            var messageBoxResult = MessageBox.Show(
                this,
                "Theme settings have been changed. The application needs to restart to apply the new theme. Would you like to restart now?",
                "Theme Changed",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question
            );
            if (messageBoxResult == DialogResult.Yes)
            {
                SynchronizationContext.Current?.Post(
                    _ =>
                    {
                        Process.Start(
                            new ProcessStartInfo
                            {
                                FileName = Application.ExecutablePath,
                                UseShellExecute = true,
                            }
                        );
                        Application.Exit();
                    },
                    null
                );
            }
        }

        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>
    /// Applies a storage-mode change: asks whether to move the existing Config
    /// folder, moves it when asked, and points the settings at the new root.
    /// Only roaming data moves; machine-local settings stay where they are.
    /// Returns false when the user cancelled and the dialog should stay open.
    /// </summary>
    private bool ApplyStorageLocation()
    {
        var currentLocation = SettingsStore.CurrentStorageLocation;
        var currentCustomPath = _settings.CustomStoragePath;
        var newLocation = SelectedStorageLocation;
        var newCustomPath = customStoragePathTextBox.Text.Trim();

        if (newLocation == StorageLocation.CustomDirectory && newCustomPath.Length == 0)
        {
            _settingsTabControl.SelectedTab = _generalTabPage;
            MessageBox.Show(
                this,
                "Choose a folder for the custom storage location.",
                "Settings storage",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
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

        // Leaving portable mode without moving the folder is pointless: the
        // executable-side Config folder would force portable mode again on the
        // next start, so that combination is not offered.
        var mustMove = currentLocation == StorageLocation.ProgramDirectory;
        var prompt = mustMove
            ? $"Move the existing settings from\n{sourceRoot}\nto\n{destRoot}?\n\n"
                + "Leaving portable mode requires moving the folder; otherwise the app switches back to portable on the next start."
            : $"Move the existing settings from\n{sourceRoot}\nto\n{destRoot}?\n\n"
                + "Choose No to leave the files in place and just use the new location.";

        var answer = MessageBox.Show(
            this,
            prompt,
            "Settings storage",
            mustMove ? MessageBoxButtons.OKCancel : MessageBoxButtons.YesNoCancel,
            MessageBoxIcon.Question
        );

        if (answer is DialogResult.Cancel)
            return false;

        var move = answer is DialogResult.Yes or DialogResult.OK;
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
                MessageBox.Show(
                    this,
                    $"Could not move the settings folder:\n{ex.Message}",
                    "Settings storage",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
                return false;
            }
        }

        _settings.StorageLocation = newLocation;
        _settings.CustomStoragePath =
            newLocation == StorageLocation.CustomDirectory ? newCustomPath : null;

        // The portable marker is the folder itself, so create it when switching in.
        if (newLocation == StorageLocation.ProgramDirectory)
            Directory.CreateDirectory(destRoot);

        ConfigChangeMonitor.Watch(
            destRoot,
            SettingsService.MachineConfigRoot,
            SoftwareManager.WatchedTemplateFolder
        );
        return true;
    }

    private async void checkUpdateButton_Click(object sender, EventArgs e)
    {
        checkUpdateButton.Enabled = false;
        try
        {
            var outcome = await AutoUpdateService.HasUpdateAsync();
            switch (outcome)
            {
                case UpdateCheckOutcome.UpToDate:
                    MessageBox.Show(
                        this,
                        "You are running the latest version.",
                        "Check for updates",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information
                    );
                    return;
                case UpdateCheckOutcome.Failed:
                    MessageBox.Show(
                        this,
                        $"Could not check for updates: {AutoUpdateService.FailureReason}",
                        "Check for updates",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning
                    );
                    return;
            }

            var install = MessageBox.Show(
                this,
                $"Version {AutoUpdateService.RemoteCommitCount} is available "
                    + $"(current: {AutoUpdateService.LocalCommitCount}).\n\n"
                    + "Download and install it now? The app will restart.",
                "Check for updates",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question
            );
            if (install != DialogResult.Yes)
                return;

            var staged = await AutoUpdateService.DownloadAndStageAsync();
            if (staged is null || !AutoUpdateService.LaunchInstall(staged))
            {
                MessageBox.Show(
                    this,
                    $"Could not download the update: {AutoUpdateService.FailureReason}",
                    "Check for updates",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error
                );
                return;
            }

            Application.Exit();
        }
        finally
        {
            checkUpdateButton.Enabled = !DebugInstanceContext.IsDebugBuild;
        }
    }

    private void cancelButton_Click(object sender, EventArgs e)
    {
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private void browseButton_Click(object sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Filter = "Executable files (*.exe)|*.exe|All files (*.*)|*.*",
            Title = "Select External JavaScript Editor",
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            externalJavascriptEditorTextBox.Text = dialog.FileName;
        }
    }
}
