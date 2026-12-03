using System.Text.RegularExpressions;
using HiddenDependencyManager.Models;
using HiddenDependencyManager.Services;
using HiddenDependencyManager.Storage;

namespace HiddenDependencyManager.UI;

internal sealed class MainForm : Form
{
    private const string SpringBootPluginGroup = "org.springframework.boot";
    private const string SpringBootPluginArtifact = "spring-boot-gradle-plugin";

    private readonly TextBox _filePathTextBox = new();
    private readonly Button _browseButton = new();
    private readonly Button _analyzeButton = new();
    private readonly Button _refreshButton = new();
    private readonly ComboBox _springBootComboBox = new();
    private readonly CheckBox _hiddenDependenciesCheckBox = new();
    private readonly Label _bootLabel = new();
    private readonly Label _statusLabel = new();
    private readonly DataGridView _dependenciesGrid = new();
    private readonly RichTextBox _logTextBox = new();
    private readonly Button _clearLogButton = new();
    private readonly Label _pendingChangesTitle = new();
    private readonly RichTextBox _pendingChangesTextBox = new();
    private readonly Button _applyPendingChangesButton = new();

    private readonly HttpCache _cache;
    private readonly MavenCentralClient _maven;
    private readonly BomResolver _bomResolver;
    private readonly HiddenDependencyResolver _hiddenDependencyResolver;
    private GradleFileAnalysis? _analysis;
    private List<DependencyItem> _displayDependencies = [];
    private IReadOnlyDictionary<string, string> _currentManagedVersions = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> _managedVersions = new Dictionary<string, string>();
    private bool _currentBomLoaded;
    private bool _busy;
    private bool _suppressBootEvent;
    private bool _gridReady;
    private bool _renderingGrid;
    private bool _fileUpdateInProgress;
    private readonly Dictionary<string, string> _pendingSelections = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _operationCts;

    public MainForm()
    {
        Text = "Hidden Dependency Manager — build.gradle analyzer";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1180, 700);
        Size = new Size(1580, 950);
        AutoScaleMode = AutoScaleMode.Dpi;

        StoragePaths.EnsureDirectories();
        _cache = new HttpCache(StoragePaths.DatabasePath);
        _maven = new MavenCentralClient(_cache, AppendLog);
        _bomResolver = new BomResolver(_maven);
        _hiddenDependencyResolver = new HiddenDependencyResolver(_maven, AppendLog);

        BuildLayout();
        ConfigureGrid();
        AppendLog("INFO", "Ready. Select a build.gradle or build.gradle.kts file.");
        AppendLog("INFO", "The selected build file is modified only when you press Update automatically in Pending changes. The application never starts Gradle or Java.");
        AppendLog("INFO", "Hidden dependency mode resolves Maven POM metadata; it does not execute Gradle variant or conflict resolution.");
        Shown += async (_, _) => await LoadSpringBootVersionsAsync();
        FormClosing += (_, _) => _operationCts?.Cancel();
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 4,
            Padding = new Padding(10)
        };
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));

        var filePanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0)
        };
        filePanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        filePanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var fileLabel = new Label
        {
            Text = "Gradle build file (automatic updates available)",
            Dock = DockStyle.Fill,
            Font = new Font(Font, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };
        filePanel.Controls.Add(fileLabel, 0, 0);

        var pathRow = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            Margin = new Padding(0)
        };
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 105));
        pathRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));

        _filePathTextBox.Dock = DockStyle.Fill;
        _filePathTextBox.PlaceholderText = @"D:\Projects\MyApp\build.gradle";
        _filePathTextBox.Margin = new Padding(0, 2, 8, 2);
        _filePathTextBox.TextChanged += (_, _) => InvalidateAnalysisIfFileChanged();

        _browseButton.Text = "Browse...";
        _browseButton.Dock = DockStyle.Fill;
        _browseButton.Margin = new Padding(0, 2, 8, 2);
        _browseButton.Click += BrowseButton_Click;

        _analyzeButton.Text = "Analyze";
        _analyzeButton.Dock = DockStyle.Fill;
        _analyzeButton.Margin = new Padding(0, 2, 0, 2);
        _analyzeButton.Click += async (_, _) => await AnalyzeButton_ClickAsync();

        pathRow.Controls.Add(_filePathTextBox, 0, 0);
        pathRow.Controls.Add(_browseButton, 1, 0);
        pathRow.Controls.Add(_analyzeButton, 2, 0);
        filePanel.Controls.Add(pathRow, 0, 1);

        var platformPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 5,
            RowCount = 1,
            Padding = new Padding(8, 5, 8, 5),
            BackColor = SystemColors.ControlLight
        };
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 205));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 155));

        var bootTitle = new Label
        {
            Text = "Spring Boot version",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font, FontStyle.Bold)
        };
        _springBootComboBox.Dock = DockStyle.Fill;
        _springBootComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _springBootComboBox.Enabled = false;
        _springBootComboBox.SelectedIndexChanged += SpringBootComboBox_SelectedIndexChanged;

        _hiddenDependenciesCheckBox.Text = "Analyze hidden dependencies";
        _hiddenDependenciesCheckBox.Dock = DockStyle.Fill;
        _hiddenDependenciesCheckBox.AutoSize = true;
        _hiddenDependenciesCheckBox.Checked = false;
        _hiddenDependenciesCheckBox.Margin = new Padding(6, 0, 4, 0);

        _bootLabel.Dock = DockStyle.Fill;
        _bootLabel.TextAlign = ContentAlignment.MiddleLeft;
        _bootLabel.Text = "Waiting for build.gradle analysis";
        _bootLabel.ForeColor = SystemColors.GrayText;

        _refreshButton.Text = "Refresh online data";
        _refreshButton.Dock = DockStyle.Fill;
        _refreshButton.Enabled = true;
        _refreshButton.Click += async (_, _) => await RefreshOnlineDataAsync();

        platformPanel.Controls.Add(bootTitle, 0, 0);
        platformPanel.Controls.Add(_springBootComboBox, 1, 0);
        platformPanel.Controls.Add(_hiddenDependenciesCheckBox, 2, 0);
        platformPanel.Controls.Add(_bootLabel, 3, 0);
        platformPanel.Controls.Add(_refreshButton, 4, 0);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 6
        };
        split.Panel1.Controls.Add(_dependenciesGrid);

        var logLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0)
        };
        logLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        logLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var logHeader = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            Margin = new Padding(0)
        };
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        logHeader.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        var logTitle = new Label
        {
            Text = "Activity log",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font, FontStyle.Bold)
        };
        _clearLogButton.Text = "Clear log";
        _clearLogButton.Dock = DockStyle.Fill;
        _clearLogButton.Click += (_, _) => _logTextBox.Clear();
        logHeader.Controls.Add(logTitle, 0, 0);
        logHeader.Controls.Add(_clearLogButton, 1, 0);

        _logTextBox.Dock = DockStyle.Fill;
        _logTextBox.ReadOnly = true;
        _logTextBox.WordWrap = false;
        _logTextBox.DetectUrls = false;
        _logTextBox.HideSelection = false;
        _logTextBox.ScrollBars = RichTextBoxScrollBars.Both;
        _logTextBox.BorderStyle = BorderStyle.FixedSingle;
        _logTextBox.Font = new Font("Consolas", 9f);
        _logTextBox.BackColor = Color.FromArgb(25, 28, 33);
        _logTextBox.ForeColor = Color.Gainsboro;
        _logTextBox.MaxLength = 2_000_000;

        logLayout.Controls.Add(logHeader, 0, 0);
        logLayout.Controls.Add(_logTextBox, 0, 1);
        var bottomSplit = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 6
        };
        bottomSplit.Panel1.Controls.Add(logLayout);

        var pendingLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0)
        };
        pendingLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        pendingLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _pendingChangesTitle.Text = "Pending changes (0)";
        _pendingChangesTitle.Dock = DockStyle.Fill;
        _pendingChangesTitle.TextAlign = ContentAlignment.MiddleLeft;
        _pendingChangesTitle.Font = new Font(Font, FontStyle.Bold);

        var pendingContent = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0)
        };
        pendingContent.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        pendingContent.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 165));

        _pendingChangesTextBox.Dock = DockStyle.Fill;
        _pendingChangesTextBox.ReadOnly = true;
        _pendingChangesTextBox.Multiline = true;
        _pendingChangesTextBox.WordWrap = false;
        _pendingChangesTextBox.ScrollBars = RichTextBoxScrollBars.Both;
        _pendingChangesTextBox.DetectUrls = false;
        _pendingChangesTextBox.Font = new Font("Consolas", 9f);
        _pendingChangesTextBox.BorderStyle = BorderStyle.FixedSingle;

        _applyPendingChangesButton.Text = "Update automatically";
        _applyPendingChangesButton.Dock = DockStyle.Fill;
        _applyPendingChangesButton.Margin = new Padding(6, 0, 0, 0);
        _applyPendingChangesButton.Enabled = false;
        _applyPendingChangesButton.Click += async (_, _) => await ApplyPendingChangesAsync();

        pendingContent.Controls.Add(_pendingChangesTextBox, 0, 0);
        pendingContent.Controls.Add(_applyPendingChangesButton, 1, 0);

        pendingLayout.Controls.Add(_pendingChangesTitle, 0, 0);
        pendingLayout.Controls.Add(pendingContent, 0, 1);
        bottomSplit.Panel2.Controls.Add(pendingLayout);
        split.Panel2.Controls.Add(bottomSplit);

        _statusLabel.Text = "Ready";
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;

        root.Controls.Add(filePanel, 0, 0);
        root.Controls.Add(platformPanel, 0, 1);
        root.Controls.Add(split, 0, 2);
        root.Controls.Add(_statusLabel, 0, 3);
        Controls.Add(root);

        // Set splitter distances only after WinForms has calculated the real control sizes.
        Shown += (_, _) =>
        {
            split.SplitterDistance = Math.Clamp(465, 170, split.Height - 220 - split.SplitterWidth);
            split.Panel1MinSize = 170;
            split.Panel2MinSize = 220;

            bottomSplit.SplitterDistance = Math.Clamp(165, 85, bottomSplit.Height - 105 - bottomSplit.SplitterWidth);
            bottomSplit.Panel1MinSize = 85;
            bottomSplit.Panel2MinSize = 105;
        };
    }

    private void ConfigureGrid()
    {
        _dependenciesGrid.Dock = DockStyle.Fill;
        _dependenciesGrid.AllowUserToAddRows = false;
        _dependenciesGrid.AllowUserToDeleteRows = false;
        _dependenciesGrid.AutoGenerateColumns = false;
        _dependenciesGrid.BackgroundColor = SystemColors.Window;
        _dependenciesGrid.BorderStyle = BorderStyle.FixedSingle;
        _dependenciesGrid.ReadOnly = false;
        _dependenciesGrid.RowHeadersVisible = false;
        _dependenciesGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _dependenciesGrid.MultiSelect = false;
        _dependenciesGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        _dependenciesGrid.EditMode = DataGridViewEditMode.EditOnEnter;

        AddTextColumn("Group", "Group", 225);
        AddTextColumn("Artifact", "Artifact", 255);
        AddTextColumn("Scope", "Scope", 170);
        AddTextColumn("Version", "Current version", 120);
        AddTextColumn("Requested", "Requested", 115);
        AddTextColumn("BomVersion", "BOM version", 120);

        var versionColumn = new DataGridViewComboBoxColumn
        {
            Name = "SelectVersion",
            HeaderText = "Select version",
            Width = 190,
            FlatStyle = FlatStyle.Flat,
            DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            ReadOnly = false
        };
        _dependenciesGrid.Columns.Add(versionColumn);
        AddTextColumn("OriginalLine", "Original build.gradle line", 560);
        _dependenciesGrid.Columns["OriginalLine"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _dependenciesGrid.Columns["OriginalLine"].MinimumWidth = 300;

        foreach (DataGridViewColumn column in _dependenciesGrid.Columns)
        {
            if (column.Name != "SelectVersion")
                column.ReadOnly = true;
        }

        _dependenciesGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_dependenciesGrid.IsCurrentCellDirty)
                _dependenciesGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _dependenciesGrid.CellValueChanged += DependenciesGrid_CellValueChanged;
        _dependenciesGrid.CellFormatting += DependenciesGrid_CellFormatting;
        _dependenciesGrid.DataError += (_, e) =>
        {
            e.ThrowException = false;
            AppendLog("WARN", "A version dropdown value could not be displayed. Refresh the analysis if the problem persists.");
        };
        _gridReady = true;
    }

    private void AddTextColumn(string name, string header, int width)
    {
        _dependenciesGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = name,
            HeaderText = header,
            Width = width,
            SortMode = DataGridViewColumnSortMode.Automatic,
            ReadOnly = true
        });
    }

    private void BrowseButton_Click(object? sender, EventArgs e)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Select build.gradle",
            Filter = "Gradle build files (build.gradle; build.gradle.kts)|build.gradle;build.gradle.kts|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (File.Exists(_filePathTextBox.Text))
            dialog.InitialDirectory = Path.GetDirectoryName(_filePathTextBox.Text);
        if (dialog.ShowDialog(this) == DialogResult.OK)
            _filePathTextBox.Text = dialog.FileName;
    }

    private async Task AnalyzeButton_ClickAsync()
    {
        if (_busy)
            return;

        string path = _filePathTextBox.Text.Trim().Trim('"');
        if (!File.Exists(path))
        {
            MessageBox.Show(this, "Select an existing build.gradle or build.gradle.kts file.", "File not found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        if (!Path.GetFileName(path).Equals("build.gradle", StringComparison.OrdinalIgnoreCase) &&
            !Path.GetFileName(path).Equals("build.gradle.kts", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "The selected file must be named build.gradle or build.gradle.kts.", "Invalid file", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _operationCts?.Cancel();
        _operationCts = new CancellationTokenSource();
        CancellationToken token = _operationCts.Token;
        SetBusy(true, "Reading build.gradle...");
        _logTextBox.Clear();
        _dependenciesGrid.Rows.Clear();
        _displayDependencies.Clear();
        _pendingSelections.Clear();
        RenderPendingChanges();
        AppendLog("INFO", $"Reading file: {path}");
        AppendLog("INFO", "No Gradle executable, Wrapper, Java process, build script, or project task will be started.");

        try
        {
            string text = await File.ReadAllTextAsync(path, token);
            GradleFileAnalysis parsed = BuildGradleParser.Parse(path, text);
            _analysis = parsed;
            _currentManagedVersions = new Dictionary<string, string>();
            _managedVersions = new Dictionary<string, string>();
            _currentBomLoaded = false;
            _filePathTextBox.Text = parsed.FilePath;

            AppendLog("SUCCESS", $"Read {text.Length:N0} characters from build.gradle.");
            _displayDependencies = new List<DependencyItem>(parsed.Dependencies);
            AppendLog("INFO", $"Found {parsed.Dependencies.Count} explicit external dependency declarations.");
            AppendLog("INFO", parsed.HasDependencyManagementPlugin
                ? "io.spring.dependency-management plugin was found. Spring Boot BOM management will be considered."
                : "io.spring.dependency-management plugin was not found. Boot BOM recommendations are shown as reference only.");

            foreach (string warning in parsed.Warnings)
                AppendLog("WARN", warning);

            await EnsureSpringBootSelectionAsync(parsed.SpringBootVersion, token);
            await LoadBomAndRefreshDependenciesAsync(token);
        }
        catch (OperationCanceledException)
        {
            AppendLog("WARN", "Analysis cancelled.");
            _statusLabel.Text = "Cancelled";
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", ex.ToString());
            _statusLabel.Text = "Analysis failed — see Activity log";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async Task LoadSpringBootVersionsAsync()
    {
        try
        {
            AppendLog("INFO", "Loading Spring Boot Gradle Plugin versions from Maven Central...");
            IReadOnlyList<string> versions = await _maven.GetVersionsAsync(SpringBootPluginGroup, SpringBootPluginArtifact, CancellationToken.None);
            _suppressBootEvent = true;
            string? previous = _springBootComboBox.SelectedItem as string;
            _springBootComboBox.Items.Clear();
            foreach (string version in versions.Reverse())
                _springBootComboBox.Items.Add(version);
            if (previous is not null && _springBootComboBox.Items.Contains(previous))
                _springBootComboBox.SelectedItem = previous;
            _suppressBootEvent = false;
            _springBootComboBox.Enabled = true;
            AppendLog("SUCCESS", $"Loaded {versions.Count} Spring Boot versions.");
        }
        catch (Exception ex)
        {
            _suppressBootEvent = false;
            AppendLog("ERROR", $"Could not load Spring Boot versions: {ex.Message}");
            _bootLabel.Text = "Online version list unavailable";
        }
    }

    private async Task EnsureSpringBootSelectionAsync(string? detectedVersion, CancellationToken token)
    {
        if (_springBootComboBox.Items.Count == 0)
            await LoadSpringBootVersionsAsync();

        _suppressBootEvent = true;
        if (!string.IsNullOrWhiteSpace(detectedVersion))
        {
            if (!_springBootComboBox.Items.Contains(detectedVersion))
                _springBootComboBox.Items.Insert(0, detectedVersion);
            _springBootComboBox.SelectedItem = detectedVersion;
            _bootLabel.Text = "Detected in plugins {}";
        }
        else if (_springBootComboBox.Items.Count > 0 && _springBootComboBox.SelectedIndex < 0)
        {
            _springBootComboBox.SelectedIndex = 0;
            _bootLabel.Text = "No Spring Boot version detected; latest release selected as reference";
        }
        _springBootComboBox.Enabled = _springBootComboBox.Items.Count > 0;
        _suppressBootEvent = false;
        await Task.CompletedTask;
    }

    private async void SpringBootComboBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressBootEvent || _analysis is null || _busy || _springBootComboBox.SelectedItem is not string)
            return;

        _operationCts?.Cancel();
        _operationCts = new CancellationTokenSource();
        SetBusy(true, "Loading selected Spring Boot BOM...");
        try
        {
            await LoadBomAndRefreshDependenciesAsync(_operationCts.Token);
        }
        catch (OperationCanceledException)
        {
            AppendLog("WARN", "BOM refresh cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", ex.ToString());
            _statusLabel.Text = "BOM analysis failed — see Activity log";
        }
        finally { SetBusy(false); }
    }

    private async Task LoadBomAndRefreshDependenciesAsync(CancellationToken token)
    {
        if (_analysis is null)
            return;

        string? bootVersion = _springBootComboBox.SelectedItem as string;
        _managedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? originalBootVersion = _analysis.SpringBootVersion;

        // Preserve the version set implied by the original build.gradle plugin version.
        // Changing the Boot ComboBox changes recommendations only, never the "Current version" column.
        if (!_currentBomLoaded)
        {
            if (!string.IsNullOrWhiteSpace(originalBootVersion) && _analysis.HasDependencyManagementPlugin)
            {
                try
                {
                    AppendLog("INFO", $"Loading original BOM {originalBootVersion} to determine current BOM-managed versions...");
                    _currentManagedVersions = await _bomResolver.ResolveSpringBootBomAsync(originalBootVersion, _analysis.PropertyOverrides, token);
                    _currentBomLoaded = true;
                }
                catch (Exception ex)
                {
                    AppendLog("WARN", $"Could not resolve the original Spring Boot BOM {originalBootVersion}: {ex.Message}");
                }
            }
            else
            {
                _currentManagedVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _currentBomLoaded = true;
                if (!_analysis.HasDependencyManagementPlugin)
                    AppendLog("WARN", "No io.spring.dependency-management plugin detected. The selected Spring Boot BOM is treated as a recommendation only, not as the project's confirmed current version management.");
            }
        }

        if (!string.IsNullOrWhiteSpace(bootVersion))
        {
            _bootLabel.Text = $"Loading BOM {bootVersion}...";
            AppendLog("INFO", $"Resolving selected Spring Boot dependency BOM {bootVersion}...");
            if (_analysis.HasDependencyManagementPlugin && originalBootVersion is not null &&
                originalBootVersion.Equals(bootVersion, StringComparison.OrdinalIgnoreCase) && _currentBomLoaded)
            {
                _managedVersions = _currentManagedVersions;
            }
            else
            {
                try
                {
                    _managedVersions = await _bomResolver.ResolveSpringBootBomAsync(bootVersion, _analysis.PropertyOverrides, token);
                }
                catch (Exception ex)
                {
                    AppendLog("ERROR", $"Could not resolve selected Spring Boot BOM {bootVersion}: {ex.Message}");
                    _bootLabel.Text = "BOM unavailable — recommendations may be incomplete";
                }
            }
            AppendLog("SUCCESS", $"Selected BOM {bootVersion}: {_managedVersions.Count:N0} managed artifact versions.");
        }
        else
        {
            _bootLabel.Text = "Spring Boot version not detected";
        }

        _displayDependencies = new List<DependencyItem>(_analysis.Dependencies);
        if (_hiddenDependenciesCheckBox.Checked)
        {
            AppendLog("INFO", "Hidden dependency analysis enabled. Resolving transitive dependencies from Maven POM files...");
            IReadOnlyList<DependencyItem> hidden = await _hiddenDependencyResolver.ResolveAsync(
                _analysis.Dependencies,
                _currentManagedVersions,
                _managedVersions,
                token);
            _displayDependencies.AddRange(hidden);
        }

        await LoadArtifactMetadataAsync(_displayDependencies, token);
        RenderDependencies();

        int managedCount = _displayDependencies.Count(dependency => dependency.BomVersion is not null);
        int unknownCount = _displayDependencies.Count(dependency => dependency.IsUnverified);
        int hiddenCount = _displayDependencies.Count(dependency => dependency.Scope == "Hidden");
        _statusLabel.Text = $"{_analysis.Dependencies.Count} explicit | {hiddenCount} hidden | {managedCount} BOM-managed | {unknownCount} unverified";
        if (!string.IsNullOrWhiteSpace(bootVersion) && _bootLabel.Text.StartsWith("Loading", StringComparison.Ordinal))
            _bootLabel.Text = $"Selected BOM {bootVersion} | file plugin: {_analysis.SpringBootVersion ?? "not detected"}";
    }

    private async Task LoadArtifactMetadataAsync(IReadOnlyList<DependencyItem> dependencies, CancellationToken token)
    {
        var unique = dependencies
            .GroupBy(dependency => $"{dependency.Group}:{dependency.Artifact}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
        using var semaphore = new SemaphoreSlim(5, 5);
        int completed = 0;

        await Task.WhenAll(unique.Select(async dependency =>
        {
            await semaphore.WaitAsync(token);
            try
            {
                string ga = $"{dependency.Group}:{dependency.Artifact}";
                AppendLog("INFO", $"Querying Maven Central: {ga}");
                IReadOnlyList<string> versions = await _maven.GetVersionsAsync(dependency.Group, dependency.Artifact, token);
                string? managed = _managedVersions.TryGetValue(ga, out string? found) ? found : null;

                foreach (DependencyItem sameArtifact in dependencies.Where(item =>
                             item.Group.Equals(dependency.Group, StringComparison.OrdinalIgnoreCase) &&
                             item.Artifact.Equals(dependency.Artifact, StringComparison.OrdinalIgnoreCase)))
                {
                    sameArtifact.AvailableVersions = versions;
                    if (_currentManagedVersions.TryGetValue(ga, out string? currentManaged))
                        sameArtifact.CurrentManagedVersion = currentManaged;
                    sameArtifact.BomVersion = managed;
                    sameArtifact.MetadataError = null;
                }
                AppendLog("SUCCESS", $"{ga}: {versions.Count} published versions" + (managed is null ? "; not listed in selected BOM." : $"; BOM recommends {managed}."));
            }
            catch (Exception ex)
            {
                foreach (DependencyItem sameArtifact in dependencies.Where(item =>
                             item.Group.Equals(dependency.Group, StringComparison.OrdinalIgnoreCase) &&
                             item.Artifact.Equals(dependency.Artifact, StringComparison.OrdinalIgnoreCase)))
                {
                    sameArtifact.MetadataError = ex.Message;
                    string ga = $"{sameArtifact.Group}:{sameArtifact.Artifact}";
                    if (_currentManagedVersions.TryGetValue(ga, out string? currentManaged))
                        sameArtifact.CurrentManagedVersion = currentManaged;
                    sameArtifact.BomVersion = _managedVersions.TryGetValue(ga, out string? managed) ? managed : null;
                }
                AppendLog("WARN", $"Could not verify {dependency.Group}:{dependency.Artifact}: {ex.Message}");
            }
            finally
            {
                int count = Interlocked.Increment(ref completed);
                SetStatusFromWorker($"Checking Maven Central: {count}/{unique.Count} artifacts...");
                semaphore.Release();
            }
        }));
    }

    private void RenderDependencies()
    {
        if (!_gridReady || _analysis is null)
            return;

        _renderingGrid = true;
        _dependenciesGrid.Rows.Clear();
        foreach (DependencyItem dependency in _displayDependencies)
        {
            string bomVersion = dependency.BomVersion ?? "";
            string currentVersion = dependency.CurrentVersion;
            string requested = dependency.RequestedVersion;
            int rowIndex = _dependenciesGrid.Rows.Add(
                dependency.Group,
                dependency.DisplayArtifact,
                dependency.DisplayScope,
                currentVersion,
                requested,
                bomVersion);

            List<VersionOption> options = CreateVersionOptions(dependency);
            var cell = (DataGridViewComboBoxCell)_dependenciesGrid.Rows[rowIndex].Cells["SelectVersion"];
            cell.DataSource = options;
            cell.DisplayMember = nameof(VersionOption.Display);
            cell.ValueMember = nameof(VersionOption.Version);
            cell.FlatStyle = FlatStyle.Flat;
            cell.DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton;
            _dependenciesGrid.Rows[rowIndex].Cells["OriginalLine"].Value = dependency.OriginalLine;
            _dependenciesGrid.Rows[rowIndex].Tag = dependency;

            string pendingKey = GetPendingKey(dependency);
            bool hasPendingSelection = _pendingSelections.TryGetValue(pendingKey, out string? pending);
            if (hasPendingSelection && !options.Any(option => option.Version.Equals(pending, StringComparison.OrdinalIgnoreCase)))
                options.Add(new VersionOption { Version = pending! });
            string selected = hasPendingSelection ? pending! : DetermineInitialSelection(dependency, options);
            dependency.SelectedVersion = selected;
            dependency.HasPendingChange = hasPendingSelection;
            if (selected.Length > 0)
                cell.Value = selected;

            if (dependency.IsUnverified)
            {
                _dependenciesGrid.Rows[rowIndex].DefaultCellStyle.ForeColor = Color.DarkGoldenrod;
                var reasons = new[] { dependency.ParseWarning, dependency.MetadataError,
                    dependency.BomVersion is null ? "Not managed by the selected Spring Boot BOM; compatibility is not established by the BOM." : null }
                    .Where(value => !string.IsNullOrWhiteSpace(value));
                _dependenciesGrid.Rows[rowIndex].Cells["Artifact"].ToolTipText = string.Join(Environment.NewLine, reasons);
            }
            if (dependency.Scope == "Hidden" && !string.IsNullOrWhiteSpace(dependency.ResolutionPath))
                _dependenciesGrid.Rows[rowIndex].Cells["Scope"].ToolTipText = "Transitive path: " + dependency.ResolutionPath;

            string versionSource = dependency.Scope == "Hidden" ? "Resolved current version" : "Explicitly requested version";
            if (dependency.IsIncompatibleWithBom)
            {
                _dependenciesGrid.Rows[rowIndex].Cells["Version"].Style.ForeColor = Color.Firebrick;
                _dependenciesGrid.Rows[rowIndex].Cells["Version"].ToolTipText = $"{versionSource} is on a different major.minor release line than the selected Spring Boot BOM version.";
            }
            else if (dependency.IsOlderPatchThanBom)
            {
                _dependenciesGrid.Rows[rowIndex].Cells["Version"].Style.ForeColor = Color.DarkGoldenrod;
                _dependenciesGrid.Rows[rowIndex].Cells["Version"].ToolTipText = $"{versionSource} is older than the version managed by the selected Spring Boot BOM.";
            }
        }
        _renderingGrid = false;
        RenderPendingChanges();
    }

    private static List<VersionOption> CreateVersionOptions(DependencyItem dependency)
    {
        var candidates = new List<string>();
        string? managed = dependency.BomVersion;
        string? current = dependency.RequestedVersion;

        if (!string.IsNullOrWhiteSpace(managed))
        {
            candidates.Add(managed);
            candidates.AddRange(FilterSameMaintenanceLine(dependency.AvailableVersions, managed));
        }
        else
        {
            // The artifact is not managed by this BOM; list published versions while the row remains highlighted as unverified.
            candidates.AddRange(dependency.AvailableVersions.Reverse().Take(150));
        }

        if (managed is null && !string.IsNullOrWhiteSpace(current) && dependency.AvailableVersions.Contains(current, StringComparer.OrdinalIgnoreCase))
            candidates.Add(current);

        return candidates
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value => new VersionOption
            {
                Version = value,
                IsBomPreferred = managed is not null && value.Equals(managed, StringComparison.OrdinalIgnoreCase)
            })
            .ToList();
    }

    private void RenderPendingChanges()
    {
        if (_pendingChangesTextBox.IsDisposed)
            return;

        List<PendingChange> pending = GetPendingChanges();
        _pendingChangesTitle.Text = $"Pending changes ({pending.Count})";
        _pendingChangesTextBox.Text = string.Join(Environment.NewLine, pending.Select(item => item.Declaration));
        _applyPendingChangesButton.Enabled = !_busy && pending.Count > 0;
    }

    private List<PendingChange> GetPendingChanges()
    {
        var result = new List<PendingChange>();
        foreach (DependencyItem dependency in _displayDependencies
                     .Where(item => item.HasPendingChange && !string.IsNullOrWhiteSpace(item.SelectedVersion)))
        {
            try
            {
                string declaration = BuildPendingGradleLine(dependency, dependency.SelectedVersion);
                result.Add(new PendingChange(
                    dependency,
                    dependency.SelectedVersion,
                    declaration,
                    GetPendingKey(dependency)));
            }
            catch (Exception ex)
            {
                AppendLog("ERROR", $"Could not prepare a Gradle line for {dependency.Group}:{dependency.Artifact}: {ex.Message}");
            }
        }
        return result;
    }

    private string BuildPendingGradleLine(DependencyItem dependency, string version)
    {
        if (dependency.Scope.Equals("Explicit", StringComparison.OrdinalIgnoreCase))
            return ReplaceVersionInExplicitLine(dependency, version);

        string coordinate = $"{dependency.Group}:{dependency.Artifact}:{version}";
        return _analysis?.FilePath.EndsWith(".kts", StringComparison.OrdinalIgnoreCase) == true
            ? $"    implementation(\"{coordinate}\")"
            : $"    implementation '{coordinate}'";
    }

    private static string ReplaceVersionInExplicitLine(DependencyItem dependency, string version) =>
        ReplaceVersionInExplicitLine(dependency.OriginalLine, dependency, version);

    private static string ReplaceVersionInExplicitLine(string sourceLine, DependencyItem dependency, string version)
    {
        string coordinate = $"{dependency.Group}:{dependency.Artifact}";
        string pattern = $@"(?<![A-Za-z0-9_.-]){Regex.Escape(coordinate)}(?<version>:[^:@""'\s)]+)?(?<extension>@[^:""'\s)]+)?";
        Match match = Regex.Match(sourceLine, pattern);
        if (!match.Success)
            throw new InvalidOperationException($"The original dependency coordinates {coordinate} could not be found in the source line. Re-run the analysis.");

        string replacement = coordinate + ":" + version + match.Groups["extension"].Value;
        return sourceLine[..match.Index] + replacement + sourceLine[(match.Index + match.Length)..];
    }

    private async Task ApplyPendingChangesAsync()
    {
        if (_analysis is null || _busy || _fileUpdateInProgress)
            return;

        List<PendingChange> pending = GetPendingChanges();
        if (pending.Count == 0)
            return;

        _fileUpdateInProgress = true;
        SetBusy(true, "Updating build.gradle...");
        string path = _analysis.FilePath;
        try
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("The selected build.gradle file no longer exists.", path);

            string source = await File.ReadAllTextAsync(path);
            string newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" :
                source.Contains('\n') ? "\n" : source.Contains('\r') ? "\r" : Environment.NewLine;
            string[] originalLines = source.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
            string[] updatedLines = (string[])originalLines.Clone();
            var updatedLineNumbers = new Dictionary<DependencyItem, int>();

            // Resolve every explicit line against the untouched source first, then apply edits
            // to the working copy. This also supports more than one dependency on a single line.
            foreach (PendingChange change in pending.Where(item =>
                         item.Dependency.Scope.Equals("Explicit", StringComparison.OrdinalIgnoreCase)))
            {
                DependencyItem dependency = change.Dependency;
                int lineIndex = dependency.OriginalLineNumber - 1;
                if (lineIndex < 0 || lineIndex >= originalLines.Length ||
                    !originalLines[lineIndex].Equals(dependency.OriginalLine, StringComparison.Ordinal))
                {
                    int[] matches = Enumerable.Range(0, originalLines.Length)
                        .Where(index => originalLines[index].Equals(dependency.OriginalLine, StringComparison.Ordinal))
                        .ToArray();
                    if (matches.Length != 1)
                        throw new InvalidOperationException($"The original line for {dependency.Group}:{dependency.Artifact} has changed or is ambiguous. Re-run the analysis before updating the file.");
                    lineIndex = matches[0];
                }

                updatedLines[lineIndex] = ReplaceVersionInExplicitLine(updatedLines[lineIndex], dependency, change.Version);
                updatedLineNumbers[dependency] = lineIndex + 1;
            }

            string updatedSource = string.Join(newline, updatedLines);
            List<PendingChange> hiddenChanges = pending.Where(item =>
                item.Dependency.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase)).ToList();

            if (hiddenChanges.Count > 0)
            {
                GradleFileAnalysis latest = BuildGradleParser.Parse(path, source);
                foreach (PendingChange change in hiddenChanges)
                {
                    DependencyItem dependency = change.Dependency;
                    if (latest.Dependencies.Any(item =>
                            item.Group.Equals(dependency.Group, StringComparison.OrdinalIgnoreCase) &&
                            item.Artifact.Equals(dependency.Artifact, StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidOperationException($"{dependency.Group}:{dependency.Artifact} has already been added to build.gradle. Re-run the analysis to refresh the dependency list.");
                }

                string trimmedSource = updatedSource.TrimEnd('\r', '\n');
                string separator = trimmedSource.Length == 0 ? "" : newline + newline;
                string declarations = string.Join(newline, hiddenChanges.Select(item => item.Declaration));
                string block = "dependencies {" + newline + declarations + newline + "}";
                updatedSource = trimmedSource + separator + block + newline;

                int blockPosition = updatedSource.Length - block.Length;
                int declarationOffset = block.IndexOf(hiddenChanges[0].Declaration, StringComparison.Ordinal);
                int firstLinePosition = blockPosition + declarationOffset;
                int firstLineNumber = Regex.Matches(updatedSource[..firstLinePosition], @"\r\n|\r|\n").Count + 1;
                for (int i = 0; i < hiddenChanges.Count; i++)
                    updatedLineNumbers[hiddenChanges[i].Dependency] = firstLineNumber + i;
            }

            await File.WriteAllTextAsync(path, updatedSource);

            foreach (PendingChange change in pending)
            {
                DependencyItem dependency = change.Dependency;
                dependency.OriginalLineNumber = updatedLineNumbers[dependency];
                dependency.OriginalLine = dependency.Scope.Equals("Explicit", StringComparison.OrdinalIgnoreCase)
                    ? updatedLines[dependency.OriginalLineNumber - 1]
                    : change.Declaration;
                dependency.RequestedVersion = change.Version;
                dependency.SelectedVersion = change.Version;
                dependency.CurrentManagedVersion = change.Version;
                dependency.HasPendingChange = false;
                _pendingSelections.Remove(change.PendingKey);

                if (dependency.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase))
                {
                    dependency.Scope = "Explicit";
                    dependency.Configuration = "implementation";
                    if (!_analysis.Dependencies.Contains(dependency))
                        _analysis.Dependencies.Add(dependency);
                }

                UpdateDependencyGridRow(dependency);
                AppendLog("SUCCESS", $"Applied {dependency.Group}:{dependency.Artifact}:{change.Version} to build.gradle.");
            }

            RenderPendingChanges();
            int hiddenCount = _displayDependencies.Count(item => item.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase));
            _statusLabel.Text = $"{_analysis.Dependencies.Count} explicit | {hiddenCount} hidden | {_displayDependencies.Count(item => item.BomVersion is not null)} BOM-managed";
            AppendLog("SUCCESS", $"Applied {pending.Count} pending change(s) to build.gradle.");
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", $"Could not update build.gradle: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Automatic update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _fileUpdateInProgress = false;
            SetBusy(false);
        }
    }

    private static string GetPendingKey(DependencyItem dependency)
    {
        string coordinate = $"{dependency.Group}:{dependency.Artifact}";
        return dependency.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase)
            ? "Hidden|" + coordinate
            : $"Explicit|{dependency.Configuration}|{dependency.OriginalLineNumber}|{coordinate}";
    }

    private void UpdateDependencyGridRow(DependencyItem dependency)
    {
        foreach (DataGridViewRow row in _dependenciesGrid.Rows)
        {
            if (!ReferenceEquals(row.Tag, dependency))
                continue;

            row.Cells["Scope"].Value = dependency.DisplayScope;
            row.Cells["Version"].Value = dependency.CurrentVersion;
            row.Cells["Requested"].Value = dependency.RequestedVersion;
            row.Cells["OriginalLine"].Value = dependency.OriginalLine;
            row.Cells["Scope"].ToolTipText = dependency.Scope == "Hidden" ? "Transitive path: " + dependency.ResolutionPath : "";

            string versionSource = dependency.Scope == "Hidden" ? "Resolved current version" : "Explicitly requested version";
            if (dependency.IsIncompatibleWithBom)
            {
                row.Cells["Version"].Style.ForeColor = Color.Firebrick;
                row.Cells["Version"].ToolTipText = $"{versionSource} is on a different major.minor release line than the selected Spring Boot BOM version.";
            }
            else if (dependency.IsOlderPatchThanBom)
            {
                row.Cells["Version"].Style.ForeColor = Color.DarkGoldenrod;
                row.Cells["Version"].ToolTipText = $"{versionSource} is older than the version managed by the selected Spring Boot BOM.";
            }
            else
            {
                row.Cells["Version"].Style.ForeColor = _dependenciesGrid.DefaultCellStyle.ForeColor;
                row.Cells["Version"].ToolTipText = "";
            }
            break;
        }
    }

    private static IEnumerable<string> FilterSameMaintenanceLine(IReadOnlyList<string> versions, string managedVersion)
    {
        Match managed = Regex.Match(managedVersion, @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?<suffix>[-+].*)?$");
        if (!managed.Success)
            return Array.Empty<string>();

        int major = int.Parse(managed.Groups["major"].Value);
        int minor = int.Parse(managed.Groups["minor"].Value);

        // Include every published GA patch in the BOM-managed major.minor line.
        // Requiring patch >= BOM patch incorrectly leaves only the BOM version
        // when it is the newest published patch.
        return versions.Where(version =>
        {
            Match candidate = Regex.Match(version, @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$");
            return candidate.Success &&
                   int.Parse(candidate.Groups["major"].Value) == major &&
                   int.Parse(candidate.Groups["minor"].Value) == minor;
        }).OrderByDescending(ParsePatch);
    }

    private static int ParsePatch(string version)
    {
        Match match = Regex.Match(version, @"^\d+\.\d+\.(?<patch>\d+)$");
        return match.Success && int.TryParse(match.Groups["patch"].Value, out int patch) ? patch : 0;
    }

    private static string DetermineInitialSelection(DependencyItem dependency, IReadOnlyList<VersionOption> options)
    {
        if (!string.IsNullOrWhiteSpace(dependency.RequestedVersion) && options.Any(option => option.Version == dependency.RequestedVersion))
            return dependency.RequestedVersion;
        if (!string.IsNullOrWhiteSpace(dependency.BomVersion) && options.Any(option => option.Version == dependency.BomVersion))
            return dependency.BomVersion;
        return options.FirstOrDefault()?.Version ?? "";
    }

    private void DependenciesGrid_CellValueChanged(object? sender, DataGridViewCellEventArgs e)
    {
        if (_renderingGrid || e.RowIndex < 0 || e.ColumnIndex < 0 || _dependenciesGrid.Columns[e.ColumnIndex].Name != "SelectVersion")
            return;
        if (_dependenciesGrid.Rows[e.RowIndex].Tag is not DependencyItem dependency)
            return;
        string? selected = _dependenciesGrid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value?.ToString();
        if (string.IsNullOrWhiteSpace(selected))
            return;

        dependency.SelectedVersion = selected;
        string key = $"{dependency.Group}:{dependency.Artifact}";
        string pendingKey = GetPendingKey(dependency);
        dependency.HasPendingChange = !selected.Equals(dependency.CurrentVersion, StringComparison.OrdinalIgnoreCase);
        if (dependency.HasPendingChange)
            _pendingSelections[pendingKey] = selected;
        else
            _pendingSelections.Remove(pendingKey);

        AppendLog("CHOICE", $"Selected {selected} for {key}. build.gradle was not changed.");
        RenderPendingChanges();
    }

    private void DependenciesGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || _dependenciesGrid.Rows[e.RowIndex].Tag is not DependencyItem dependency)
            return;
        if (dependency.IsUnverified)
            e.CellStyle.ForeColor = Color.DarkGoldenrod;
    }

    private async Task RefreshOnlineDataAsync()
    {
        if (_busy)
            return;
        _operationCts?.Cancel();
        _operationCts = new CancellationTokenSource();
        SetBusy(true, "Refreshing Maven Central metadata...");
        try
        {
            AppendLog("INFO", "Clearing the local Maven metadata/BOM cache...");
            await _cache.ClearAsync(_operationCts.Token);
            AppendLog("SUCCESS", "Local HTTP cache cleared.");
            if (_analysis is not null)
            {
                _currentManagedVersions = new Dictionary<string, string>();
                _currentBomLoaded = false;
            }
            await LoadSpringBootVersionsAsync();
            if (_analysis is not null)
                await LoadBomAndRefreshDependenciesAsync(_operationCts.Token);
        }
        catch (OperationCanceledException)
        {
            AppendLog("WARN", "Refresh cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", ex.ToString());
        }
        finally { SetBusy(false); }
    }

    private void InvalidateAnalysisIfFileChanged()
    {
        if (_analysis is null)
            return;
        try
        {
            string current = Path.GetFullPath(_filePathTextBox.Text.Trim().Trim('"'));
            if (!current.Equals(_analysis.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                _analysis = null;
                _currentManagedVersions = new Dictionary<string, string>();
                _managedVersions = new Dictionary<string, string>();
                _currentBomLoaded = false;
                _dependenciesGrid.Rows.Clear();
                _displayDependencies.Clear();
                _pendingSelections.Clear();
                RenderPendingChanges();
                _bootLabel.Text = "File changed — analyze again";
                _statusLabel.Text = "File selection changed";
            }
        }
        catch
        {
            _analysis = null;
            _currentManagedVersions = new Dictionary<string, string>();
            _managedVersions = new Dictionary<string, string>();
            _currentBomLoaded = false;
            _dependenciesGrid.Rows.Clear();
            _displayDependencies.Clear();
            _pendingSelections.Clear();
            RenderPendingChanges();
        }
    }

    private void SetBusy(bool busy, string? status = null)
    {
        _busy = busy;
        _browseButton.Enabled = !busy;
        _analyzeButton.Enabled = !busy;
        _refreshButton.Enabled = !busy;
        _springBootComboBox.Enabled = !busy && _springBootComboBox.Items.Count > 0;
        _hiddenDependenciesCheckBox.Enabled = !busy;
        _filePathTextBox.Enabled = !busy;
        _dependenciesGrid.Enabled = !busy;
        _pendingChangesTextBox.Enabled = !busy;
        _applyPendingChangesButton.Enabled = !busy && _pendingChangesTextBox.TextLength > 0;
        if (!string.IsNullOrWhiteSpace(status))
            _statusLabel.Text = status;
        else if (!busy && _statusLabel.Text.Contains("...", StringComparison.Ordinal))
            _statusLabel.Text = "Ready";
    }

    private void SetStatusFromWorker(string message)
    {
        if (IsDisposed || Disposing)
            return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => _statusLabel.Text = message)); }
            catch (InvalidOperationException) { }
        }
        else
        {
            _statusLabel.Text = message;
        }
    }

    private void AppendLog(string category, string message)
    {
        if (IsDisposed || Disposing)
            return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => AppendLog(category, message))); }
            catch (InvalidOperationException) { }
            return;
        }

        string timestamp = DateTime.Now.ToString("HH:mm:ss");
        Color color = category switch
        {
            "ERROR" => Color.Salmon,
            "WARN" => Color.Khaki,
            "SUCCESS" => Color.LightGreen,
            "CHOICE" => Color.LightSkyBlue,
            _ => Color.Gainsboro
        };
        _logTextBox.SelectionStart = _logTextBox.TextLength;
        _logTextBox.SelectionLength = 0;
        _logTextBox.SelectionColor = color;
        _logTextBox.AppendText($"[{timestamp}] [{category}] {message}{Environment.NewLine}");
        _logTextBox.SelectionColor = _logTextBox.ForeColor;
        _logTextBox.SelectionStart = _logTextBox.TextLength;
        _logTextBox.ScrollToCaret();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _operationCts?.Cancel();
            _operationCts?.Dispose();
            _maven.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record PendingChange(
        DependencyItem Dependency,
        string Version,
        string Declaration,
        string PendingKey);
}
