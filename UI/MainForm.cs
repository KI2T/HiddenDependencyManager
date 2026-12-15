using System.Text.RegularExpressions;
using System.Xml.Linq;
using HiddenDependencyManager.Models;
using HiddenDependencyManager.Services;
using HiddenDependencyManager.Storage;

namespace HiddenDependencyManager.UI;

internal sealed class MainForm : Form
{
    private const string SpringBootPluginGroup = "org.springframework.boot";
    private const string SpringBootPluginArtifact = "spring-boot-gradle-plugin";
    private const string SpringBootBomArtifact = "spring-boot-dependencies";
    private string? _loadedBootArtifact;

    private readonly TextBox _filePathTextBox = new();
    private readonly Button _browseButton = new();
    private readonly Button _analyzeButton = new();
    private readonly Button _refreshButton = new();
    private readonly Button _visibleColumnsButton = new();
    private readonly ComboBox _springBootComboBox = new();
    private readonly ComboBox _buildJdkComboBox = new();
    private readonly ComboBox _targetRuntimeComboBox = new();
    private readonly CheckBox _hiddenDependenciesCheckBox = new();
    private readonly CheckBox _javaCompatibilityCheckBox = new();
    private readonly JavaReleaseCatalog _javaReleaseCatalog = new();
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
    private BuildFileAnalysis? _analysis;
    private List<DependencyItem> _displayDependencies = [];
    private IReadOnlyDictionary<string, string> _currentManagedVersions = new Dictionary<string, string>();
    private IReadOnlyDictionary<string, string> _managedVersions = new Dictionary<string, string>();
    private bool _currentBomLoaded;
    private bool _busy;
    private bool _suppressBootEvent;
    private bool _suppressJavaEvents;
    private bool _gridReady;
    private bool _renderingGrid;
    private bool _fileUpdateInProgress;
    private readonly Dictionary<string, string> _pendingSelections = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _operationCts;

    public MainForm()
    {
        Text = "Hidden Dependency Manager — Gradle / Maven dependency analyzer";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1180, 700);
        Size = new Size(1580, 950);
        AutoScaleMode = AutoScaleMode.Dpi;

        StoragePaths.EnsureDirectories();
        _cache = new HttpCache(StoragePaths.DatabasePath);
        _maven = new MavenCentralClient(_cache, AppendLog);
        _bomResolver = new BomResolver(_maven, AppendLog);
        _hiddenDependencyResolver = new HiddenDependencyResolver(_maven, AppendLog);

        BuildLayout();
        ConfigureGrid();
        AppendLog("INFO", "Ready. Select build.gradle, build.gradle.kts, or pom.xml.");
        AppendLog("INFO", "The selected build file is modified only when you press Update automatically in Pending changes. The application never starts Gradle or Java.");
        AppendLog("INFO", "Hidden dependency mode resolves Maven POM metadata; it does not execute Gradle variant or conflict resolution.");
        Shown += async (_, _) =>
        {
            await LoadSpringBootVersionsAsync();
            await LoadJavaVersionsAsync();
        };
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
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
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
            Text = "Build file (build.gradle, build.gradle.kts, or pom.xml; automatic updates available)",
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
        _filePathTextBox.PlaceholderText = @"D:\Projects\MyApp\pom.xml";
        _filePathTextBox.Margin = new Padding(0, 2, 8, 2);
        _filePathTextBox.TextChanged += (_, _) => { InvalidateAnalysisIfFileChanged(); UpdateBuildModeUi(); };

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
            ColumnCount = 6,
            RowCount = 2,
            Padding = new Padding(8, 4, 8, 4),
            BackColor = SystemColors.ControlLight
        };
        platformPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        platformPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 190));
        platformPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 195));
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
        _javaCompatibilityCheckBox.Text = "Analyze Java compatibility";
        _javaCompatibilityCheckBox.Dock = DockStyle.Fill;
        _javaCompatibilityCheckBox.AutoSize = true;
        _javaCompatibilityCheckBox.Checked = false;
        _javaCompatibilityCheckBox.Enabled = false;
        _javaCompatibilityCheckBox.Margin = new Padding(6, 0, 4, 0);
        _javaCompatibilityCheckBox.CheckedChanged += JavaCompatibilityCheckBox_CheckedChanged;

        _bootLabel.Dock = DockStyle.Fill;
        _bootLabel.TextAlign = ContentAlignment.MiddleLeft;
        _bootLabel.Text = "Waiting for build file analysis";
        _bootLabel.ForeColor = SystemColors.GrayText;

        _refreshButton.Text = "Refresh online data";
        _refreshButton.Dock = DockStyle.Fill;
        _refreshButton.Enabled = true;
        _refreshButton.Click += async (_, _) => await RefreshOnlineDataAsync();

        ConfigureJavaComboBox(_buildJdkComboBox);
        ConfigureJavaComboBox(_targetRuntimeComboBox);
        _buildJdkComboBox.SelectedIndexChanged += JavaVersionComboBox_SelectedIndexChanged;
        _targetRuntimeComboBox.SelectedIndexChanged += JavaVersionComboBox_SelectedIndexChanged;

        var buildJdkLabel = new Label
        {
            Text = "Build JDK",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font, FontStyle.Bold)
        };
        var targetRuntimeLabel = new Label
        {
            Text = "Target Runtime",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font, FontStyle.Bold)
        };
        var javaHint = new Label
        {
            Text = "Bytecode compatibility check; JARs are downloaded only when enabled.",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = SystemColors.GrayText,
            AutoEllipsis = true
        };

        platformPanel.Controls.Add(bootTitle, 0, 0);
        platformPanel.Controls.Add(_springBootComboBox, 1, 0);
        platformPanel.Controls.Add(_hiddenDependenciesCheckBox, 2, 0);
        platformPanel.Controls.Add(_javaCompatibilityCheckBox, 3, 0);
        platformPanel.Controls.Add(_bootLabel, 4, 0);
        platformPanel.Controls.Add(_refreshButton, 5, 0);
        platformPanel.Controls.Add(buildJdkLabel, 0, 1);
        platformPanel.Controls.Add(_buildJdkComboBox, 1, 1);
        platformPanel.Controls.Add(targetRuntimeLabel, 2, 1);
        platformPanel.Controls.Add(_targetRuntimeComboBox, 3, 1);
        platformPanel.Controls.Add(javaHint, 4, 1);
        platformPanel.SetColumnSpan(javaHint, 2);

        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Orientation = Orientation.Horizontal,
            SplitterWidth = 6
        };
        var gridContainer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0)
        };
        gridContainer.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        gridContainer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var gridToolbar = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 2, 0, 2)
        };
        _visibleColumnsButton.Text = "Visible columns";
        _visibleColumnsButton.Width = 125;
        _visibleColumnsButton.Dock = DockStyle.Right;
        _visibleColumnsButton.Click += (_, _) => ShowVisibleColumnsDialog();
        gridToolbar.Controls.Add(_visibleColumnsButton);
        gridContainer.Controls.Add(gridToolbar, 0, 0);
        gridContainer.Controls.Add(_dependenciesGrid, 0, 1);
        split.Panel1.Controls.Add(gridContainer);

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

    private void ShowVisibleColumnsDialog()
    {
        var originalVisibility = _dependenciesGrid.Columns
            .Cast<DataGridViewColumn>()
            .ToDictionary(column => column.Name, column => column.Visible, StringComparer.OrdinalIgnoreCase);

        using var dialog = new Form
        {
            Text = "Visible columns",
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(360, 430)
        };

        var listPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            AutoScroll = true,
            Padding = new Padding(12, 10, 8, 8)
        };

        foreach (DataGridViewColumn column in _dependenciesGrid.Columns.Cast<DataGridViewColumn>().OrderBy(c => c.DisplayIndex))
        {
            var checkBox = new CheckBox
            {
                Text = column.HeaderText,
                Checked = column.Visible,
                AutoSize = true,
                Tag = column.Name,
                Margin = new Padding(3, 5, 3, 5)
            };
            checkBox.CheckedChanged += (_, _) =>
            {
                if (dialog.IsDisposed)
                    return;
                string columnName = (string)checkBox.Tag!;
                if (_dependenciesGrid.Columns.Contains(columnName))
                    _dependenciesGrid.Columns[columnName].Visible = checkBox.Checked;
            };
            listPanel.Controls.Add(checkBox);
        }

        var buttonsPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 48,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(8),
            WrapContents = false
        };
        var okButton = new Button { Text = "OK", Width = 85, DialogResult = DialogResult.OK };
        var cancelButton = new Button { Text = "Cancel", Width = 85, DialogResult = DialogResult.Cancel };
        buttonsPanel.Controls.Add(okButton);
        buttonsPanel.Controls.Add(cancelButton);
        dialog.Controls.Add(listPanel);
        dialog.Controls.Add(buttonsPanel);
        dialog.AcceptButton = okButton;
        dialog.CancelButton = cancelButton;

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            foreach ((string name, bool visible) in originalVisibility)
                if (_dependenciesGrid.Columns.Contains(name))
                    _dependenciesGrid.Columns[name].Visible = visible;
        }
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

        AddTextColumn("Group", "Group", 165);
        AddTextColumn("Artifact", "Artifact", 190);
        AddTextColumn("Scope", "Scope", 105);
        AddTextColumn("Version", "Current version", 105);
        AddTextColumn("Requested", "Requested", 95);
        AddTextColumn("BomVersion", "BOM version", 95);
        AddTextColumn("CompatibilityStatus", "Compatibility status", 210);
        AddTextColumn("CompatibleJava", "Compatible Java", 135);
        AddTextColumn("FoundOnline", "Found online", 85);

        var versionColumn = new DataGridViewComboBoxColumn
        {
            Name = "SelectVersion",
            HeaderText = "Select version",
            Width = 165,
            FlatStyle = FlatStyle.Flat,
            DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            ReadOnly = false
        };
        _dependenciesGrid.Columns.Add(versionColumn);
        AddTextColumn("OriginalLine", "Original declaration", 560);
        _dependenciesGrid.Columns["OriginalLine"].AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        _dependenciesGrid.Columns["OriginalLine"].MinimumWidth = 230;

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
            Title = "Select a build file",
            Filter = "Supported build files (pom.xml;build.gradle;build.gradle.kts)|pom.xml;build.gradle;build.gradle.kts|Maven POM (pom.xml)|pom.xml|Gradle build files|build.gradle;build.gradle.kts|All files (*.*)|*.*",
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
            MessageBox.Show(this, "Select pom.xml, build.gradle, or build.gradle.kts.", "File not found", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        bool isPom = Path.GetFileName(path).Equals("pom.xml", StringComparison.OrdinalIgnoreCase);
        bool isGradle = Path.GetFileName(path).Equals("build.gradle", StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(path).Equals("build.gradle.kts", StringComparison.OrdinalIgnoreCase);
        if (!isPom && !isGradle)
        {
            MessageBox.Show(this, "The selected file must be named pom.xml, build.gradle, or build.gradle.kts.", "Invalid file", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        _operationCts?.Cancel();
        _operationCts = new CancellationTokenSource();
        CancellationToken token = _operationCts.Token;
        SetBusy(true, isPom ? "Reading pom.xml..." : "Reading build.gradle...");
        _logTextBox.Clear();
        _dependenciesGrid.Rows.Clear();
        _displayDependencies.Clear();
        _pendingSelections.Clear();
        RenderPendingChanges();
        AppendLog("INFO", $"Reading file: {path}");
        AppendLog("INFO", "No Maven/Gradle executable, Wrapper, Java process, build script, plugin, or project task will be started.");

        try
        {
            string text = await File.ReadAllTextAsync(path, token);
            BuildFileAnalysis parsed = isPom ? PomFileParser.Parse(path, text) : BuildGradleParser.Parse(path, text);
            _analysis = parsed;
            ApplyDetectedJavaVersions(parsed);
            _currentManagedVersions = new Dictionary<string, string>();
            _managedVersions = new Dictionary<string, string>();
            _currentBomLoaded = false;
            _filePathTextBox.Text = parsed.FilePath;
            UpdateBuildModeUi();
            await LoadSpringBootVersionsAsync();

            AppendLog("SUCCESS", $"Read {text.Length:N0} characters from {(isPom ? "pom.xml" : "build.gradle") }.");
            _displayDependencies = new List<DependencyItem>(parsed.Dependencies);
            if (parsed.IsMavenPom)
                AppendLog("INFO", "Maven mode: hidden dependencies are resolved from direct project dependencies. Maven build plugins are listed separately and are not treated as application dependencies.");
            AppendLog("INFO", $"Found {parsed.Dependencies.Count} explicit Maven {(isPom ? "dependency/plugin" : "Gradle dependency")} declarations.");
            AppendLog("INFO", parsed.IsMavenPom
                ? (parsed.HasSpringBootBomManagement ? "Spring Boot parent/BOM detected in pom.xml." : "No Spring Boot parent/BOM detected in pom.xml.")
                : (parsed.HasSpringBootBomManagement ? "io.spring.dependency-management plugin was found. Spring Boot BOM management will be considered." : "io.spring.dependency-management plugin was not found. Boot BOM recommendations are shown as reference only."));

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

    private static void ConfigureJavaComboBox(ComboBox comboBox)
    {
        comboBox.Dock = DockStyle.Fill;
        comboBox.DropDownStyle = ComboBoxStyle.DropDownList;
        comboBox.Enabled = false;
        comboBox.IntegralHeight = false;
        comboBox.MaxDropDownItems = 18;
    }

    private void ApplyDetectedJavaVersions(BuildFileAnalysis analysis)
    {
        _suppressJavaEvents = true;
        try
        {
            int? buildJdk = DetectBuildJdkVersion();
            int? target = DetectTargetRuntimeVersion(analysis);
            SelectJavaVersion(_buildJdkComboBox, buildJdk?.ToString(), _buildJdkComboBox.Items.Cast<JavaVersionOption>().ToList());
            SelectJavaVersion(_targetRuntimeComboBox, target?.ToString(), _targetRuntimeComboBox.Items.Cast<JavaVersionOption>().ToList());
            AppendLog(buildJdk is null ? "WARN" : "INFO", buildJdk is null
                ? "Build JDK could not be detected from JAVA_HOME; select it manually."
                : $"Detected Build JDK {buildJdk} from JAVA_HOME.");
            AppendLog(target is null ? "WARN" : "INFO", target is null
                ? "Target Runtime could not be inferred from the build file; select it manually."
                : $"Detected Target Runtime Java {target} from build configuration.");
        }
        finally { _suppressJavaEvents = false; }
    }

    private static int? DetectBuildJdkVersion()
    {
        string? javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            string releaseFile = Path.Combine(javaHome, "release");
            if (File.Exists(releaseFile))
            {
                Match match = Regex.Match(File.ReadAllText(releaseFile), "(?m)^JAVA_VERSION=\"(?<v>[^\"]+)\"");
                if (match.Success && TryParseJavaFeature(match.Groups["v"].Value, out int version)) return version;
            }
        }

        // Maven toolchains.xml selects a compiler/toolchain JDK, not the JVM running Maven.
        // Do not mislabel it as the Build JDK. If JAVA_HOME is absent, leave the selector unset.
        return null;
    }

    private static int? DetectTargetRuntimeVersion(BuildFileAnalysis analysis)
    {
        string[] keys = analysis.IsMavenPom
            ? ["maven.compiler.release", "java.version", "maven.compiler.source", "maven.compiler.target"]
            : ["options.release", "targetCompatibility", "sourceCompatibility", "javaVersion", "toolchain.languageVersion"];
        foreach (string key in keys)
            if (analysis.PropertyOverrides.TryGetValue(key, out string? value) && TryParseJavaFeature(value, out int version))
                return version;
        return null;
    }

    private static bool TryParseJavaFeature(string value, out int version)
    {
        version = 0;
        string text = value.Trim();
        if (text.StartsWith("1.", StringComparison.Ordinal)) text = text[2..];
        Match match = Regex.Match(text, @"^(?<v>\d+)");
        return match.Success && int.TryParse(match.Groups["v"].Value, out version) && version >= 1 && version <= 99;
    }

    private async Task LoadJavaVersionsAsync()
    {
        string? previousBuild = (_buildJdkComboBox.SelectedItem as JavaVersionOption)?.Version.ToString();
        string? previousRuntime = (_targetRuntimeComboBox.SelectedItem as JavaVersionOption)?.Version.ToString();
        try
        {
            IReadOnlyList<JavaVersionOption> versions = await _javaReleaseCatalog.GetAvailableVersionsAsync(CancellationToken.None);
            _suppressJavaEvents = true;
            _buildJdkComboBox.Items.Clear();
            _targetRuntimeComboBox.Items.Clear();
            foreach (JavaVersionOption option in versions)
            {
                _buildJdkComboBox.Items.Add(option);
                _targetRuntimeComboBox.Items.Add(option);
            }

            SelectJavaVersion(_buildJdkComboBox, previousBuild, versions);
            SelectJavaVersion(_targetRuntimeComboBox, previousRuntime, versions);
            _suppressJavaEvents = false;

            AppendLog(_javaReleaseCatalog.LastLoadUsedFallback ? "WARN" : "SUCCESS",
                _javaReleaseCatalog.LastLoadUsedFallback
                    ? "Adoptium Java release list is unavailable; using the built-in Java version list."
                    : $"Loaded {versions.Count} Java feature releases from the Adoptium release catalog.");
        }
        catch (Exception ex)
        {
            _suppressJavaEvents = false;
            AppendLog("ERROR", $"Could not load Java versions: {ex.Message}");
        }
        finally
        {
            _buildJdkComboBox.Enabled = !_busy && _buildJdkComboBox.Items.Count > 0;
            _targetRuntimeComboBox.Enabled = !_busy && _targetRuntimeComboBox.Items.Count > 0;
        }
    }

    private static void SelectJavaVersion(ComboBox comboBox, string? previous, IReadOnlyList<JavaVersionOption> versions)
    {
        JavaVersionOption? selected = previous is not null
            ? versions.FirstOrDefault(option => option.Version.ToString() == previous)
            : null;
        if (selected is not null)
            comboBox.SelectedItem = comboBox.Items.Cast<JavaVersionOption>()
                .FirstOrDefault(option => option.Version == selected.Version);
        else
            comboBox.SelectedIndex = -1;
    }

    private async void JavaVersionComboBox_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressJavaEvents || !_javaCompatibilityCheckBox.Checked || _analysis is null || _busy)
            return;
        await RunJavaCompatibilityFromUiAsync("Rechecking dependencies for the selected Java versions...");
    }

    private void JavaCompatibilityCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_suppressJavaEvents)
            return;

        // This checkbox only controls whether the next explicit analysis downloads JARs.
        // It must never start network activity by itself.
        if (!_javaCompatibilityCheckBox.Checked)
            ClearJavaCompatibilityResults(_displayDependencies);
        RenderDependencies();
        UpdateJavaCompatibilitySummary();
    }

    private async Task RunJavaCompatibilityFromUiAsync(string status)
    {
        if (_analysis is null || !_javaCompatibilityCheckBox.Checked || _busy)
            return;

        _operationCts?.Cancel();
        _operationCts = new CancellationTokenSource();
        SetBusy(true, status);
        try
        {
            await AnalyzeJavaCompatibilityAsync(_displayDependencies, _operationCts.Token);
            RenderDependencies();
            UpdateJavaCompatibilitySummary();
        }
        catch (OperationCanceledException)
        {
            AppendLog("WARN", "Java compatibility analysis cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", $"Java compatibility analysis failed: {ex}");
            _statusLabel.Text = "Java compatibility analysis failed — see Activity log";
        }
        finally
        {
            SetBusy(false);
        }
    }

    private static int GetSelectedJavaVersion(ComboBox comboBox) =>
        comboBox.SelectedItem is JavaVersionOption option ? option.Version : -1;

    private async Task LoadSpringBootVersionsAsync()
    {
        try
        {
            string artifact = _analysis?.IsMavenPom == true ? SpringBootBomArtifact : SpringBootPluginArtifact;
            if (_loadedBootArtifact == artifact && _springBootComboBox.Items.Count > 0)
                return;
            AppendLog("INFO", $"Loading Spring Boot {(artifact == SpringBootBomArtifact ? "BOM" : "Gradle Plugin")} versions from Maven Central...");
            IReadOnlyList<string> versions = await _maven.GetVersionsAsync(SpringBootPluginGroup, artifact, CancellationToken.None);
            _loadedBootArtifact = artifact;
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
            _bootLabel.Text = _analysis?.IsMavenPom == true ? "Detected in Maven parent/BOM" : "Detected in plugins {}";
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
            if (_analysis.IsMavenPom)
            {
                _currentManagedVersions = await _bomResolver.ResolveMavenProjectManagedVersionsAsync(_analysis, token);
                _currentBomLoaded = true;
            }
            else if (!string.IsNullOrWhiteSpace(originalBootVersion) && _analysis.HasSpringBootBomManagement)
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
                if (!_analysis.HasSpringBootBomManagement)
                    AppendLog("WARN", "No io.spring.dependency-management plugin detected. The selected Spring Boot BOM is treated as a recommendation only, not as the project's confirmed current version management.");
            }
        }

        if (!string.IsNullOrWhiteSpace(bootVersion))
        {
            _bootLabel.Text = $"Loading BOM {bootVersion}...";
            AppendLog("INFO", $"Resolving selected Spring Boot dependency BOM {bootVersion}...");
            if (_analysis.HasSpringBootBomManagement && originalBootVersion is not null &&
                originalBootVersion.Equals(bootVersion, StringComparison.OrdinalIgnoreCase) && _currentBomLoaded)
            {
                _managedVersions = _currentManagedVersions;
            }
            else
            {
                try
                {
                    _managedVersions = await _bomResolver.ResolveSpringBootBomAsync(bootVersion, _analysis.PropertyOverrides, token);
                    if (_analysis.IsMavenPom)
                    {
                        var selected = _managedVersions.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                        foreach (var pair in _currentManagedVersions)
                            if (!selected.ContainsKey(pair.Key)) selected[pair.Key] = pair.Value;
                        foreach (var pair in _analysis.ManagedVersions) selected[pair.Key] = pair.Value;
                        _managedVersions = selected;
                    }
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
            _bootLabel.Text = _analysis.IsMavenPom ? "Maven POM mode" : "Spring Boot version not detected";
        }

        _displayDependencies = new List<DependencyItem>(_analysis.Dependencies);
        if (_hiddenDependenciesCheckBox.Checked)
        {
            IReadOnlyList<DependencyItem> roots = _analysis.IsMavenPom
                ? _analysis.Dependencies.Where(item => !item.IsMavenPlugin &&
                    !item.Scope.Equals("Explicit (system)", StringComparison.OrdinalIgnoreCase)).ToList()
                : _analysis.Dependencies;
            AppendLog("INFO", _analysis.IsMavenPom
                ? "Maven hidden dependency analysis enabled. Resolving the dependency graph with Maven nearest-definition conflict handling..."
                : "Hidden dependency analysis enabled. Resolving transitive dependencies from Maven POM files...");
            IReadOnlyList<DependencyItem> hidden = await _hiddenDependencyResolver.ResolveAsync(
                roots,
                _currentManagedVersions,
                _managedVersions,
                token,
                useMavenConflictResolution: _analysis.IsMavenPom);
            _displayDependencies.AddRange(hidden);
        }

        await LoadArtifactMetadataAsync(_displayDependencies, token);
        if (_javaCompatibilityCheckBox.Checked)
            await AnalyzeJavaCompatibilityAsync(_displayDependencies, token);
        else
            ClearJavaCompatibilityResults(_displayDependencies);
        RenderDependencies();

        int managedCount = _displayDependencies.Count(dependency => dependency.BomVersion is not null);
        int unknownCount = _displayDependencies.Count(dependency => dependency.IsUnverified);
        int hiddenCount = _displayDependencies.Count(dependency => dependency.Scope == "Hidden");
        string baseStatus = _analysis.IsMavenPom
            ? $"{_analysis.Dependencies.Count(item => !item.IsMavenPlugin)} dependencies | {_analysis.Dependencies.Count(item => item.IsMavenPlugin)} plugins | {hiddenCount} hidden | {managedCount} BOM-managed | {unknownCount} unverified"
            : $"{_analysis.Dependencies.Count} explicit | {hiddenCount} hidden | {managedCount} BOM-managed | {unknownCount} unverified";
        UpdateJavaCompatibilitySummary(baseStatus);
        if (!string.IsNullOrWhiteSpace(bootVersion) && _bootLabel.Text.StartsWith("Loading", StringComparison.Ordinal))
            _bootLabel.Text = $"Selected BOM {bootVersion} | file version: {_analysis.SpringBootVersion ?? "not detected"}";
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
                    if (_currentManagedVersions.TryGetValue(ga, out string? currentManaged) &&
                        !(_analysis?.IsMavenPom == true && sameArtifact.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase)))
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
                    if (_currentManagedVersions.TryGetValue(ga, out string? currentManaged) &&
                        !(_analysis?.IsMavenPom == true && sameArtifact.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase)))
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

    private async Task AnalyzeJavaCompatibilityAsync(IReadOnlyList<DependencyItem> dependencies, CancellationToken token)
    {
        if (!_javaCompatibilityCheckBox.Checked)
            return;

        int buildJdk = GetSelectedJavaVersion(_buildJdkComboBox);
        int targetRuntime = GetSelectedJavaVersion(_targetRuntimeComboBox);
        if (buildJdk < 8 || targetRuntime < 8)
            throw new InvalidOperationException("Both Build JDK and Target Runtime must be selected before Java analysis can run.");

        var requests = new List<(DependencyItem Dependency, string Version)>();
        foreach (DependencyItem dependency in dependencies)
        {
            dependency.JavaCompatibilityAnalyzed = true;
            dependency.JavaCompatibility = null;
            dependency.JavaCompatibilityError = null;
            dependency.JavaArtifactFoundOnline = false;

            string? version = GetVersionForJavaAnalysis(dependency);
            if (version is null)
            {
                dependency.JavaCompatibilityError = "A fixed, resolved artifact version is not available.";
                continue;
            }
            requests.Add((dependency, version));
        }

        var groups = requests.GroupBy(item =>
                $"{item.Dependency.Group}:{item.Dependency.Artifact}:{item.Version}",
                StringComparer.OrdinalIgnoreCase)
            .ToList();
        using var semaphore = new SemaphoreSlim(4, 4);
        int completed = 0;

        await Task.WhenAll(groups.Select(async group =>
        {
            await semaphore.WaitAsync(token);
            try
            {
                (DependencyItem first, string version) = group.First();
                string coordinate = $"{first.Group}:{first.Artifact}:{version}";
                byte[] jar = await _maven.GetJarAsync(first.Group, first.Artifact, version, token);
                JavaCompatibilityResult result = JavaBytecodeAnalyzer.Analyze(jar, buildJdk, targetRuntime);
                foreach (var (dependency, _) in group)
                {
                    dependency.JavaArtifactFoundOnline = true;
                    dependency.JavaCompatibility = result;
                    dependency.JavaCompatibilityError = result.Error;
                }

                int current = Interlocked.Increment(ref completed);
                SetStatusFromWorker($"Analyzing Java compatibility... {current}/{groups.Count}");
                AppendLog("SUCCESS", result.HasClassFiles
                    ? $"{coordinate}: minimum bytecode requirement Java {result.MinimumJavaVersion} (class file {result.MinimumClassFileVersion}); {result.ClassCount:N0} classes inspected."
                    : $"{coordinate}: JAR contains no readable class files.");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                foreach (var (dependency, _) in group)
                {
                    dependency.JavaArtifactFoundOnline = false;
                    dependency.JavaCompatibilityError = ex.Message;
                }
                AppendLog("WARN", $"Could not analyze {group.Key}: {ex.Message}");
            }
            finally
            {
                semaphore.Release();
            }
        }));
    }

    private static string? GetVersionForJavaAnalysis(DependencyItem dependency)
    {
        if (dependency.HasPendingChange)
            return IsFixedVersion(dependency.SelectedVersion) ? dependency.SelectedVersion : null;
        if (!string.IsNullOrWhiteSpace(dependency.RequestedVersion))
            return IsFixedVersion(dependency.RequestedVersion) ? dependency.RequestedVersion : null;
        if (IsFixedVersion(dependency.CurrentManagedVersion))
            return dependency.CurrentManagedVersion;
        // BomVersion is a recommendation from the selected BOM, not necessarily the
        // version currently resolved by the build. Do not download it as a substitute.
        return null;
    }

    private static bool IsFixedVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        string value = version.Trim();
        if (value.Contains("${", StringComparison.Ordinal) || value.Contains(',') ||
            value[0] == '[' || value[0] == '(' ||
            value[^1] == ']' || value[^1] == ')' ||
            value.Contains('*') || value.Contains('+') && value.EndsWith('+'))
            return false;
        if (value.Equals("latest", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("latest.release", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("latest.integration", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("release", StringComparison.OrdinalIgnoreCase) ||
            value.EndsWith("-SNAPSHOT", StringComparison.OrdinalIgnoreCase))
            return false;
        return Regex.IsMatch(value, @"^[A-Za-z0-9][A-Za-z0-9_.+!\-]*$");
    }

    private static void ClearJavaCompatibilityResults(IEnumerable<DependencyItem> dependencies)
    {
        foreach (DependencyItem dependency in dependencies)
        {
            dependency.JavaCompatibility = null;
            dependency.JavaCompatibilityAnalyzed = false;
            dependency.JavaCompatibilityError = null;
            dependency.JavaArtifactFoundOnline = false;
        }
    }

    private string GetCompatibilityStatus(DependencyItem dependency)
    {
        var issues = new List<string>();
        if (IsSelectedVersionIncompatibleWithBom(dependency))
            issues.Add("Incompatible with Spring version");

        if (!_javaCompatibilityCheckBox.Checked)
            return issues.Count == 0 ? "Not analyzed" : string.Join("; ", issues);
        if (!dependency.JavaCompatibilityAnalyzed)
            return issues.Count == 0 ? "Not analyzed" : string.Join("; ", issues);
        if (dependency.JavaCompatibilityError is not null)
        {
            issues.Add("Java compatibility unknown");
            return string.Join("; ", issues);
        }
        if (dependency.JavaCompatibility is not { HasClassFiles: true } result)
        {
            issues.Add("Java compatibility unknown");
            return string.Join("; ", issues);
        }

        int buildJdk = GetSelectedJavaVersion(_buildJdkComboBox);
        int targetRuntime = GetSelectedJavaVersion(_targetRuntimeComboBox);
        if (result.BuildJdkRequiredVersion is int buildRequired && buildRequired > buildJdk)
            issues.Add($"Incompatible with Build JDK {buildJdk} (requires Java {buildRequired})");

        bool runtimeApplicable = IsApplicationRuntimeDependency(dependency);
        if (runtimeApplicable && result.TargetRuntimeRequiredVersion is int runtimeRequired && runtimeRequired > targetRuntime)
            issues.Add($"Incompatible with Target Runtime {targetRuntime} (requires Java {runtimeRequired})");

        return issues.Count == 0 ? "OK" : string.Join("; ", issues);
    }

    private static bool IsSelectedVersionIncompatibleWithBom(DependencyItem dependency)
    {
        string version = dependency.HasPendingChange
            ? dependency.SelectedVersion
            : !string.IsNullOrWhiteSpace(dependency.RequestedVersion)
                ? dependency.RequestedVersion
                : dependency.CurrentManagedVersion ?? string.Empty;
        if (string.IsNullOrWhiteSpace(dependency.BomVersion))
            return false;

        Match selected = Regex.Match(version, @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$");
        Match bom = Regex.Match(dependency.BomVersion, @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$");
        return selected.Success && bom.Success &&
               (selected.Groups["major"].Value != bom.Groups["major"].Value ||
                selected.Groups["minor"].Value != bom.Groups["minor"].Value);
    }

    private static bool IsApplicationRuntimeDependency(DependencyItem dependency)
    {
        if (!dependency.IsRuntimeDependency || dependency.IsMavenPlugin)
            return false;

        string scope = dependency.Scope;
        string configuration = dependency.Configuration;
        if (scope.Contains("(test)", StringComparison.OrdinalIgnoreCase) ||
            configuration.StartsWith("test", StringComparison.OrdinalIgnoreCase) ||
            configuration.Equals("compileOnly", StringComparison.OrdinalIgnoreCase) ||
            configuration.Equals("testCompileOnly", StringComparison.OrdinalIgnoreCase) ||
            configuration.Contains("annotationProcessor", StringComparison.OrdinalIgnoreCase) ||
            configuration.Equals("classpath", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    private string GetFoundOnlineDisplay(DependencyItem dependency)
    {
        if (!_javaCompatibilityCheckBox.Checked || !dependency.JavaCompatibilityAnalyzed)
            return "N";
        return dependency.JavaArtifactFoundOnline ? "Y" : "N";
    }

    private string GetCompatibleJavaDisplay(DependencyItem dependency)
    {
        if (!_javaCompatibilityCheckBox.Checked || !dependency.JavaCompatibilityAnalyzed)
            return "Not analyzed";
        if (dependency.JavaCompatibilityError is not null)
            return "Unknown";
        return dependency.JavaCompatibility?.CompatibleJavaDisplay ?? "Unknown";
    }

    private string GetCompatibilityTooltip(DependencyItem dependency)
    {
        var details = new List<string>();
        if (IsSelectedVersionIncompatibleWithBom(dependency))
            details.Add("The selected dependency version is on a different major.minor release line from the Spring Boot BOM. This is a compatibility warning, not a formal proof of failure.");
        if (dependency.JavaCompatibilityError is not null)
            details.Add(dependency.JavaCompatibilityError);
        if (dependency.JavaCompatibility is { } result)
        {
            if (result.BuildJdkRequiredVersion is int buildRequired)
                details.Add($"Build JDK requires Java {buildRequired} or newer.");
            if (IsApplicationRuntimeDependency(dependency) && result.TargetRuntimeRequiredVersion is int runtimeRequired)
                details.Add($"Target Runtime requires Java {runtimeRequired} or newer.");
            details.Add($"Inspected {result.ClassCount:N0} class files.");
        }
        if (!_javaCompatibilityCheckBox.Checked)
            details.Add("Java compatibility analysis is disabled. No JAR files are downloaded.");
        return string.Join(Environment.NewLine, details);
    }

    private string GetCompatibleJavaTooltip(DependencyItem dependency)
    {
        if (!_javaCompatibilityCheckBox.Checked || !dependency.JavaCompatibilityAnalyzed)
            return "Not analyzed. Enable Analyze Java compatibility to inspect JAR bytecode.";
        if (dependency.JavaCompatibilityError is not null)
            return dependency.JavaCompatibilityError;
        if (dependency.JavaCompatibility is { } result)
            return result.HasClassFiles
                ? $"Highest base class-file version found: {result.MinimumClassFileVersion}. Multi-Release JAR overlays are evaluated separately for the selected Build JDK and Target Runtime."
                : "The downloaded artifact contains no readable .class files.";
        return "No Java compatibility result is available.";
    }

    private void UpdateJavaCompatibilitySummary(string? baseStatus = null)
    {
        if (_analysis is null)
            return;

        if (baseStatus is null)
        {
            int managedCount = _displayDependencies.Count(dependency => dependency.BomVersion is not null);
            int unknownCount = _displayDependencies.Count(dependency => dependency.IsUnverified);
            int hiddenCount = _displayDependencies.Count(dependency => dependency.Scope == "Hidden");
            baseStatus = _analysis.IsMavenPom
                ? $"{_analysis.Dependencies.Count(item => !item.IsMavenPlugin)} dependencies | {_analysis.Dependencies.Count(item => item.IsMavenPlugin)} plugins | {hiddenCount} hidden | {managedCount} BOM-managed | {unknownCount} unverified"
                : $"{_analysis.Dependencies.Count} explicit | {hiddenCount} hidden | {managedCount} BOM-managed | {unknownCount} unverified";
        }

        if (!_javaCompatibilityCheckBox.Checked)
        {
            _statusLabel.Text = baseStatus;
            return;
        }

        int javaIncompatible = _displayDependencies.Count(dependency =>
        {
            string status = GetCompatibilityStatus(dependency);
            return status.Contains("Incompatible with Build JDK", StringComparison.Ordinal) ||
                   status.Contains("Incompatible with Target Runtime", StringComparison.Ordinal);
        });
        int unknown = _displayDependencies.Count(dependency => GetCompatibleJavaDisplay(dependency) == "Unknown");
        int buildJdk = GetSelectedJavaVersion(_buildJdkComboBox);
        int targetRuntime = GetSelectedJavaVersion(_targetRuntimeComboBox);
        string suffix = $"Java: {javaIncompatible} incompatible, {unknown} unknown";
        if (buildJdk > 0 && targetRuntime > 0 && buildJdk < targetRuntime)
            suffix += $" | Build JDK {buildJdk} is older than Target Runtime {targetRuntime}";
        _statusLabel.Text = baseStatus + " | " + suffix;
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
                bomVersion,
                GetCompatibilityStatus(dependency),
                GetCompatibleJavaDisplay(dependency),
                GetFoundOnlineDisplay(dependency));

            List<VersionOption> options = CreateVersionOptions(dependency);
            var cell = (DataGridViewComboBoxCell)_dependenciesGrid.Rows[rowIndex].Cells["SelectVersion"];
            cell.DataSource = options;
            cell.DisplayMember = nameof(VersionOption.Display);
            cell.ValueMember = nameof(VersionOption.Version);
            cell.FlatStyle = FlatStyle.Flat;
            cell.DisplayStyle = DataGridViewComboBoxDisplayStyle.DropDownButton;
            _dependenciesGrid.Rows[rowIndex].Cells["OriginalLine"].Value = dependency.OriginalLine;
            _dependenciesGrid.Rows[rowIndex].Cells["CompatibilityStatus"].ToolTipText = GetCompatibilityTooltip(dependency);
            _dependenciesGrid.Rows[rowIndex].Cells["CompatibleJava"].ToolTipText = GetCompatibleJavaTooltip(dependency);
            _dependenciesGrid.Rows[rowIndex].Cells["FoundOnline"].ToolTipText = dependency.JavaArtifactFoundOnline
                ? "The JAR was downloaded successfully from Maven Central."
                : "The JAR was not found or could not be downloaded; Java bytecode requirements are unknown.";
            _dependenciesGrid.Rows[rowIndex].Cells["FoundOnline"].ToolTipText = dependency.JavaArtifactFoundOnline
                ? "The JAR was downloaded successfully from Maven Central."
                : "The JAR was not found or could not be downloaded; Java bytecode requirements are unknown.";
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
        string? current = !string.IsNullOrWhiteSpace(dependency.RequestedVersion)
            ? dependency.RequestedVersion
            : dependency.CurrentManagedVersion;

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
                string declaration = _analysis?.IsMavenPom == true
                    ? BuildPendingPomBlock(dependency, dependency.SelectedVersion)
                    : BuildPendingGradleLine(dependency, dependency.SelectedVersion);
                result.Add(new PendingChange(
                    dependency,
                    dependency.SelectedVersion,
                    declaration,
                    GetPendingKey(dependency)));
            }
            catch (Exception ex)
            {
                AppendLog("ERROR", $"Could not prepare a declaration for {dependency.Group}:{dependency.Artifact}: {ex.Message}");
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
        if (_analysis.IsMavenPom)
        {
            await ApplyPomPendingChangesAsync(pending);
            return;
        }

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
                BuildFileAnalysis latest = BuildGradleParser.Parse(path, source);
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
                    dependency.IsRuntimeDependency = true;
                    if (!_analysis.Dependencies.Contains(dependency))
                        _analysis.Dependencies.Add(dependency);
                }

                UpdateDependencyGridRow(dependency);
                AppendLog("SUCCESS", $"Applied {dependency.Group}:{dependency.Artifact}:{change.Version} to build.gradle.");
            }

            if (_javaCompatibilityCheckBox.Checked)
                await AnalyzeJavaCompatibilityAsync(_displayDependencies, CancellationToken.None);
            RenderDependencies();
            UpdateJavaCompatibilitySummary();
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
            row.Cells["CompatibilityStatus"].Value = GetCompatibilityStatus(dependency);
            row.Cells["CompatibleJava"].Value = GetCompatibleJavaDisplay(dependency);
            row.Cells["FoundOnline"].Value = GetFoundOnlineDisplay(dependency);
            row.Cells["CompatibilityStatus"].ToolTipText = GetCompatibilityTooltip(dependency);
            row.Cells["CompatibleJava"].ToolTipText = GetCompatibleJavaTooltip(dependency);
            row.Cells["FoundOnline"].ToolTipText = dependency.JavaArtifactFoundOnline
                ? "The JAR was downloaded successfully from Maven Central."
                : "The JAR was not found or could not be downloaded; Java bytecode requirements are unknown.";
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
        if (!string.IsNullOrWhiteSpace(dependency.CurrentManagedVersion) && options.Any(option => option.Version == dependency.CurrentManagedVersion))
            return dependency.CurrentManagedVersion;
        if (!string.IsNullOrWhiteSpace(dependency.BomVersion) && options.Any(option => option.Version == dependency.BomVersion))
            return dependency.BomVersion;
        return options.FirstOrDefault()?.Version ?? "";
    }

    private async void DependenciesGrid_CellValueChanged(object? sender, DataGridViewCellEventArgs e)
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

        AppendLog("CHOICE", $"Selected {selected} for {key}. The build file was not changed.");
        RenderPendingChanges();
        if (_javaCompatibilityCheckBox.Checked)
            await RunJavaCompatibilityFromUiAsync($"Checking Java compatibility for {key}...");
    }

    private void DependenciesGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0 || e.ColumnIndex < 0 || _dependenciesGrid.Rows[e.RowIndex].Tag is not DependencyItem dependency)
            return;
        string columnName = _dependenciesGrid.Columns[e.ColumnIndex].Name;
        if (columnName == "CompatibilityStatus")
        {
            string status = GetCompatibilityStatus(dependency);
            if (status.Contains("Incompatible", StringComparison.OrdinalIgnoreCase))
                e.CellStyle.ForeColor = Color.Firebrick;
            else if (status is "Not analyzed" or "Java compatibility unknown" || status.Contains("pending", StringComparison.OrdinalIgnoreCase))
                e.CellStyle.ForeColor = Color.DarkGoldenrod;
            else
                e.CellStyle.ForeColor = Color.DarkGreen;
            return;
        }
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
            _loadedBootArtifact = null;
            AppendLog("SUCCESS", "Local HTTP cache cleared.");
            if (_analysis is not null)
            {
                _currentManagedVersions = new Dictionary<string, string>();
                _currentBomLoaded = false;
            }
            await LoadSpringBootVersionsAsync();
            await LoadJavaVersionsAsync();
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


    private static bool IsPomPath(string? path) =>
        Path.GetFileName((path ?? string.Empty).Trim().Trim('"')).Equals("pom.xml", StringComparison.OrdinalIgnoreCase);

    private void UpdateBuildModeUi()
    {
        _hiddenDependenciesCheckBox.Enabled = !_busy;
        _javaCompatibilityCheckBox.Enabled = !_busy && _analysis is not null;
        _buildJdkComboBox.Enabled = !_busy && _buildJdkComboBox.Items.Count > 0;
        _targetRuntimeComboBox.Enabled = !_busy && _targetRuntimeComboBox.Items.Count > 0;
        if (_analysis is null)
            _bootLabel.Text = IsPomPath(_filePathTextBox.Text) ? "Maven POM mode" : "Waiting for build file analysis";
    }

    private static string BuildPendingPomBlock(DependencyItem dependency, string version)
    {
        string tag = dependency.IsMavenPlugin ? "plugin" : "dependency";
        string group = dependency.Group;
        string artifact = dependency.Artifact;
        return $"\t\t<{tag}>\r\n" +
               $"\t\t\t<groupId>{System.Security.SecurityElement.Escape(group)}</groupId>\r\n" +
               $"\t\t\t<artifactId>{System.Security.SecurityElement.Escape(artifact)}</artifactId>\r\n" +
               $"\t\t\t<version>{System.Security.SecurityElement.Escape(version)}</version>\r\n" +
               $"\t\t</{tag}>";
    }

    private async Task ApplyPomPendingChangesAsync(IReadOnlyList<PendingChange> pending)
    {
        if (_analysis is null) return;
        _fileUpdateInProgress = true;
        SetBusy(true, "Updating pom.xml...");
        string path = _analysis.FilePath;
        try
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("The selected pom.xml no longer exists.", path);

            string source = await File.ReadAllTextAsync(path);
            var settings = new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null };
            using var sr = new StringReader(source);
            using var xr = System.Xml.XmlReader.Create(sr, settings);
            System.Xml.Linq.XDocument document = System.Xml.Linq.XDocument.Load(xr, System.Xml.Linq.LoadOptions.PreserveWhitespace);
            System.Xml.Linq.XElement project = document.Root ?? throw new InvalidDataException("pom.xml has no project root element.");
            string newline = source.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            XNamespace ns = project.Name.Namespace;
            var updatedElements = new Dictionary<DependencyItem, System.Xml.Linq.XElement>();

            // Existing dependencies and plugins are updated in place. Hidden artifacts are
            // new direct project dependencies and are inserted as complete <dependency> blocks.
            foreach (PendingChange change in pending.Where(item => !item.Dependency.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase)))
            {
                DependencyItem dependency = change.Dependency;
                System.Xml.Linq.XElement? container = dependency.IsMavenPlugin
                    ? project.Elements().FirstOrDefault(e => e.Name.LocalName == "build")?.Elements().FirstOrDefault(e => e.Name.LocalName == "plugins")
                    : project.Elements().FirstOrDefault(e => e.Name.LocalName == "dependencies");
                IEnumerable<System.Xml.Linq.XElement> candidates = container?.Elements().Where(e =>
                    e.Name.LocalName == (dependency.IsMavenPlugin ? "plugin" : "dependency") &&
                    (e.Elements().FirstOrDefault(x => x.Name.LocalName == "groupId")?.Value.Trim() ?? (dependency.IsMavenPlugin ? "org.apache.maven.plugins" : "")) == dependency.Group &&
                    (e.Elements().FirstOrDefault(x => x.Name.LocalName == "artifactId")?.Value.Trim() ?? "") == dependency.Artifact)
                    ?? Enumerable.Empty<System.Xml.Linq.XElement>();
                List<System.Xml.Linq.XElement> matches = candidates.ToList();
                System.Xml.Linq.XElement? element = matches.FirstOrDefault(e =>
                    e.ToString(System.Xml.Linq.SaveOptions.DisableFormatting) == dependency.OriginalLine);
                if (element is null)
                    throw new InvalidOperationException($"Could not find {dependency.Group}:{dependency.Artifact} in the current pom.xml. Re-run analysis.");

                System.Xml.Linq.XElement? versionElement = element.Elements().FirstOrDefault(e => e.Name.LocalName == "version");
                if (versionElement is not null)
                    versionElement.Value = change.Version;
                else
                {
                    System.Xml.Linq.XElement? artifactElement = element.Elements().FirstOrDefault(e => e.Name.LocalName == "artifactId");
                    if (artifactElement is null) throw new InvalidOperationException("The Maven entry has no artifactId.");
                    artifactElement.AddAfterSelf(new System.Xml.Linq.XText(newline + "\t\t\t"), new System.Xml.Linq.XElement(ns + "version", change.Version));
                }
                updatedElements[dependency] = element;
            }

            List<PendingChange> hiddenChanges = pending
                .Where(item => item.Dependency.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (hiddenChanges.Count > 0)
            {
                System.Xml.Linq.XElement? dependencies = project.Elements().FirstOrDefault(e => e.Name.LocalName == "dependencies");
                if (dependencies is null)
                {
                    dependencies = new System.Xml.Linq.XElement(ns + "dependencies");
                    InsertProjectDependenciesSection(project, dependencies, newline);
                }

                foreach (PendingChange change in hiddenChanges)
                {
                    DependencyItem dependency = change.Dependency;
                    bool alreadyDeclared = dependencies.Elements().Any(element =>
                        element.Name.LocalName == "dependency" &&
                        (element.Elements().FirstOrDefault(x => x.Name.LocalName == "groupId")?.Value.Trim() ?? "") == dependency.Group &&
                        (element.Elements().FirstOrDefault(x => x.Name.LocalName == "artifactId")?.Value.Trim() ?? "") == dependency.Artifact);
                    if (alreadyDeclared)
                        throw new InvalidOperationException($"{dependency.Group}:{dependency.Artifact} is already declared in pom.xml. Re-run the analysis to refresh the dependency list.");

                    System.Xml.Linq.XElement newDependency = CreatePomDependencyElement(dependency, change.Version, ns, newline);
                    AppendPomDependencyElement(dependencies, newDependency, newline);
                    updatedElements[dependency] = newDependency;
                }
            }

            if (document.Declaration is not null)
                document.Declaration.Encoding = "utf-8";
            string updatedSource = document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
            if (document.Declaration is not null && !updatedSource.StartsWith("<?xml", StringComparison.Ordinal))
                updatedSource = document.Declaration + newline + updatedSource;
            await File.WriteAllTextAsync(path, updatedSource, new System.Text.UTF8Encoding(false));

            foreach (PendingChange change in pending)
            {
                DependencyItem item = change.Dependency;
                bool wasHidden = item.Scope.Equals("Hidden", StringComparison.OrdinalIgnoreCase);
                item.RequestedVersion = change.Version;
                item.SelectedVersion = change.Version;
                item.CurrentManagedVersion = null;
                item.HasPendingChange = false;
                item.OriginalLine = updatedElements[item].ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
                if (wasHidden)
                {
                    item.Scope = "Explicit";
                    item.Configuration = "Maven dependency";
                    item.IsRuntimeDependency = true;
                    item.OriginalLineNumber = 0;
                    if (!_analysis.Dependencies.Contains(item))
                        _analysis.Dependencies.Add(item);
                }
                _pendingSelections.Remove(change.PendingKey);
                UpdateDependencyGridRow(item);
                AppendLog("SUCCESS", wasHidden
                    ? $"Added Maven dependency {item.Group}:{item.Artifact}:{change.Version} to pom.xml."
                    : $"Updated Maven {(item.IsMavenPlugin ? "plugin" : "dependency")} {item.Group}:{item.Artifact}:{change.Version}.");
            }

            if (_javaCompatibilityCheckBox.Checked)
                await AnalyzeJavaCompatibilityAsync(_displayDependencies, CancellationToken.None);
            RenderDependencies();
            UpdateJavaCompatibilitySummary();
            AppendLog("SUCCESS", $"Applied {pending.Count} change(s) to pom.xml.");
        }
        catch (Exception ex)
        {
            AppendLog("ERROR", $"Could not update pom.xml: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Automatic update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _fileUpdateInProgress = false;
            SetBusy(false);
        }
    }

    private static System.Xml.Linq.XElement CreatePomDependencyElement(
        DependencyItem dependency,
        string version,
        XNamespace ns,
        string newline)
    {
        return new System.Xml.Linq.XElement(ns + "dependency",
            new System.Xml.Linq.XText(newline + "\t\t\t"),
            new System.Xml.Linq.XElement(ns + "groupId", dependency.Group),
            new System.Xml.Linq.XText(newline + "\t\t\t"),
            new System.Xml.Linq.XElement(ns + "artifactId", dependency.Artifact),
            new System.Xml.Linq.XText(newline + "\t\t\t"),
            new System.Xml.Linq.XElement(ns + "version", version),
            new System.Xml.Linq.XText(newline + "\t\t"));
    }

    private static void AppendPomDependencyElement(System.Xml.Linq.XElement dependencies, System.Xml.Linq.XElement dependency, string newline)
    {
        if (dependencies.LastNode is System.Xml.Linq.XText trailingWhitespace && string.IsNullOrWhiteSpace(trailingWhitespace.Value))
        {
            trailingWhitespace.AddBeforeSelf(new System.Xml.Linq.XText(newline + "\t\t"), dependency);
        }
        else
        {
            dependencies.Add(new System.Xml.Linq.XText(newline + "\t\t"), dependency, new System.Xml.Linq.XText(newline + "\t"));
        }
    }

    private static void InsertProjectDependenciesSection(System.Xml.Linq.XElement project, System.Xml.Linq.XElement dependencies, string newline)
    {
        string[] laterSections = ["repositories", "pluginRepositories", "build", "reporting", "profiles"];
        System.Xml.Linq.XElement? anchor = project.Elements().FirstOrDefault(element => laterSections.Contains(element.Name.LocalName, StringComparer.Ordinal));
        if (anchor is not null)
        {
            if (anchor.PreviousNode is System.Xml.Linq.XText leadingWhitespace && string.IsNullOrWhiteSpace(leadingWhitespace.Value))
                leadingWhitespace.AddBeforeSelf(new System.Xml.Linq.XText(newline + "\t"), dependencies);
            else
                anchor.AddBeforeSelf(new System.Xml.Linq.XText(newline + "\t"), dependencies, new System.Xml.Linq.XText(newline + "\t"));
        }
        else if (project.LastNode is System.Xml.Linq.XText trailingWhitespace && string.IsNullOrWhiteSpace(trailingWhitespace.Value))
        {
            trailingWhitespace.AddBeforeSelf(new System.Xml.Linq.XText(newline + "\t"), dependencies);
        }
        else
        {
            project.Add(new System.Xml.Linq.XText(newline + "\t"), dependencies, new System.Xml.Linq.XText(newline));
        }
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
        _javaCompatibilityCheckBox.Enabled = !busy && _analysis is not null;
        _buildJdkComboBox.Enabled = !busy && _buildJdkComboBox.Items.Count > 0;
        _targetRuntimeComboBox.Enabled = !busy && _targetRuntimeComboBox.Items.Count > 0;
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
            _javaReleaseCatalog.Dispose();
        }
        base.Dispose(disposing);
    }

    private sealed record PendingChange(
        DependencyItem Dependency,
        string Version,
        string Declaration,
        string PendingKey);
}
