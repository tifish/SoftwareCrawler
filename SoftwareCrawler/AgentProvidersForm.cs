using System.Diagnostics;
using JeekTools.Agents;
using SoftwareCrawler.Services;

namespace SoftwareCrawler;

/// <summary>
/// WinForms editor for shared JeekTools agent provider configurations stored in
/// <c>%APPDATA%\JeekTools\Agents</c> via <see cref="AgentConfigEditorState"/>.
/// Supports built-in CLI overrides, T3 Code discovered providers, and custom CLI / ACP / API providers.
/// </summary>
public sealed class AgentProvidersForm : Form
{
    private readonly DirectoryAgentConfigStore _store;
    private readonly AgentConfigEditorState _state;
    private readonly Func<string, string, string?> _resolveDetectedPath;

    private readonly CheckBox _discoverT3CheckBox;
    private readonly ListBox _providerListBox;
    private readonly Button _addCliButton;
    private readonly Button _addAcpButton;
    private readonly Button _addApiButton;
    private readonly Button _deleteProviderButton;
    private readonly Button _resetProviderButton;

    private readonly TextBox _idTextBox;
    private readonly TextBox _displayNameTextBox;
    private readonly Label _sourceValueLabel;
    private readonly CheckBox _providerEnabledCheckBox;
    private readonly CheckBox _hideWhenUnavailableCheckBox;
    private readonly TextBox _providerEnvTextBox;

    private readonly ComboBox _surfaceComboBox;
    private readonly Button _addAcpSurfaceButton;
    private readonly Button _addApiSurfaceButton;
    private readonly Button _removeSurfaceButton;
    private readonly CheckBox _surfaceEnabledCheckBox;

    private readonly Panel _commandSurfacePanel;
    private readonly TextBox _commandTextBox;
    private readonly Button _browseCommandButton;
    private readonly Label _detectedPathLabel;
    private readonly Label _argumentsLabel;
    private readonly TextBox _argumentsTextBox;
    private readonly TextBox _surfaceEnvTextBox;

    private readonly Panel _apiSurfacePanel;
    private readonly ComboBox _apiProtocolComboBox;
    private readonly TextBox _apiBaseUrlTextBox;
    private readonly TextBox _apiKeyTextBox;
    private readonly CheckBox _showApiKeyCheckBox;
    private readonly TextBox _apiKeyEnvTextBox;
    private readonly TextBox _apiModelTextBox;
    private readonly TextBox _apiModelsTextBox;
    private readonly TextBox _apiMaxTokensTextBox;
    private readonly TextBox _apiSystemPromptTextBox;

    private EditableProviderModel? _selectedProvider;
    private EditableSurfaceModel? _selectedSurface;
    private bool _suppressEvents;

    public AgentProvidersForm(string? initialProviderId = null)
    {
        _store = AgentCatalogService.OpenSharedStore();
        var (baseline, t3Ids) = AgentCatalogService.GetBaselineForEditor();
        var overlay = _store.Load() ?? new AgentRegistryConfig();
        _state = AgentConfigEditorState.Load(
            baseline,
            overlay,
            t3Ids,
            defaultDiscoverT3Acp: true
        );
        _resolveDetectedPath = AgentCatalogService.ResolveDetectedPath;

        Name = nameof(AgentProvidersForm);
        Text = "Manage Shared JeekTools AI Providers";
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(920, 660);
        Size = new Size(1020, 740);
        ShowInTaskbar = false;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(10),
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Top bar: shared folder path + Discover T3 Code toggle
        var headerPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 2,
            Margin = new Padding(0, 0, 0, 8),
        };
        headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        headerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        var pathLabel = new Label
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left,
            Text = $"Shared config folder: {_store.DirectoryPath}",
        };
        var openFolderButton = new Button
        {
            AutoSize = true,
            Text = "Open Folder",
            UseVisualStyleBackColor = true,
        };
        openFolderButton.Click += (_, _) => OpenSharedFolder();

        _discoverT3CheckBox = new CheckBox
        {
            AutoSize = true,
            Text = "Auto-discover CLI and ACP providers from T3 Code settings",
            Checked = _state.DiscoverT3Acp,
            Margin = new Padding(0, 4, 0, 0),
        };
        _discoverT3CheckBox.CheckedChanged += (_, _) =>
        {
            if (!_suppressEvents)
                _state.DiscoverT3Acp = _discoverT3CheckBox.Checked;
        };

        headerPanel.Controls.Add(pathLabel, 0, 0);
        headerPanel.Controls.Add(openFolderButton, 1, 0);
        headerPanel.Controls.Add(_discoverT3CheckBox, 0, 1);
        headerPanel.SetColumnSpan(_discoverT3CheckBox, 2);
        root.Controls.Add(headerPanel, 0, 0);

        // Main split: provider list on left, details on right
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            FixedPanel = FixedPanel.Panel1,
            Panel1MinSize = 240,
        };
        Load += (_, _) =>
        {
            var desired = Math.Max(split.Panel1MinSize, (int)Math.Round(270 * (DeviceDpi / 96.0)));
            if (split.Width > desired + 320)
                split.SplitterDistance = desired;
        };

        var leftPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(0, 0, 6, 0),
        };
        leftPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        leftPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        leftPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _providerListBox = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            Name = "providerListBox",
        };
        _providerListBox.SelectedIndexChanged += (_, _) => OnProviderSelectionChanged();

        var addButtonsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 0),
        };
        _addCliButton = MakeActionButton("+ CLI", AddCustomCli);
        _addAcpButton = MakeActionButton("+ ACP", AddCustomAcp);
        _addApiButton = MakeActionButton("+ API", AddCustomApi);
        addButtonsFlow.Controls.AddRange([_addCliButton, _addAcpButton, _addApiButton]);

        var manageButtonsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 0),
        };
        _deleteProviderButton = MakeActionButton("Delete", DeleteSelectedProvider);
        _resetProviderButton = MakeActionButton("Reset to Default", ResetSelectedProvider);
        manageButtonsFlow.Controls.AddRange([_deleteProviderButton, _resetProviderButton]);

        leftPanel.Controls.Add(_providerListBox, 0, 0);
        leftPanel.Controls.Add(addButtonsFlow, 0, 1);
        leftPanel.Controls.Add(manageButtonsFlow, 0, 2);
        split.Panel1.Controls.Add(leftPanel);

        // Right detail pane
        var detailScroll = new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(8, 0, 8, 8),
        };

        var detailTable = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 2,
        };
        detailTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        detailTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

        var row = 0;
        _idTextBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Name = "providerIdTextBox" };
        _displayNameTextBox = new TextBox { Anchor = AnchorStyles.Left | AnchorStyles.Right, Name = "providerDisplayNameTextBox" };
        _sourceValueLabel = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        _providerEnabledCheckBox = new CheckBox { AutoSize = true, Text = "Enabled", Name = "providerEnabledCheckBox" };
        _hideWhenUnavailableCheckBox = new CheckBox { AutoSize = true, Text = "Hide when unavailable" };
        _providerEnvTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 64,
            PlaceholderText = "KEY=VALUE (one per line)",
        };

        var flagsFlow = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Left, Margin = Padding.Empty };
        flagsFlow.Controls.AddRange([_providerEnabledCheckBox, _hideWhenUnavailableCheckBox]);

        AddDetailRow(detailTable, ref row, "Provider ID", _idTextBox);
        AddDetailRow(detailTable, ref row, "Display name", _displayNameTextBox);
        AddDetailRow(detailTable, ref row, "Source", _sourceValueLabel);
        AddDetailRow(detailTable, ref row, "Options", flagsFlow);
        AddDetailRow(detailTable, ref row, "Environment", _providerEnvTextBox);

        // Surface selector bar
        var surfaceBar = new FlowLayoutPanel
        {
            AutoSize = true,
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            WrapContents = true,
            Margin = new Padding(0, 6, 0, 2),
        };
        _surfaceComboBox = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 150,
            Name = "surfaceComboBox",
        };
        _surfaceComboBox.SelectedIndexChanged += (_, _) => OnSurfaceSelectionChanged();
        _addAcpSurfaceButton = MakeActionButton("+ ACP Surface", AddAcpSurface);
        _addApiSurfaceButton = MakeActionButton("+ API Surface", AddApiSurface);
        _removeSurfaceButton = MakeActionButton("Remove Surface", RemoveSelectedSurface);
        surfaceBar.Controls.AddRange(
            [_surfaceComboBox, _addAcpSurfaceButton, _addApiSurfaceButton, _removeSurfaceButton]
        );
        AddDetailRow(detailTable, ref row, "Surface", surfaceBar);

        _surfaceEnabledCheckBox = new CheckBox { AutoSize = true, Text = "Surface enabled" };
        AddDetailRow(detailTable, ref row, "", _surfaceEnabledCheckBox);

        // Command/CLI/ACP surface panel
        _commandSurfacePanel = new Panel { Dock = DockStyle.Top, AutoSize = true };
        var cmdTable = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        cmdTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        cmdTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var cmdRow = 0;

        var commandFlow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            Margin = Padding.Empty,
        };
        commandFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        commandFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _commandTextBox = new TextBox { Dock = DockStyle.Fill, Name = "surfaceCommandTextBox" };
        _browseCommandButton = MakeActionButton("Browse...", BrowseCommand);
        commandFlow.Controls.Add(_commandTextBox, 0, 0);
        commandFlow.Controls.Add(_browseCommandButton, 1, 0);

        _detectedPathLabel = new Label
        {
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            MaximumSize = new Size(540, 0),
        };
        _argumentsLabel = new Label { AutoSize = true, Anchor = AnchorStyles.Left, Text = "Arguments" };
        _argumentsTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 76,
            PlaceholderText = "One argument per line",
        };
        _surfaceEnvTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 64,
            PlaceholderText = "KEY=VALUE (one per line)",
        };

        AddDetailRow(cmdTable, ref cmdRow, "Command / Path", commandFlow);
        AddDetailRow(cmdTable, ref cmdRow, "", _detectedPathLabel);
        cmdTable.Controls.Add(_argumentsLabel, 0, cmdRow);
        cmdTable.Controls.Add(_argumentsTextBox, 1, cmdRow);
        cmdRow++;
        AddDetailRow(cmdTable, ref cmdRow, "Surface env", _surfaceEnvTextBox);
        _commandSurfacePanel.Controls.Add(cmdTable);

        // API surface panel
        _apiSurfacePanel = new Panel { Dock = DockStyle.Top, AutoSize = true, Visible = false };
        var apiTable = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2 };
        apiTable.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        apiTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        var apiRow = 0;

        _apiProtocolComboBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
        _apiProtocolComboBox.Items.AddRange(
            [AgentApiProtocol.OpenAiCompatible, AgentApiProtocol.Anthropic]
        );
        _apiBaseUrlTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            PlaceholderText = "https://api.openai.com/v1",
        };
        var apiKeyFlow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            Margin = Padding.Empty,
        };
        apiKeyFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        apiKeyFlow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _apiKeyTextBox = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
        _showApiKeyCheckBox = new CheckBox { AutoSize = true, Text = "Show", Anchor = AnchorStyles.Left };
        _showApiKeyCheckBox.CheckedChanged += (_, _) =>
            _apiKeyTextBox.UseSystemPasswordChar = !_showApiKeyCheckBox.Checked;
        apiKeyFlow.Controls.Add(_apiKeyTextBox, 0, 0);
        apiKeyFlow.Controls.Add(_showApiKeyCheckBox, 1, 0);

        _apiKeyEnvTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            PlaceholderText = "OPENAI_API_KEY / ANTHROPIC_API_KEY",
        };
        _apiModelTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            PlaceholderText = "e.g. gpt-5.4 or claude-sonnet-4-6",
        };
        _apiModelsTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 64,
            PlaceholderText = "Additional selectable models (one per line or comma-separated)",
        };
        _apiMaxTokensTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left,
            Width = 120,
            PlaceholderText = "Optional",
        };
        _apiSystemPromptTextBox = new TextBox
        {
            Anchor = AnchorStyles.Left | AnchorStyles.Right,
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Height = 64,
        };

        AddDetailRow(apiTable, ref apiRow, "Protocol", _apiProtocolComboBox);
        AddDetailRow(apiTable, ref apiRow, "Base URL", _apiBaseUrlTextBox);
        AddDetailRow(apiTable, ref apiRow, "API key", apiKeyFlow);
        AddDetailRow(apiTable, ref apiRow, "API key env var", _apiKeyEnvTextBox);
        AddDetailRow(apiTable, ref apiRow, "Default model", _apiModelTextBox);
        AddDetailRow(apiTable, ref apiRow, "Models list", _apiModelsTextBox);
        AddDetailRow(apiTable, ref apiRow, "Max tokens", _apiMaxTokensTextBox);
        AddDetailRow(apiTable, ref apiRow, "System prompt", _apiSystemPromptTextBox);
        _apiSurfacePanel.Controls.Add(apiTable);

        detailTable.Controls.Add(_commandSurfacePanel, 0, row);
        detailTable.SetColumnSpan(_commandSurfacePanel, 2);
        row++;
        detailTable.Controls.Add(_apiSurfacePanel, 0, row);
        detailTable.SetColumnSpan(_apiSurfacePanel, 2);

        detailScroll.Controls.Add(detailTable);
        split.Panel2.Controls.Add(detailScroll);
        root.Controls.Add(split, 0, 1);

        // Footer buttons
        var footer = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            Margin = new Padding(0, 8, 0, 0),
        };
        var cancelButton = new Button
        {
            Text = "Cancel",
            DialogResult = DialogResult.Cancel,
            AutoSize = true,
            UseVisualStyleBackColor = true,
        };
        var saveButton = new Button
        {
            Text = "Save",
            AutoSize = true,
            UseVisualStyleBackColor = true,
            Name = "saveProvidersButton",
        };
        saveButton.Click += (_, _) => SaveAndClose();
        footer.Controls.Add(cancelButton);
        footer.Controls.Add(saveButton);
        root.Controls.Add(footer, 0, 2);

        AcceptButton = saveButton;
        CancelButton = cancelButton;
        Controls.Add(root);

        RebuildProviderList(initialProviderId);
    }

    private static Button MakeActionButton(string text, Action onClick)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            UseVisualStyleBackColor = true,
            Margin = new Padding(0, 0, 4, 2),
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static void AddDetailRow(TableLayoutPanel table, ref int row, string labelText, Control control)
    {
        if (!string.IsNullOrEmpty(labelText))
        {
            table.Controls.Add(
                new Label
                {
                    AutoSize = true,
                    Anchor = AnchorStyles.Left,
                    Text = labelText,
                    Margin = new Padding(0, 6, 8, 4),
                },
                0,
                row
            );
        }

        control.Margin = new Padding(0, 3, 0, 3);
        table.Controls.Add(control, 1, row);
        row++;
    }

    private void RebuildProviderList(string? selectId = null)
    {
        _suppressEvents = true;
        try
        {
            _providerListBox.Items.Clear();
            foreach (var provider in _state.Providers)
                _providerListBox.Items.Add(FormatProviderRow(provider));

            var targetIndex = 0;
            if (!string.IsNullOrWhiteSpace(selectId))
            {
                var found = _state.Providers.FindIndex(p =>
                    p.Id.Equals(selectId, StringComparison.OrdinalIgnoreCase)
                );
                if (found >= 0)
                    targetIndex = found;
            }

            if (_providerListBox.Items.Count > 0)
                _providerListBox.SelectedIndex = Math.Clamp(targetIndex, 0, _providerListBox.Items.Count - 1);
        }
        finally
        {
            _suppressEvents = false;
        }

        LoadSelectedProvider();
    }

    private static string FormatProviderRow(EditableProviderModel provider)
    {
        var source = provider.Source switch
        {
            AgentProviderSource.T3Code => "T3 Code",
            AgentProviderSource.Custom => "Custom",
            _ => "Built-in",
        };
        var name = string.IsNullOrWhiteSpace(provider.DisplayName) ? provider.Id : provider.DisplayName;
        var disabled = provider.Enabled ? "" : " (disabled)";
        return $"{name} [{source}]{disabled}";
    }

    private void OnProviderSelectionChanged()
    {
        if (_suppressEvents)
            return;
        CommitCurrentEdits();
        LoadSelectedProvider();
    }

    private void LoadSelectedProvider()
    {
        var index = _providerListBox.SelectedIndex;
        _selectedProvider = index >= 0 && index < _state.Providers.Count ? _state.Providers[index] : null;
        _selectedSurface = null;

        _suppressEvents = true;
        try
        {
            if (_selectedProvider is null)
                return;

            _idTextBox.Text = _selectedProvider.Id;
            _idTextBox.ReadOnly = _selectedProvider.Source != AgentProviderSource.Custom;
            _displayNameTextBox.Text = _selectedProvider.DisplayName;
            _sourceValueLabel.Text = _selectedProvider.Source.ToString();
            _providerEnabledCheckBox.Checked = _selectedProvider.Enabled;
            _hideWhenUnavailableCheckBox.Checked = _selectedProvider.HideWhenUnavailable;
            _providerEnvTextBox.Text = FormatEnvironment(_selectedProvider.Environment);

            _deleteProviderButton.Enabled = _selectedProvider.Source == AgentProviderSource.Custom;
            _resetProviderButton.Enabled = _selectedProvider.BaselineProvider is not null;

            RebuildSurfaceCombo(selectIndex: 0);
        }
        finally
        {
            _suppressEvents = false;
        }

        LoadSelectedSurface();
    }

    private void RebuildSurfaceCombo(int selectIndex)
    {
        _surfaceComboBox.Items.Clear();
        if (_selectedProvider is null)
            return;

        foreach (var surface in _selectedProvider.Surfaces)
            _surfaceComboBox.Items.Add($"{surface.DisplayName} ({surface.Surface})");

        if (_surfaceComboBox.Items.Count > 0)
            _surfaceComboBox.SelectedIndex = Math.Clamp(selectIndex, 0, _surfaceComboBox.Items.Count - 1);

        _addAcpSurfaceButton.Enabled = !_selectedProvider.HasAcpSurface;
        _addApiSurfaceButton.Enabled = !_selectedProvider.HasApiSurface;
    }

    private void OnSurfaceSelectionChanged()
    {
        if (_suppressEvents)
            return;
        CommitCurrentSurfaceEdits();
        LoadSelectedSurface();
    }

    private void LoadSelectedSurface()
    {
        if (_selectedProvider is null)
            return;

        var idx = _surfaceComboBox.SelectedIndex;
        _selectedSurface =
            idx >= 0 && idx < _selectedProvider.Surfaces.Count
                ? _selectedProvider.Surfaces[idx]
                : null;

        _suppressEvents = true;
        try
        {
            if (_selectedSurface is null)
                return;

            _surfaceEnabledCheckBox.Checked = _selectedSurface.Enabled;
            _removeSurfaceButton.Enabled =
                !_selectedSurface.IsBaseline && _selectedProvider.Surfaces.Count > 1;

            var isApi = _selectedSurface.Surface == AgentSurface.Api;
            _apiSurfacePanel.Visible = isApi;
            _commandSurfacePanel.Visible = !isApi;

            if (isApi)
            {
                var api = _selectedSurface.Api ??= new EditableApiModel();
                _apiProtocolComboBox.SelectedItem = api.Protocol;
                _apiBaseUrlTextBox.Text = api.BaseUrl;
                _apiKeyTextBox.Text = api.ApiKey;
                _apiKeyEnvTextBox.Text = api.ApiKeyEnv;
                _apiModelTextBox.Text = api.Model;
                _apiModelsTextBox.Text = string.Join(Environment.NewLine, api.Models);
                _apiMaxTokensTextBox.Text = api.MaxTokens;
                _apiSystemPromptTextBox.Text = api.SystemPrompt;
            }
            else
            {
                _commandTextBox.Text = _selectedSurface.Command;
                var detected = _resolveDetectedPath(_selectedProvider.Id, _selectedSurface.Id);
                _detectedPathLabel.Text = string.IsNullOrWhiteSpace(detected)
                    ? "Detected: (not found on this machine)"
                    : $"Detected: {detected}";

                _argumentsLabel.Text = _selectedSurface.EditsFullArguments
                    ? "Arguments"
                    : "Extra arguments";
                var argsList = _selectedSurface.EditsFullArguments
                    ? _selectedSurface.Arguments
                    : _selectedSurface.ExtraArguments;
                _argumentsTextBox.Text = string.Join(Environment.NewLine, argsList);
                _surfaceEnvTextBox.Text = FormatEnvironment(_selectedSurface.Environment);
            }
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void CommitCurrentEdits()
    {
        if (_selectedProvider is null)
            return;

        if (_selectedProvider.Source == AgentProviderSource.Custom)
            _selectedProvider.Id = _idTextBox.Text.Trim();
        _selectedProvider.DisplayName = _displayNameTextBox.Text.Trim();
        _selectedProvider.Enabled = _providerEnabledCheckBox.Checked;
        _selectedProvider.HideWhenUnavailable = _hideWhenUnavailableCheckBox.Checked;
        _selectedProvider.Environment = ParseEnvironment(_providerEnvTextBox.Text);

        CommitCurrentSurfaceEdits();

        var selectedIndex = _state.Providers.IndexOf(_selectedProvider);
        if (selectedIndex >= 0 && selectedIndex < _providerListBox.Items.Count)
        {
            _suppressEvents = true;
            try
            {
                _providerListBox.Items[selectedIndex] = FormatProviderRow(_selectedProvider);
            }
            finally
            {
                _suppressEvents = false;
            }
        }
    }

    private void CommitCurrentSurfaceEdits()
    {
        if (_selectedSurface is null)
            return;

        _selectedSurface.Enabled = _surfaceEnabledCheckBox.Checked;
        if (_selectedSurface.Surface == AgentSurface.Api)
        {
            var api = _selectedSurface.Api ??= new EditableApiModel();
            if (_apiProtocolComboBox.SelectedItem is AgentApiProtocol protocol)
                api.Protocol = protocol;
            api.BaseUrl = _apiBaseUrlTextBox.Text.Trim();
            api.ApiKey = _apiKeyTextBox.Text.Trim();
            api.ApiKeyEnv = _apiKeyEnvTextBox.Text.Trim();
            api.Model = _apiModelTextBox.Text.Trim();
            api.Models = _apiModelsTextBox
                .Text.Split(
                    ['\r', '\n', ','],
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
                )
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            api.MaxTokens = _apiMaxTokensTextBox.Text.Trim();
            api.SystemPrompt = _apiSystemPromptTextBox.Text;
        }
        else
        {
            _selectedSurface.Command = _commandTextBox.Text.Trim();
            var lines = _argumentsTextBox
                .Text.Split(
                    ['\r', '\n'],
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries
                )
                .ToList();
            if (_selectedSurface.EditsFullArguments)
                _selectedSurface.Arguments = lines;
            else
                _selectedSurface.ExtraArguments = lines;
            _selectedSurface.Environment = ParseEnvironment(_surfaceEnvTextBox.Text);
        }
    }

    private void AddCustomCli()
    {
        CommitCurrentEdits();
        var model = _state.AddCustomCli();
        RebuildProviderList(model.Id);
    }

    private void AddCustomAcp()
    {
        CommitCurrentEdits();
        var model = _state.AddCustomAcp();
        RebuildProviderList(model.Id);
    }

    private void AddCustomApi()
    {
        CommitCurrentEdits();
        var model = _state.AddCustomApi();
        RebuildProviderList(model.Id);
    }

    private void DeleteSelectedProvider()
    {
        if (_selectedProvider is null || _selectedProvider.Source != AgentProviderSource.Custom)
            return;

        if (!_state.RemoveProvider(_selectedProvider))
            return;

        _selectedProvider = null;
        _selectedSurface = null;
        RebuildProviderList();
    }

    private void ResetSelectedProvider()
    {
        if (_selectedProvider is null)
            return;

        var id = _selectedProvider.Id;
        if (!_state.ResetProvider(_selectedProvider))
            return;

        _selectedProvider = null;
        _selectedSurface = null;
        RebuildProviderList(id);
    }

    private void AddAcpSurface()
    {
        if (_selectedProvider is null)
            return;
        CommitCurrentEdits();
        var surface = _state.AddAcpSurface(_selectedProvider);
        if (surface is null)
            return;
        _suppressEvents = true;
        try
        {
            RebuildSurfaceCombo(_selectedProvider.Surfaces.IndexOf(surface));
        }
        finally
        {
            _suppressEvents = false;
        }
        LoadSelectedSurface();
    }

    private void AddApiSurface()
    {
        if (_selectedProvider is null)
            return;
        CommitCurrentEdits();
        var surface = _state.AddApiSurface(_selectedProvider);
        if (surface is null)
            return;
        _suppressEvents = true;
        try
        {
            RebuildSurfaceCombo(_selectedProvider.Surfaces.IndexOf(surface));
        }
        finally
        {
            _suppressEvents = false;
        }
        LoadSelectedSurface();
    }

    private void RemoveSelectedSurface()
    {
        if (_selectedProvider is null || _selectedSurface is null)
            return;
        if (!_state.RemoveSurface(_selectedProvider, _selectedSurface))
            return;
        _selectedSurface = null;
        _suppressEvents = true;
        try
        {
            RebuildSurfaceCombo(0);
        }
        finally
        {
            _suppressEvents = false;
        }
        LoadSelectedSurface();
    }

    private void BrowseCommand()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Select agent executable or script",
            Filter = "Executables (*.exe;*.cmd;*.bat)|*.exe;*.cmd;*.bat|All files (*.*)|*.*",
        };
        if (File.Exists(_commandTextBox.Text))
            dialog.InitialDirectory = Path.GetDirectoryName(_commandTextBox.Text);
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _commandTextBox.Text = dialog.FileName;
    }

    private void OpenSharedFolder()
    {
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            Process.Start(
                new ProcessStartInfo
                {
                    FileName = _store.DirectoryPath,
                    UseShellExecute = true,
                }
            );
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void SaveAndClose()
    {
        CommitCurrentEdits();
        var errors = _state.Validate();
        if (errors.Count > 0)
        {
            var message = string.Join(
                Environment.NewLine,
                errors.Select(FormatValidationError)
            );
            MessageBox.Show(
                this,
                message,
                "Invalid Provider Configuration",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            );
            return;
        }

        try
        {
            _store.Save(_state.BuildOverlay());
            AgentCatalogService.Reload();
            _ = AgentCatalogService.RefreshAcpModelsAsync(force: true);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"Could not save shared agent configuration:\n{ex.Message}",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Error
            );
        }
    }

    private static string FormatValidationError(AgentConfigValidationError error)
    {
        var detail = string.IsNullOrWhiteSpace(error.Detail) ? "" : $" ({error.Detail})";
        return error.Kind switch
        {
            AgentConfigValidationErrorKind.EmptyProviderId => $"Provider '{error.ProviderId}': ID cannot be empty.",
            AgentConfigValidationErrorKind.InvalidProviderId => $"Provider '{error.ProviderId}': ID may only contain letters, digits, '-', '_' or '.'.",
            AgentConfigValidationErrorKind.DuplicateProviderId => $"Duplicate provider ID '{error.ProviderId}'.",
            AgentConfigValidationErrorKind.EmptyDisplayName => $"Provider '{error.ProviderId}': Display name cannot be empty.",
            AgentConfigValidationErrorKind.MissingCustomCommand => $"Provider '{error.ProviderId}'{detail}: Command path is required.",
            AgentConfigValidationErrorKind.EmptyEnvironmentKey => $"Provider '{error.ProviderId}'{detail}: Environment variable name cannot be empty.",
            AgentConfigValidationErrorKind.MissingApiModel => $"Provider '{error.ProviderId}': Default model is required for API surface.",
            AgentConfigValidationErrorKind.InvalidApiBaseUrl => $"Provider '{error.ProviderId}': Base URL must be a valid http(s) URL.",
            AgentConfigValidationErrorKind.MissingApiCredentials => $"Provider '{error.ProviderId}': Provide either an API key or an API key environment variable.",
            AgentConfigValidationErrorKind.InvalidApiMaxTokens => $"Provider '{error.ProviderId}': Max tokens must be a positive integer.",
            _ => $"Provider '{error.ProviderId}': {error.Kind}{detail}",
        };
    }

    private static string FormatEnvironment(IReadOnlyList<EditableEnvironmentEntry> entries) =>
        string.Join(
            Environment.NewLine,
            entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Key))
                .Select(e => $"{e.Key}={e.Value}")
        );

    private static List<EditableEnvironmentEntry> ParseEnvironment(string text)
    {
        var list = new List<EditableEnvironmentEntry>();
        foreach (
            var line in text.Split(
                ['\r', '\n'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            var sep = line.IndexOf('=');
            if (sep < 0)
            {
                list.Add(new EditableEnvironmentEntry { Key = line.Trim(), Value = "" });
            }
            else
            {
                list.Add(
                    new EditableEnvironmentEntry
                    {
                        Key = line[..sep].Trim(),
                        Value = line[(sep + 1)..].Trim(),
                    }
                );
            }
        }
        return list;
    }
}
