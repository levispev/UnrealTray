using UnrealTray.Config;
using UnrealTray.Unreal;
using UnrealTray.Util;

namespace UnrealTray;

/// <summary>One tray icon for one project: its NotifyIcon, menu and click handling.</summary>
internal sealed class ProjectTrayIcon : IDisposable
{
    private const int MaxTooltipLength = 127;
    private const int LaunchDebounceMs = 1500;
    private const int ExistsRecheckMs = 3000;
    private const int HungScansBeforeRed = 2;
    private const int RepeatNotificationMs = 8000;
    private const int SlowPullMs = 2000;
    private const int MenuUpdateMs = 1000;

    private readonly TrayContext _context;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _focusItem, _launchItem, _endItem, _pullItem, _folderItem, _openSlnItem, _generateItem, _settingsItem, _removeItem;
    private readonly Font _boldFont, _regularFont;
    private Icon? _icon;
    private Icon? _balloonIcon; // Kept alive while its notification may still be showing.
    private string? _renderKey;
    private string? _balloonClickPath;
    private string? _lastBalloon;
    private long _lastBalloonTick;
    private long _lastLaunchTick = long.MinValue / 2; // Far in the past, without underflowing the age check.
    private long _lastExistsCheckTick;
    private long _lastMenuUpdateTick = long.MinValue / 2;
    private bool _missing, _generating, _disposed;
    private EditorProcess? _editor;
    private EditorState? _shownState;
    private int? _openedPid; // Editor process seen with its main window up; once that window goes, it's closing.
    private int _hungScans;

    public ProjectTrayIcon(TrayContext context, ProjectEntry entry)
    {
        _context = context;
        Entry = entry;

        _menu = new ContextMenuStrip();
        _regularFont = _menu.Font;
        _boldFont = new Font(_menu.Font, FontStyle.Bold);
        _focusItem = new ToolStripMenuItem("Focus editor", null, (_, _) => FocusOrLaunch()) { Font = _boldFont };
        _launchItem = new ToolStripMenuItem("Launch", null, (_, _) => Launch(null));
        _endItem = new ToolStripMenuItem("End editor process…", null, (_, _) => EndEditor());
        _pullItem = new ToolStripMenuItem("Pull latest", null, async (_, _) => await PullLatest());
        _folderItem = new ToolStripMenuItem("Open project folder", null, (_, _) => OpenFolder());
        _openSlnItem = new ToolStripMenuItem("Open solution", null, (_, _) => OpenSolution());
        _generateItem = new ToolStripMenuItem("Generate Visual Studio project files", null, async (_, _) => await GenerateProjectFiles());
        _settingsItem = new ToolStripMenuItem("Open in Settings…", null, (_, _) => _context.ShowSettings(Id));
        _removeItem = new ToolStripMenuItem("Remove from tray", null, (_, _) => _context.HideProject(Id));

        _menu.Items.Add(_focusItem);
        _menu.Items.Add(_launchItem);
        _menu.Items.Add("Launch with -log", null, (_, _) => Launch("-log"));
        _menu.Items.Add(_endItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_pullItem);
        _menu.Items.Add(_folderItem);
        _menu.Items.Add(_openSlnItem);
        _menu.Items.Add(_generateItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_settingsItem);
        _menu.Items.Add(_removeItem);
        _menu.Opening += (_, _) =>
        {
            // Already done if it was opened with the mouse.
            if (Environment.TickCount64 - _lastMenuUpdateTick > MenuUpdateMs)
                OnMenuOpening();
        };

        // Constructed hidden: TrayContext decides when to show it so tray order matches config order.
        _notifyIcon = new NotifyIcon { ContextMenuStrip = _menu };
        // Before it's shown, so Windows registers it under the project's permanent ID.
        if (entry.TrayId is uint trayId)
            NotifyIconInternals.TrySetId(_notifyIcon, trayId);
        _notifyIcon.MouseClick += OnMouseClick;
        _notifyIcon.MouseDown += (_, e) =>
        {
            // The menu is positioned by its size before Opening is raised. Updating the items only then
            // would leave it covering the taskbar or floating above it whenever their number changes.
            if (e.Button == MouseButtons.Right)
            {
                OnMenuOpening();
                _lastMenuUpdateTick = Environment.TickCount64;
                _menu.PerformLayout();
            }
        };
        _notifyIcon.MouseMove += (_, _) => RefreshStateThrottled();
        _notifyIcon.BalloonTipClicked += (_, _) => OnBalloonClicked();
        _notifyIcon.BalloonTipClosed += (_, _) => _balloonClickPath = null;

        Update(entry);
    }

    public ProjectEntry Entry { get; private set; }
    public string Id => Entry.Id;

    public bool Visible
    {
        get => _notifyIcon.Visible;
        set => _notifyIcon.Visible = value;
    }

    /// <summary>Applies changed settings (name, icon override, path) to the existing tray icon.</summary>
    public void Update(ProjectEntry entry)
    {
        Entry = entry;
        RefreshState();
    }

    /// <summary>What the status dot currently shows, or null when the editor isn't running.</summary>
    public EditorState? ShownState => _shownState;

    /// <summary>
    /// Called with the editor process that has this project open (from TrayContext's periodic scan,
    /// or a fresh check on click). A process without its main window is starting if we've never seen
    /// it open, and closing if we have. "Not responding" only shows after two checks in a row: the
    /// editor stalls for a few seconds during normal work (saving big levels, starting Play-in-Editor).
    /// </summary>
    public void SetEditor(EditorProcess? editor)
    {
        _editor = editor;
        if (editor?.State is EditorState.Open or EditorState.NotResponding)
            _openedPid = editor.Pid;
        else if (editor?.Pid != _openedPid)
            _openedPid = null;

        _hungScans = editor?.State == EditorState.NotResponding ? _hungScans + 1 : 0;
        EditorState? shown = editor?.State switch
        {
            null => null,
            EditorState.Starting when editor.Pid == _openedPid => EditorState.Closing,
            EditorState.NotResponding when _hungScans < HungScansBeforeRed => EditorState.Open,
            var state => state,
        };
        if (shown == _shownState)
            return;
        _shownState = shown;
        RefreshState();
    }

    /// <summary>
    /// Shows a Windows notification with this project's current tray icon as its image.
    /// Info notifications follow the "Show notifications" setting; warnings and errors always
    /// show, since otherwise a failed launch would give no feedback at all.
    /// </summary>
    public void ShowBalloon(string title, string text, ToolTipIcon icon, string? clickOpens = null)
    {
        // A background task can outlive the icon if its project is taken out of the tray meanwhile.
        if (_disposed || (icon == ToolTipIcon.Info && !_context.Config.ShowNotifications))
            return;

        // Windows queues tray notifications and shows them one after another, so repeated clicks
        // would otherwise replay the same message several times, long after the fact.
        var key = title + "\n" + text;
        var now = Environment.TickCount64;
        if (key == _lastBalloon && now - _lastBalloonTick < RepeatNotificationMs)
            return;
        _lastBalloon = key;
        _lastBalloonTick = now;

        _balloonClickPath = clickOpens;
        var old = _balloonIcon;
        using (var image = IconFactory.RenderProjectBitmap(Entry, Balloon.ImageSize, _missing))
            _balloonIcon = IconFactory.ToIcon(image);
        Balloon.Show(_notifyIcon, title, text, _balloonIcon);
        old?.Dispose();
    }

    private void OnMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
            return;

        // Several clicks in quick succession should still launch only once.
        var now = Environment.TickCount64;
        if (now - _lastLaunchTick < LaunchDebounceMs)
            return;

        FocusOrLaunch();
    }

    /// <summary>If the editor already has this project open, bring it to the front; otherwise launch.</summary>
    private void FocusOrLaunch()
    {
        // Check now rather than trusting the last periodic scan, which may be a few seconds old.
        SetEditor(EditorProcesses.FindFor(EditorProcesses.Snapshot(), Entry.Path));
        if (_editor is not { } editor)
        {
            Launch(null);
            return;
        }

        var name = Entry.EffectiveName;
        switch (_shownState)
        {
            case EditorState.Closing:
                ShowBalloon($"{name} is closing", "The editor is shutting down.", ToolTipIcon.Info);
                break;
            case EditorState.Starting:
                EditorProcesses.Focus(editor); // Brings the splash screen forward.
                ShowBalloon($"{name} is still loading", "The editor will open when it's ready.", ToolTipIcon.Info);
                break;
            default:
                if (!EditorProcesses.Focus(editor))
                    ShowBalloon($"{name} is open", "Its window couldn't be brought to the front.", ToolTipIcon.Info);
                break;
        }
    }

    /// <summary>Ends every editor process for this project, after the user confirms.</summary>
    private void EndEditor()
    {
        var name = Entry.EffectiveName;
        var editors = EditorProcesses.FindAllFor(EditorProcesses.Snapshot(), Entry.Path);
        if (editors.Count == 0)
        {
            SetEditor(null);
            ShowBalloon($"{name} isn't open", "No editor process is running for this project.", ToolTipIcon.Info);
            return;
        }

        var which = editors.Count == 1 ? "the Unreal Editor" : $"all {editors.Count} Unreal Editor processes";
        if (!Confirm($"End {which} for {name}?\n\nAny unsaved work in the editor will be lost.", "End editor process"))
            return;

        var errors = EditorProcesses.Terminate(editors.Select(e => e.Pid));
        SetEditor(EditorProcesses.FindFor(EditorProcesses.Snapshot(), Entry.Path));
        if (errors.Count > 0)
            ShowBalloon($"Couldn't end the editor for {name}", errors[0], ToolTipIcon.Error);
    }

    /// <summary>
    /// Yes/No confirmation, defaulting to No. A tray app has no window of its own, so the dialog gets
    /// an invisible topmost owner at the center of the screen; otherwise it can open behind other windows.
    /// </summary>
    private static bool Confirm(string text, string caption)
    {
        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 800, 600);
        using var owner = new Form
        {
            ShowInTaskbar = false,
            TopMost = true,
            FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(screen.Left + screen.Width / 2, screen.Top + screen.Height / 2, 1, 1),
            Opacity = 0,
        };
        owner.Show();
        owner.Activate();
        return MessageBox.Show(owner, text, caption, MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.Yes;
    }

    private void Launch(string? additionalArgs)
    {
        RefreshState();
        var name = Entry.EffectiveName;
        if (_missing)
        {
            ShowBalloon($"{name} is missing", $"Project file not found:\n{Entry.Path}", ToolTipIcon.Warning);
            return;
        }

        if (GitRepository.FindRoot(Entry) is { } root && GitRepository.IsPulling(root))
        {
            ShowBalloon($"{name} is being updated", "Wait for the update to finish, or cancel it from the menu.", ToolTipIcon.Warning);
            return;
        }

        _lastLaunchTick = Environment.TickCount64;
        var result = ProjectLauncher.Launch(Entry, additionalArgs);
        if (result.Success)
            ShowBalloon($"Launching {name}…", result.Message, ToolTipIcon.Info);
        else
            ShowBalloon($"Couldn't launch {name}", result.Message, ToolTipIcon.Error);
    }

    private void OnMenuOpening()
    {
        RefreshState();
        var running = _editor is not null;
        _focusItem.Visible = running && _shownState != EditorState.Closing;
        _endItem.Visible = running;
        _launchItem.Text = running ? "Launch another instance" : "Launch";
        _launchItem.Font = running ? _regularFont : _boldFont;

        var root = GitRepository.FindRoot(Entry);
        _pullItem.Visible = root is not null && GitRepository.HasRemote(root);
        if (root is not null)
        {
            var pulling = GitRepository.IsPulling(root);
            var editorOpen = EditorProcesses.IsAnyOpenIn(root);
            // Say which repository when the project is only part of it, since all of it gets updated.
            var label = string.Equals(root, Entry.ProjectDir, StringComparison.OrdinalIgnoreCase)
                ? "Pull latest"
                : $"Pull latest for {Path.GetFileName(root)}";
            if (GitRepository.CurrentBranch(root) is { } branch)
                label += $" ({branch})";
            label = label.Replace("&", "&&");
            var canCancel = GitRepository.CanCancel(root);
            _pullItem.Enabled = pulling ? canCancel : !editorOpen && !_missing;
            _pullItem.Text = canCancel ? "Cancel pull" : pulling ? "Pulling latest…" : editorOpen ? $"{label} – editor must be closed" : label;
        }

        var code = CodeEditor.Find(Entry);
        _openSlnItem.Enabled = code is not null;
        _openSlnItem.Text = code is null ? "Open solution (not generated yet)" : $"Open {Path.GetFileName(code.Path)}";

        // Set each time, since the theme, the display scale and the project's IDE can all change.
        _menu.ImageScalingSize = MenuIcons.Size;
        _launchItem.Image = MenuIcons.ForApp(EngineResolver.Resolve(Entry.Path).EditorPath);
        _endItem.Image = MenuIcons.End;
        _pullItem.Image = MenuIcons.Pull;
        _folderItem.Image = MenuIcons.Folder;
        _openSlnItem.Image = MenuIcons.ForApp(code?.App);
        _settingsItem.Image = MenuIcons.Settings;
        _removeItem.Image = MenuIcons.Remove;

        var hasSource = ProjectTools.HasCppSource(Entry);
        _generateItem.Enabled = hasSource && !_generating && !_missing;
        _generateItem.Text = _generating ? "Generating project files…"
            : hasSource ? "Generate Visual Studio project files"
            : "Generate Visual Studio project files (no C++ source)";
    }

    private async Task PullLatest()
    {
        if (GitRepository.FindRoot(Entry) is not { } root)
            return;
        if (GitRepository.IsPulling(root))
        {
            GitRepository.Cancel(root);
            return;
        }
        var name = Entry.EffectiveName;
        var branch = GitRepository.CurrentBranch(root) is { } current ? $"Branch: {current}" : Path.GetFileName(root);
        var pull = GitRepository.PullAsync(Entry, root);
        // Windows shows notifications one after another, so announcing a quick pull would only hold up its result.
        if (await Task.WhenAny(pull, Task.Delay(SlowPullMs)) != pull)
            ShowBalloon($"Pulling latest for {name}…", branch, ToolTipIcon.Info);
        var result = await pull;
        if (result is null)
            ShowBalloon($"Pull cancelled for {name}", "Nothing was changed.", ToolTipIcon.Info);
        else if (result.Success)
            ShowBalloon($"{name} is up to date", result.Message, ToolTipIcon.Info);
        else
            ShowBalloon($"Couldn't update {name}", result.Message, ToolTipIcon.Error, result.LogPath);
    }

    private void OpenFolder()
    {
        if (!Shell.ShowInExplorer(Entry.Path))
            ShowBalloon("Folder not found", Entry.ProjectDir, ToolTipIcon.Warning);
    }

    private void OpenSolution()
    {
        if (CodeEditor.Find(Entry) is not { } code)
            ShowBalloon("No solution found", "Generate Visual Studio project files first.", ToolTipIcon.Warning);
        else if (!code.Open())
            ShowBalloon("Couldn't open the solution", code.Path, ToolTipIcon.Error);
    }

    private async Task GenerateProjectFiles()
    {
        if (_generating)
            return;
        _generating = true;
        var name = Entry.EffectiveName;
        ShowBalloon($"Generating project files for {name}…", "This can take a minute.", ToolTipIcon.Info);
        try
        {
            var result = await ProjectTools.GenerateProjectFilesAsync(Entry);
            if (result.Success && ProjectTools.FindSolution(Entry) is { } solution)
                ShowBalloon($"Project files generated for {name}", $"{Path.GetFileName(solution)} is ready. Click to open it.",
                    ToolTipIcon.Info, solution);
            else if (result.Success)
                ShowBalloon($"Project files generated for {name}", "UnrealBuildTool finished.", ToolTipIcon.Info, result.LogPath);
            else
                ShowBalloon($"Couldn't generate project files for {name}", result.Message, ToolTipIcon.Error, result.LogPath);
        }
        finally
        {
            _generating = false;
        }
    }

    private void OnBalloonClicked()
    {
        var path = _balloonClickPath;
        _balloonClickPath = null;
        if (path is not null && File.Exists(path))
            Shell.Open(path);
    }

    private void RefreshStateThrottled()
    {
        var now = Environment.TickCount64;
        if (now - _lastExistsCheckTick >= ExistsRecheckMs)
            RefreshState();
    }

    /// <summary>Re-checks whether the .uproject exists and redraws the icon/tooltip if anything changed.</summary>
    private void RefreshState()
    {
        _lastExistsCheckTick = Environment.TickCount64;
        _missing = !Entry.Exists;
        var editor = _missing ? null : _shownState;

        // The key includes image timestamps, so a new thumbnail/screenshot from UE shows up on the next hover.
        var key = IconFactory.RenderKey(Entry, IconFactory.TrayIconSize, _missing) + "|" + editor;
        if (key == _renderKey)
            return;
        _renderKey = key;

        var suffix = _missing ? " (missing)" : editor switch
        {
            EditorState.Starting => " (starting…)",
            EditorState.Open => " (open in editor)",
            EditorState.NotResponding => " (not responding)",
            EditorState.Closing => " (closing…)",
            _ => "",
        };
        _notifyIcon.Text = Truncate(Entry.EffectiveName + suffix, MaxTooltipLength, suffix);

        var old = _icon;
        _icon = IconFactory.CreateProjectIcon(Entry, _missing, editor);
        _notifyIcon.Icon = _icon;
        old?.Dispose();
    }

    private static string Truncate(string text, int max, string keepSuffix)
    {
        if (text.Length <= max)
            return text;
        var head = text[..^keepSuffix.Length];
        return head[..(max - keepSuffix.Length - 1)] + "…" + keepSuffix;
    }

    public void Dispose()
    {
        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _boldFont.Dispose();
        _icon?.Dispose();
        _balloonIcon?.Dispose();
    }
}
