using UnrealTray.Config;
using UnrealTray.Unreal;
using UnrealTray.Util;

namespace UnrealTray.UI;

/// <summary>
/// Settings dialog. Left: every project the app knows about (discovered from the editor's
/// recent-projects lists and project folders, or kept from earlier) that isn't in the tray.
/// Right: the projects that have tray icons, in tray order. Edits go straight into
/// <see cref="TrayContext.Config"/> and are committed immediately (text edits debounced),
/// so the tray updates live.
/// </summary>
internal sealed class SettingsForm : Form
{
    private readonly TrayContext _context;
    private readonly ListBox _availableList, _trayList;
    private readonly Label _availableHeader, _trayHeader;
    private readonly TextBox _searchBox;
    private readonly Button _addToTrayButton, _removeFromTrayButton, _upButton, _downButton, _rescanButton;
    private readonly GroupBox _details;
    private readonly TextBox _nameBox, _pathBox, _iconBox, _argsBox, _engineBox, _editorBox;
    private readonly RadioButton _imageRadio, _initialsRadio, _customRadio;
    private readonly CheckBox _startupCheck;
    private readonly Font _detailFont, _headerFont;
    private readonly ToolTip _toolTip = new();
    private readonly ContextMenuStrip _missingMenu = new(); // Shared by both lists.
    private readonly System.Windows.Forms.Timer _commitTimer;
    private readonly Icon _windowIcon;
    private readonly Font? _windowFont; // SystemFonts hands out a new Font per call, so it's ours to dispose.

    // List thumbnails by project path, shared across Settings windows so reopening doesn't
    // re-decode every project's image. Keys include image timestamps, so changes still show.
    private static readonly Dictionary<string, (string Key, Bitmap Image)> Thumbs = new(StringComparer.OrdinalIgnoreCase);

    // Discovered projects that aren't in the config yet, keyed by path, so they keep a stable
    // identity (selection, thumbnails) across rescans. Editing one adds it to the config.
    private readonly Dictionary<string, ProjectEntry> _transient = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DateTime?> _lastOpened = new(StringComparer.OrdinalIgnoreCase);
    private ListBox? _activeList;
    private int _availableTotal;
    private bool _binding, _syncingSelection, _scanning;

    public SettingsForm(TrayContext context)
    {
        _context = context;

        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        _windowFont = SystemFonts.MessageBoxFont;
        if (_windowFont is not null)
            Font = _windowFont;
        _detailFont = new Font(Font.FontFamily, Font.Size - 0.75f);
        _headerFont = new Font(Font, FontStyle.Bold);
        Text = "UnrealTray Settings";
        Icon = _windowIcon = IconFactory.LoadAppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(940, 680);
        MinimumSize = new Size(930, 580);
        AllowDrop = true;

        _commitTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _commitTimer.Tick += (_, _) => CommitNow();

        _missingMenu.Items.Add("Remove from list", null, (_, _) => Forget(SelectedMissing()));
        _missingMenu.Opening += (_, e) => e.Cancel = _missingMenu.SourceControl != _activeList || SelectedMissing().Count == 0;

        // Left: available projects
        _availableHeader = HeaderLabel("Available");
        _searchBox = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "Search", Margin = new Padding(8, 0, 0, 4) };
        _searchBox.TextChanged += (_, _) => ReloadLists();

        _availableList = MakeList(SelectionMode.MultiExtended);
        _availableList.DoubleClick += (_, _) => AddSelectedToTray();

        _rescanButton = MakeButton("Rescan", (_, _) => StartDiscovery());
        var browseButton = MakeButton("Add project file…", (_, _) => BrowseForProjects());
        var leftButtons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 4, 0, 0) };
        leftButtons.Controls.AddRange(new Control[] { browseButton, _rescanButton });

        var left = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = Padding.Empty };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        left.Controls.Add(_availableHeader, 0, 0);
        left.Controls.Add(_searchBox, 1, 0);
        left.Controls.Add(_availableList, 0, 1);
        left.SetColumnSpan(_availableList, 2);
        left.Controls.Add(leftButtons, 0, 2);
        left.SetColumnSpan(leftButtons, 2);

        // Middle: move buttons
        _addToTrayButton = MakeButton("Add to tray  →", (_, _) => AddSelectedToTray());
        _removeFromTrayButton = MakeButton("←  Remove", (_, _) => RemoveSelectedFromTray());
        _addToTrayButton.MinimumSize = _removeFromTrayButton.MinimumSize = new Size(116, 30);
        var middle = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown,
            AutoSize = true,
            WrapContents = false,
            Anchor = AnchorStyles.None,
            Margin = new Padding(10, 0, 10, 0),
        };
        middle.Controls.AddRange(new Control[] { _addToTrayButton, _removeFromTrayButton });

        // Right: tray projects
        _trayHeader = HeaderLabel("In tray");
        _upButton = MakeButton("▲", (_, _) => MoveSelected(-1));
        _downButton = MakeButton("▼", (_, _) => MoveSelected(+1));
        _upButton.Margin = _downButton.Margin = new Padding(4, 0, 0, 4);

        _trayList = MakeList(SelectionMode.One);
        _trayList.DoubleClick += (_, _) => RemoveSelectedFromTray();

        var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3, Margin = Padding.Empty };
        right.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        right.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        right.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        right.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        right.Controls.Add(_trayHeader, 0, 0);
        right.Controls.Add(_upButton, 1, 0);
        right.Controls.Add(_downButton, 2, 0);
        right.Controls.Add(_trayList, 0, 1);
        right.SetColumnSpan(_trayList, 3);
        var tip = new Label
        {
            Text = "Double-click moves a project between lists. Drop .uproject files here to add them.",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 8, 0, 0),
        };
        right.Controls.Add(tip, 0, 2);
        right.SetColumnSpan(tip, 3);

        var lists = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        lists.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        lists.Controls.Add(left, 0, 0);
        lists.Controls.Add(middle, 1, 0);
        lists.Controls.Add(right, 2, 0);

        // Selected project details
        _nameBox = new TextBox { Dock = DockStyle.Fill };
        _nameBox.TextChanged += (_, _) => OnNameChanged();

        _pathBox = ReadOnlyBox(bordered: true);
        var openFolderButton = MakeButton("Open folder", (_, _) => OpenSelectedFolder());

        // One option per icon mode, each showing what the icon would look like.
        _imageRadio = IconRadio("Project image", IconMode.ProjectImage);
        _initialsRadio = IconRadio("Initials", IconMode.Initials);
        _customRadio = IconRadio("Custom", IconMode.Custom);
        // No wrapping: the GroupBox measures its height at a narrow width, and a wrapping row would
        // reserve room for three stacked lines of options.
        var iconChoices = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        iconChoices.Controls.AddRange(new Control[] { _imageRadio, _initialsRadio, _customRadio });

        _iconBox = ReadOnlyBox(bordered: true);
        _iconBox.PlaceholderText = "No custom icon chosen";
        var browseIconButton = MakeButton("Browse…", (_, _) => BrowseForIcon());

        _argsBox = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "e.g. -log -skipcompile" };
        _argsBox.TextChanged += (_, _) => OnArgsChanged();

        _engineBox = ReadOnlyBox(bordered: false);
        _editorBox = ReadOnlyBox(bordered: false, lines: 2);

        // Dock Top (not Fill) so the auto-sizing GroupBox shrinks to the grid's height
        // instead of leaving empty space that squeezes the project lists.
        var grid = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 3, Padding = new Padding(4, 2, 4, 2) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        int row = 0;
        AddRow(grid, ref row, "Display name", _nameBox);
        AddRow(grid, ref row, "Project file", _pathBox, openFolderButton);
        AddRow(grid, ref row, "Icon", iconChoices);
        AddRow(grid, ref row, "Custom icon file", _iconBox, browseIconButton);
        AddRow(grid, ref row, "Extra launch args", _argsBox);
        AddRow(grid, ref row, "Engine", _engineBox);
        AddRow(grid, ref row, "Editor", _editorBox);
        grid.RowCount = row;

        _details = new GroupBox
        {
            Text = "Selected project",
            Dock = DockStyle.Fill,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(8, 4, 8, 4),
            Margin = new Padding(0, 10, 0, 0),
        };
        _details.Controls.Add(grid);

        // Bottom: global options
        _startupCheck = new CheckBox { Text = "Start with Windows", AutoSize = true, Margin = new Padding(0, 4, 16, 0) };
        _startupCheck.CheckedChanged += (_, _) => OnStartupChanged();

        var notificationsCheck = new CheckBox
        {
            Text = "Show notifications",
            AutoSize = true,
            Checked = context.Config.ShowNotifications,
            Margin = new Padding(0, 4, 16, 0),
        };
        _toolTip.SetToolTip(notificationsCheck,
            "Pop-ups like \"Launching…\" and \"Project files generated\". Errors are always shown.");
        notificationsCheck.CheckedChanged += (_, _) =>
        {
            Config.ShowNotifications = notificationsCheck.Checked;
            CommitNow();
        };

        var themeLabel = new Label { Text = "Theme", AutoSize = true, Margin = new Padding(0, 7, 6, 0) };
        var themeCombo = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 110,
            Margin = new Padding(0, 2, 16, 0),
        };
        themeCombo.Items.AddRange(["System theme", "Light", "Dark"]); // Indexes match ThemeMode.
        themeCombo.SelectedIndex = (int)context.Config.Theme;
        themeCombo.SelectedIndexChanged += (_, _) => _context.SetTheme((ThemeMode)themeCombo.SelectedIndex);

        var taskbarLink = new LinkLabel { Text = "Tray icons hidden? Open taskbar settings", AutoSize = true, Margin = new Padding(0, 5, 16, 0) };
        taskbarLink.LinkClicked += (_, _) => Shell.OpenTaskbarSettings();
        var dataLink = new LinkLabel { Text = "Open data folder", AutoSize = true, Margin = new Padding(0, 5, 0, 0) };
        dataLink.LinkClicked += (_, _) => OpenDataFolder();
        Theme.Style(taskbarLink);
        Theme.Style(dataLink);

        var options = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        options.Controls.AddRange(new Control[] { _startupCheck, notificationsCheck, themeLabel, themeCombo, taskbarLink, dataLink });

        var closeButton = MakeButton("Close", (_, _) => Close());
        closeButton.MinimumSize = new Size(88, 0);
        CancelButton = closeButton;

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = new Padding(0, 10, 0, 0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(options, 0, 0);
        bottom.Controls.Add(closeButton, 1, 0);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(10) };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(lists, 0, 0);
        root.Controls.Add(_details, 0, 1);
        root.Controls.Add(bottom, 0, 2);
        Controls.Add(root);

        EnableFileDrop(this);
        ResumeLayout(false);
        PerformLayout();

        InitStartupCheckbox();
        ReloadLists();
        if (_trayList.Items.Count > 0)
            _trayList.SelectedIndex = 0;
        else if (_availableList.Items.Count > 0)
            _availableList.SelectedIndex = 0;

        StartDiscovery();
    }

    private AppConfig Config => _context.Config;
    private ProjectEntry? Selected => _activeList?.SelectedItem as ProjectEntry;

    /// <summary>Lets TrayContext restore the selection when it rebuilds this window on a theme change.</summary>
    public string? SelectedProjectId => Selected?.Id;

    /// <summary>Rebuilds both lists after a config reload or a change made from the tray menu.</summary>
    public void ReloadFromConfig()
    {
        // Entries from a reloaded config are new objects; drop stale transient entries for their paths.
        foreach (var p in Config.Projects)
            _transient.Remove(AppPaths.Normalize(p.Path));
        ReloadLists();
    }

    public void SelectProject(string id)
    {
        var entry = Config.Projects.FirstOrDefault(p => p.Id == id);
        if (entry is null)
            return;

        var list = entry.ShowInTray ? _trayList : _availableList;
        if (!entry.ShowInTray && !_availableList.Items.Contains(entry))
            _searchBox.Text = "";
        var index = list.Items.IndexOf(entry);
        if (index < 0)
            return;
        list.ClearSelected();
        list.SelectedIndex = index;
    }

    private async void StartDiscovery()
    {
        if (_scanning)
            return;
        _scanning = true;
        _rescanButton.Enabled = false;
        UpdateHeaders();
        try
        {
            var found = await Task.Run(ProjectDiscovery.Discover);
            if (IsDisposed)
                return;
            _context.DiscoveredProjects = found;
            Log.Info($"Discovered {found.Count} projects");
        }
        catch (Exception ex)
        {
            Log.Error("Project discovery failed", ex);
        }
        finally
        {
            _scanning = false;
            if (!IsDisposed)
            {
                _rescanButton.Enabled = true;
                ReloadLists();
            }
        }
    }

    private void ReloadLists()
    {
        var discovered = _context.DiscoveredProjects ?? Array.Empty<DiscoveredProject>();
        _lastOpened = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in discovered)
            _lastOpened[d.Path] = d.LastOpened;

        var configPaths = Config.Projects.Select(p => AppPaths.Normalize(p.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = Config.Projects.Where(p => !p.ShowInTray).ToList();
        foreach (var d in discovered.Where(d => !configPaths.Contains(d.Path)))
        {
            if (!_transient.TryGetValue(d.Path, out var entry))
                _transient[d.Path] = entry = ProjectEntry.FromPath(d.Path);
            entry.ShowInTray = false;
            available.Add(entry);
        }

        _availableTotal = available.Count;
        var filter = _searchBox.Text.Trim();
        if (filter.Length > 0)
            available = available.Where(p => p.EffectiveName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                             p.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();

        available = available
            .OrderByDescending(p => LastOpened(p) ?? DateTime.MinValue)
            .ThenBy(p => p.EffectiveName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        Refill(_availableList, available);
        Refill(_trayList, Config.TrayProjects.ToList());

        var livePaths = available.Concat(Config.Projects).Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stalePath in Thumbs.Keys.Where(path => !livePaths.Contains(path)).ToList())
            DropThumb(stalePath);

        UpdateHeaders();
        BindSelected();
    }

    /// <summary>Replaces a list's items, keeping whatever was selected if it's still there.</summary>
    private void Refill(ListBox list, List<ProjectEntry> items)
    {
        var selected = list.SelectedItems.Cast<ProjectEntry>().Select(p => p.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _syncingSelection = true;
        try
        {
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var item in items)
                list.Items.Add(item);
            for (int i = 0; i < items.Count; i++)
            {
                if (selected.Contains(items[i].Path))
                    list.SetSelected(i, true);
            }
            list.EndUpdate();
        }
        finally
        {
            _syncingSelection = false;
        }
        if (_activeList == list && list.SelectedIndex < 0)
            _activeList = null;
    }

    private void UpdateHeaders()
    {
        var count = _availableList.Items.Count == _availableTotal
            ? $"{_availableTotal}"
            : $"{_availableList.Items.Count} of {_availableTotal}";
        _availableHeader.Text = _scanning ? $"Available ({count}, scanning…)" : $"Available ({count})";
        _trayHeader.Text = $"In tray ({_trayList.Items.Count})";
    }

    private void OnListSelectionChanged(ListBox list)
    {
        if (_syncingSelection)
            return;

        if (list.SelectedIndex >= 0)
        {
            _activeList = list;
            var other = list == _trayList ? _availableList : _trayList;
            _syncingSelection = true;
            other.ClearSelected();
            _syncingSelection = false;
        }
        else if (_activeList == list)
        {
            _activeList = null;
        }
        BindSelected();
    }

    private DateTime? LastOpened(ProjectEntry p) =>
        _lastOpened.TryGetValue(AppPaths.Normalize(p.Path), out var t) ? t : null;

    private void BindSelected()
    {
        var p = Selected;
        _binding = true;
        try
        {
            var trayIndex = _activeList == _trayList ? _trayList.SelectedIndex : -1;
            _details.Enabled = p is not null;
            _addToTrayButton.Enabled = _availableList.SelectedItems.Count > 0;
            _removeFromTrayButton.Enabled = trayIndex >= 0;
            _upButton.Enabled = trayIndex > 0;
            _downButton.Enabled = trayIndex >= 0 && trayIndex < _trayList.Items.Count - 1;

            _nameBox.Text = p?.DisplayName ?? "";
            _nameBox.PlaceholderText = p?.ProjectName ?? "";
            _pathBox.Text = p?.Path ?? "";
            _argsBox.Text = p?.ExtraArgs ?? "";
            BindIconChoices();
            UpdateEngineInfo();
        }
        finally
        {
            _binding = false;
        }
    }

    /// <summary>Redraws the three icon options' previews and ticks the project's current mode.</summary>
    private void BindIconChoices()
    {
        var p = Selected;
        var size = LogicalToDeviceUnits(32);
        var wasBinding = _binding;
        _binding = true;
        try
        {
            var image = p is null ? null : IconFactory.TryRenderImage(p, size, IconMode.ProjectImage);
            SetRadioImage(_imageRadio, image ?? (p is null ? null : IconFactory.RenderProjectBitmap(p, size, false, IconMode.Initials)));
            _imageRadio.Text = p is not null && image is null ? " Project image (none found)" : " Project image";

            SetRadioImage(_initialsRadio, p is null ? null : IconFactory.RenderProjectBitmap(p, size, false, IconMode.Initials));

            var custom = p is null ? null : IconFactory.TryRenderImage(p, size, IconMode.Custom);
            SetRadioImage(_customRadio, custom ?? IconFactory.RenderPlaceholder(size));

            var mode = p?.EffectiveIconMode;
            _imageRadio.Checked = mode == IconMode.ProjectImage;
            _initialsRadio.Checked = mode == IconMode.Initials;
            _customRadio.Checked = mode == IconMode.Custom;
            _iconBox.Text = p?.IconOverride ?? "";
        }
        finally
        {
            _binding = wasBinding;
        }
    }

    private static void SetRadioImage(RadioButton radio, Image? image)
    {
        var old = radio.Image;
        radio.Image = image;
        old?.Dispose();
    }

    private void UpdateEngineInfo()
    {
        var p = Selected;
        if (p is null)
        {
            _engineBox.Text = _editorBox.Text = "";
            return;
        }

        var r = EngineResolver.Resolve(p.Path);
        var association = r.EngineAssociation switch
        {
            null => null,
            "" => "EngineAssociation empty",
            var a => $"EngineAssociation \"{a}\"",
        };

        if (r.Success)
        {
            var version = r.EngineVersion is null ? "" : $"{r.EngineVersion}  ";
            _engineBox.Text = $"{version}({association}, {r.Source})";
            _editorBox.Text = r.EditorPath;
        }
        else
        {
            _engineBox.Text = association is null ? "Unknown" : $"{association}, {r.Source}";
            _editorBox.Text = $"Not resolved: {r.Error}. Launching will fall back to UnrealVersionSelector.";
        }
        _editorBox.ForeColor = r.Success ? SystemColors.ControlText : Theme.ErrorText;
    }

    /// <summary>Editing a discovered project makes it a known (config) project, still out of the tray.</summary>
    private void EnsureInConfig(ProjectEntry p)
    {
        if (Config.Projects.Contains(p))
            return;
        _transient.Remove(AppPaths.Normalize(p.Path));
        p.ShowInTray = false;
        Config.Projects.Add(p);
    }

    private void OnNameChanged()
    {
        if (_binding || Selected is not { } p)
            return;
        EnsureInConfig(p);
        p.DisplayName = string.IsNullOrWhiteSpace(_nameBox.Text) ? null : _nameBox.Text;
        RefreshSelectedVisuals();
        ScheduleCommit();
    }

    private void OnArgsChanged()
    {
        if (_binding || Selected is not { } p)
            return;
        EnsureInConfig(p);
        p.ExtraArgs = _argsBox.Text;
        ScheduleCommit();
    }

    private void OnIconModeChosen(IconMode mode)
    {
        if (_binding || Selected is not { } p || p.EffectiveIconMode == mode)
            return;

        // Custom with no usable file yet: ask for one, and stay on the old mode if canceled.
        if (mode == IconMode.Custom && !File.Exists(p.IconOverride))
        {
            if (PickIconFile(p) is not { } file)
            {
                BindIconChoices();
                return;
            }
            EnsureInConfig(p);
            p.IconOverride = file;
        }

        EnsureInConfig(p);
        p.IconMode = mode;
        RefreshSelectedVisuals();
        CommitNow();
    }

    private void BrowseForIcon()
    {
        if (Selected is not { } p || PickIconFile(p) is not { } file)
            return;
        EnsureInConfig(p);
        p.IconOverride = file;
        p.IconMode = IconMode.Custom;
        RefreshSelectedVisuals();
        CommitNow();
    }

    private string? PickIconFile(ProjectEntry p)
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose an icon",
            Filter = "Icons and images (*.ico;*.png;*.jpg;*.jpeg;*.bmp)|*.ico;*.png;*.jpg;*.jpeg;*.bmp|All files (*.*)|*.*",
        };
        if (!string.IsNullOrEmpty(p.IconOverride) && Directory.Exists(Path.GetDirectoryName(p.IconOverride)))
            dialog.InitialDirectory = Path.GetDirectoryName(p.IconOverride);
        else if (Directory.Exists(p.ProjectDir))
            dialog.InitialDirectory = p.ProjectDir;

        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
    }

    private void AddSelectedToTray() =>
        AddToTray(_availableList.SelectedItems.Cast<ProjectEntry>().ToList());

    /// <summary>Gives projects a tray icon, appended to the end of the tray order.</summary>
    private void AddToTray(IReadOnlyList<ProjectEntry> entries)
    {
        if (entries.Count == 0)
            return;

        foreach (var p in entries)
        {
            _transient.Remove(AppPaths.Normalize(p.Path));
            Config.Projects.Remove(p);
            p.ShowInTray = true;
            Config.Projects.Add(p);
        }
        CommitNow();
        ReloadLists();

        _trayList.ClearSelected();
        _trayList.SelectedIndex = _trayList.Items.IndexOf(entries[^1]);
    }

    private void RemoveSelectedFromTray()
    {
        if (_activeList != _trayList || Selected is not { } p)
            return;
        var index = _trayList.SelectedIndex;

        p.ShowInTray = false;
        CommitNow();
        ReloadLists();

        if (_trayList.Items.Count > 0)
            _trayList.SelectedIndex = Math.Min(index, _trayList.Items.Count - 1);
    }

    private List<ProjectEntry> SelectedMissing() =>
        _activeList?.SelectedItems.Cast<ProjectEntry>().Where(p => !p.Exists).ToList() ?? [];

    /// <summary>
    /// Drops projects from the config, discarding their settings. Any that discovery still finds
    /// stay in the Available list.
    /// </summary>
    private void Forget(List<ProjectEntry> projects)
    {
        if (projects.Count == 0)
            return;

        foreach (var p in projects)
        {
            _transient.Remove(AppPaths.Normalize(p.Path));
            Config.Projects.Remove(p);
        }
        // A project deleted since the last scan would otherwise come straight back.
        _context.DiscoveredProjects = _context.DiscoveredProjects?.Where(d => File.Exists(d.Path)).ToList();
        CommitNow();
        ReloadLists();
    }

    private void BrowseForProjects()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Add Unreal projects to the tray",
            Filter = "Unreal projects (*.uproject)|*.uproject",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            AddFilesToTray(dialog.FileNames);
    }

    private void AddFilesToTray(IEnumerable<string> paths)
    {
        var entries = new List<ProjectEntry>();
        foreach (var path in paths.Where(p => p.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)))
        {
            var full = AppPaths.Normalize(path);
            var entry = Config.FindByPath(full)
                        ?? (_transient.TryGetValue(full, out var t) ? t : null)
                        ?? ProjectEntry.FromPath(full);
            if (!entry.ShowInTray || !Config.Projects.Contains(entry))
                entries.Add(entry);
        }

        if (entries.Count == 0)
        {
            MessageBox.Show(this, "Already in the tray.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        AddToTray(entries);
    }

    private void MoveSelected(int delta)
    {
        if (_activeList != _trayList || Selected is not { } p)
            return;

        var tray = Config.TrayProjects.ToList();
        var index = tray.IndexOf(p);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= tray.Count)
            return;

        var a = Config.Projects.IndexOf(tray[index]);
        var b = Config.Projects.IndexOf(tray[target]);
        (Config.Projects[a], Config.Projects[b]) = (Config.Projects[b], Config.Projects[a]);
        CommitNow();
        ReloadLists();
        _trayList.ClearSelected();
        _trayList.SelectedIndex = target;
    }

    private void OnListKeyDown(ListBox list, KeyEventArgs e)
    {
        if (list == _trayList && e.KeyCode == Keys.Delete)
            RemoveSelectedFromTray();
        else if (list == _trayList && e.Alt && e.KeyCode == Keys.Up)
            MoveSelected(-1);
        else if (list == _trayList && e.Alt && e.KeyCode == Keys.Down)
            MoveSelected(+1);
        else if (list == _availableList && e.KeyCode == Keys.Enter)
            AddSelectedToTray();
        else if (list == _availableList && e.KeyCode == Keys.Delete)
            Forget(list.SelectedItems.Cast<ProjectEntry>().ToList());
        else
            return;
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    /// <summary>List boxes don't select on right-click, so do it before the context menu opens.</summary>
    private static void SelectOnRightClick(ListBox list, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right)
            return;
        var index = list.IndexFromPoint(e.Location);
        if (index >= 0 && list.GetSelected(index))
            return;
        list.ClearSelected();
        list.SelectedIndex = index;
    }

    private void InitStartupCheckbox()
    {
        bool enabled;
        try { enabled = StartupRegistry.IsEnabled(); }
        catch { enabled = Config.StartWithWindows; }

        _binding = true;
        _startupCheck.Checked = enabled;
        _binding = false;

        // The registry is the source of truth; keep the config in step with it.
        if (Config.StartWithWindows != enabled)
        {
            Config.StartWithWindows = enabled;
            CommitNow();
        }
    }

    private void OnStartupChanged()
    {
        if (_binding)
            return;
        try
        {
            StartupRegistry.SetEnabled(_startupCheck.Checked);
            Config.StartWithWindows = _startupCheck.Checked;
            CommitNow();
        }
        catch (Exception ex)
        {
            Log.Error("Could not update startup registry entry", ex);
            MessageBox.Show(this, $"Couldn't update the startup setting:\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            _binding = true;
            _startupCheck.Checked = !_startupCheck.Checked;
            _binding = false;
        }
    }

    private void ScheduleCommit()
    {
        _commitTimer.Stop();
        _commitTimer.Start();
    }

    private void CommitNow()
    {
        _commitTimer.Stop();
        _context.CommitConfig();
    }

    private void RefreshSelectedVisuals()
    {
        BindIconChoices();
        _activeList?.Invalidate();
    }

    private void OpenSelectedFolder()
    {
        if (Selected is { } p)
            Shell.ShowInExplorer(p.Path);
    }

    private static void OpenDataFolder()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        Shell.ShowInExplorer(AppPaths.ConfigFile);
    }

    private void EnableFileDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += OnDragEnter;
        control.DragDrop += OnDragDrop;
        foreach (Control child in control.Controls)
            EnableFileDrop(child);
    }

    private static string[] DroppedProjects(DragEventArgs e) =>
        e.Data?.GetData(DataFormats.FileDrop) is string[] files
            ? files.Where(f => f.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)).ToArray()
            : Array.Empty<string>();

    private void OnDragEnter(object? sender, DragEventArgs e) =>
        e.Effect = DroppedProjects(e).Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        var files = DroppedProjects(e);
        if (files.Length > 0)
            AddFilesToTray(files);
    }

    private ListBox MakeList(SelectionMode mode)
    {
        var list = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = LogicalToDeviceUnits(40),
            SelectionMode = mode,
            Margin = Padding.Empty,
            ContextMenuStrip = _missingMenu,
        };
        list.DrawItem += DrawListItem;
        list.SelectedIndexChanged += (_, _) => OnListSelectionChanged(list);
        list.KeyDown += (_, e) => OnListKeyDown(list, e);
        list.MouseDown += (_, e) => SelectOnRightClick(list, e);
        return list;
    }

    private void DrawListItem(object? sender, DrawItemEventArgs e)
    {
        e.DrawBackground();
        var list = (ListBox)sender!;
        if (e.Index < 0 || e.Index >= list.Items.Count)
            return;

        var p = (ProjectEntry)list.Items[e.Index];
        var missing = !p.Exists;
        var pad = LogicalToDeviceUnits(4);
        var iconSize = e.Bounds.Height - pad * 2;

        e.Graphics.DrawImage(Thumb(p, iconSize, missing), e.Bounds.X + pad, e.Bounds.Y + pad, iconSize, iconSize);

        var selected = (e.State & DrawItemState.Selected) != 0;
        var textLeft = e.Bounds.X + pad * 3 + iconSize;
        var width = e.Bounds.Right - textLeft - pad;
        var half = e.Bounds.Height / 2;
        var nameRect = new Rectangle(textLeft, e.Bounds.Y + pad / 2, width, half - pad / 2);
        var detailRect = new Rectangle(textLeft, e.Bounds.Y + half, width, half - pad / 2);

        var nameColor = selected ? SystemColors.HighlightText : missing ? SystemColors.GrayText : SystemColors.WindowText;
        var detailColor = selected ? SystemColors.HighlightText : SystemColors.GrayText;
        const TextFormatFlags flags = TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine;

        TextRenderer.DrawText(e.Graphics, missing ? $"{p.EffectiveName} (missing)" : p.EffectiveName, e.Font, nameRect, nameColor,
            flags | TextFormatFlags.Bottom);

        var opened = LastOpened(p);
        var detail = opened is null ? p.ProjectDir : $"{Relative(opened.Value)}  ·  {p.ProjectDir}";
        TextRenderer.DrawText(e.Graphics, detail, _detailFont, detailRect, detailColor,
            flags | TextFormatFlags.Top | TextFormatFlags.PathEllipsis);
        e.DrawFocusRectangle();
    }

    private static string Relative(DateTime when)
    {
        var days = (DateTime.Today - when.Date).TotalDays;
        return days switch
        {
            < 1 => "Today",
            < 2 => "Yesterday",
            < 7 => $"{(int)days} days ago",
            _ when when.Year == DateTime.Today.Year => when.ToString("MMM d"),
            _ => when.ToString("MMM yyyy"),
        };
    }

    private static Bitmap Thumb(ProjectEntry p, int size, bool missing)
    {
        var key = IconFactory.RenderKey(p, size, missing);
        if (Thumbs.TryGetValue(p.Path, out var cached) && cached.Key == key)
            return cached.Image;

        cached.Image?.Dispose();
        var image = IconFactory.RenderProjectBitmap(p, size, missing);
        Thumbs[p.Path] = (key, image);
        return image;
    }

    private static void DropThumb(string path)
    {
        if (Thumbs.Remove(path, out var cached))
            cached.Image.Dispose();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_commitTimer.Enabled)
            CommitNow();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        var radioImages = disposing
            ? new[] { _imageRadio.Image, _initialsRadio.Image, _customRadio.Image }
            : Array.Empty<Image?>();
        if (disposing)
        {
            _commitTimer.Dispose();
            _toolTip.Dispose();
            _missingMenu.Dispose();
        }
        base.Dispose(disposing);
        if (disposing)
        {
            // After base.Dispose: the window's controls use these until they're torn down.
            foreach (var image in radioImages)
                image?.Dispose();
            _detailFont.Dispose();
            _headerFont.Dispose();
            _windowIcon.Dispose();
            _windowFont?.Dispose();
        }
    }

    private Label HeaderLabel(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        Font = _headerFont,
        Margin = new Padding(0, 0, 0, 4),
    };

    private RadioButton IconRadio(string text, IconMode mode)
    {
        var radio = new RadioButton
        {
            Text = " " + text, // TextImageRelation leaves no gap between image and text.
            AutoSize = true,
            TextImageRelation = TextImageRelation.ImageBeforeText,
            ImageAlign = ContentAlignment.MiddleLeft,
            CheckAlign = ContentAlignment.MiddleLeft,
            // AutoSize alone sizes to the text and clips the 32px preview; reserve room for it
            // (logical pixels, scaled with the form's DPI like the preview itself).
            MinimumSize = new Size(0, 42),
            Padding = new Padding(0, 3, 0, 3),
            Margin = new Padding(0, 2, 18, 2),
        };
        radio.CheckedChanged += (_, _) =>
        {
            if (radio.Checked)
                OnIconModeChosen(mode);
        };
        return radio;
    }

    private static Button MakeButton(string text, EventHandler onClick)
    {
        var button = new Button
        {
            Text = text,
            UseVisualStyleBackColor = true,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Padding = new Padding(6, 0, 6, 0),
        };
        button.Click += onClick;
        return button;
    }

    /// <summary>A read-only text box: looks like a label when borderless, but the text can still be selected and copied.</summary>
    private static TextBox ReadOnlyBox(bool bordered, int lines = 1)
    {
        var box = new TextBox { ReadOnly = true, Dock = DockStyle.Fill, TabStop = bordered };
        if (!bordered)
        {
            box.BorderStyle = BorderStyle.None;
            box.BackColor = SystemColors.Control;
            box.Dock = DockStyle.None;
            box.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            box.Margin = new Padding(3, 6, 3, 6);
        }
        if (lines > 1)
        {
            box.Multiline = true;
            box.WordWrap = true;
            box.Anchor |= AnchorStyles.Top;
            // Logical (96 DPI) pixels: AutoScaleMode.Dpi scales this up on high-DPI screens.
            box.Height = 16 * lines + 2;
        }
        return box;
    }

    private static void AddRow(TableLayoutPanel grid, ref int row, string label, Control field, Control? trailing = null)
    {
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        // Multi-line fields get a top-aligned label; everything else is vertically centered.
        var multiline = field is TextBox { Multiline: true };
        grid.Controls.Add(new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = multiline ? AnchorStyles.Left | AnchorStyles.Top : AnchorStyles.Left,
            Margin = new Padding(0, 6, 10, 6),
        }, 0, row);
        grid.Controls.Add(field, 1, row);
        if (trailing is null)
            grid.SetColumnSpan(field, 2);
        else
            grid.Controls.Add(trailing, 2, row);
        row++;
    }
}
