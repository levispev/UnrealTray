using UnrealTray.Config;
using UnrealTray.UI;
using UnrealTray.Unreal;
using UnrealTray.Util;

namespace UnrealTray;

/// <summary>
/// Owns the manager icon and one icon per configured project, and keeps the tray in sync with the config.
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private readonly NotifyIcon _managerIcon;
    private readonly ContextMenuStrip _managerMenu;
    private readonly Icon _appIcon;
    private readonly List<ProjectTrayIcon> _projectIcons = new();
    private readonly Control _uiInvoker;
    private readonly RegisteredWaitHandle _showSettingsWait;
    private readonly RegisteredWaitHandle _exitWait;
    private readonly System.Windows.Forms.Timer _runningScanTimer;
    private SettingsForm? _settingsForm;
    private bool _trayHintBalloonPending;
    private int _iconsRemoved;

    public static TrayContext? Current { get; private set; }

    public AppConfig Config { get; private set; }

    public TrayContext(AppConfig config, EventWaitHandle showSettingsSignal, EventWaitHandle exitSignal)
    {
        Current = this;

        // A hidden control gives us a way to marshal back onto the UI thread from the wait callback.
        _uiInvoker = new Control();
        _uiInvoker.CreateControl();
        _ = _uiInvoker.Handle;

        Config = config;
        if (Config.AssignTrayIds())
            SaveConfig();

        // Manager icon first, so it always gets the same icon ID (Windows remembers show/hide per ID).
        _appIcon = IconFactory.LoadAppIcon(IconFactory.TrayIconSize);
        _managerMenu = new ContextMenuStrip();
        var settingsItem = _managerMenu.Items.Add("Settings…", null, (_, _) => ShowSettings());
        _managerMenu.Opening += (_, _) =>
        {
            _managerMenu.ImageScalingSize = MenuIcons.Size;
            settingsItem.Image = MenuIcons.Settings;
        };
        _managerMenu.Items.Add("Reload config", null, (_, _) => ReloadConfig());
        _managerMenu.Items.Add(new ToolStripSeparator());
        _managerMenu.Items.Add("Exit", null, (_, _) => ExitThread());
        ((ToolStripMenuItem)_managerMenu.Items[0]).Font = new Font(_managerMenu.Font, FontStyle.Bold);

        _managerIcon = new NotifyIcon
        {
            Icon = _appIcon,
            Text = "UnrealTray",
            ContextMenuStrip = _managerMenu,
        };
        _managerIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowSettings();
        };
        _managerIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowSettings();
        };
        _managerIcon.BalloonTipClicked += (_, _) =>
        {
            if (_trayHintBalloonPending)
                Shell.OpenTaskbarSettings();
        };
        _managerIcon.BalloonTipClosed += (_, _) => _trayHintBalloonPending = false;
        _managerIcon.Visible = true;
        ReportLoadError();

        SyncProjectIcons();

        // Keep the "open in editor" dots current. Reading a few process command lines is cheap.
        _runningScanTimer = new System.Windows.Forms.Timer { Interval = 3000 };
        _runningScanTimer.Tick += (_, _) => RefreshRunningState();
        _runningScanTimer.Start();
        RefreshRunningState();

        try
        {
            if (Config.StartWithWindows)
                StartupRegistry.RefreshPathIfEnabled();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not refresh startup entry: {ex.Message}");
        }

        _showSettingsWait = ThreadPool.RegisterWaitForSingleObject(showSettingsSignal,
            (_, _) => RunOnUiThread(() => ShowSettings()), null, Timeout.Infinite, executeOnlyOnce: false);
        _exitWait = ThreadPool.RegisterWaitForSingleObject(exitSignal,
            (_, _) => RunOnUiThread(ExitThread), null, Timeout.Infinite, executeOnlyOnce: true);

        if (!Config.ShownTrayHint)
            ShowFirstRunHint();
    }

    public void ShowSettings(string? selectProjectId = null)
    {
        if (_settingsForm is { IsDisposed: false })
        {
            if (_settingsForm.WindowState == FormWindowState.Minimized)
                _settingsForm.WindowState = FormWindowState.Normal;
            _settingsForm.Activate();
            _settingsForm.BringToFront();
        }
        else
        {
            _settingsForm = new SettingsForm(this);
            _settingsForm.FormClosed += (_, _) =>
            {
                _settingsForm = null;
                // Queued so it runs after the form has been disposed.
                RunOnUiThread(ReleaseMemory);
            };
            _settingsForm.Show();
            _settingsForm.Activate();
        }

        if (selectProjectId is not null)
            _settingsForm.SelectProject(selectProjectId);
    }

    /// <summary>Saves the config and brings the tray icons in line with it. Called after every edit.</summary>
    public void CommitConfig()
    {
        Config.AssignTrayIds(); // Projects newly added to the tray get their permanent icon ID.
        SaveConfig();
        SyncProjectIcons();
    }

    private void SaveConfig()
    {
        try
        {
            Config.Save();
        }
        catch (Exception ex)
        {
            Log.Error("Failed to save config", ex);
            ShowError("Couldn't save settings", ex.Message);
        }
    }

    /// <summary>
    /// Switches the theme live. Windows that already exist don't pick up a color-mode change,
    /// so the Settings window is rebuilt, keeping its selection.
    /// </summary>
    public void SetTheme(ThemeMode theme)
    {
        if (Config.Theme == theme)
            return;
        Config.Theme = theme;
        CommitConfig();
        Theme.Apply(theme);

        // Queued so the switch isn't tearing the form down from inside its own event handler.
        RunOnUiThread(() =>
        {
            if (_settingsForm is { IsDisposed: false } form)
            {
                var selected = form.SelectedProjectId;
                form.Close();
                ShowSettings(selected);
            }
        });
    }

    /// <summary>
    /// Takes a project out of the tray. Its settings are kept, and it goes back to the
    /// Available list in Settings, so this is easy to undo.
    /// </summary>
    public void HideProject(string id)
    {
        var entry = Config.Projects.FirstOrDefault(p => p.Id == id);
        if (entry is null)
            return;

        entry.ShowInTray = false;
        CommitConfig();
        _settingsForm?.ReloadFromConfig();
    }

    /// <summary>Last discovery result, so reopening Settings shows projects immediately while it rescans.</summary>
    public IReadOnlyList<DiscoveredProject>? DiscoveredProjects { get; set; }

    public void ShowError(string title, string message)
    {
        // Not yet created during startup, and gone during shutdown.
        if (_managerIcon is null || Volatile.Read(ref _iconsRemoved) == 1)
            return;
        _managerIcon.ShowBalloonTip(5000, title, string.IsNullOrWhiteSpace(message) ? " " : message, ToolTipIcon.Error);
    }

    private void ReloadConfig()
    {
        Config = AppConfig.Load();
        if (Config.AssignTrayIds())
            SaveConfig();
        SyncProjectIcons();
        _settingsForm?.ReloadFromConfig();
        ReportLoadError();
        Log.Info($"Reloaded config ({Config.Projects.Count} projects)");
    }

    private void ReportLoadError()
    {
        if (Config.LoadError is { } error)
            ShowError("Couldn't read your settings", $"{error}\nTry Reload config from this icon's menu.");
    }

    /// <summary>
    /// Adds, removes, updates and reorders project icons to match <see cref="Config"/>.
    /// Existing icons are updated in place, so they don't flicker out of the tray on every edit.
    /// </summary>
    private void SyncProjectIcons()
    {
        // Once we've started shutting down, never put icons back (they'd be left as ghosts).
        if (Volatile.Read(ref _iconsRemoved) == 1)
            return;

        var wanted = Config.TrayProjects.ToList();
        var wantedIds = wanted.Select(p => p.Id).ToHashSet();

        foreach (var icon in _projectIcons.Where(i => !wantedIds.Contains(i.Id)).ToList())
        {
            icon.Dispose();
            _projectIcons.Remove(icon);
        }

        var previousOrder = _projectIcons.Select(i => i.Id).ToList();
        var ordered = new List<ProjectTrayIcon>(wanted.Count);
        foreach (var entry in wanted)
        {
            var icon = _projectIcons.FirstOrDefault(i => i.Id == entry.Id);
            if (icon is null)
                icon = new ProjectTrayIcon(this, entry);
            else
                icon.Update(entry);
            ordered.Add(icon);
        }

        // If surviving icons changed order, re-add them all (same IDs) so the tray shows the new order.
        var survivorsInNewOrder = ordered.Where(i => previousOrder.Contains(i.Id)).Select(i => i.Id);
        if (!survivorsInNewOrder.SequenceEqual(previousOrder))
        {
            foreach (var icon in ordered)
                icon.Visible = false;
        }

        foreach (var icon in ordered)
        {
            if (!icon.Visible)
                icon.Visible = true;
        }

        _projectIcons.Clear();
        _projectIcons.AddRange(ordered);
    }

    private void RefreshRunningState()
    {
        if (_projectIcons.Count == 0 || Volatile.Read(ref _iconsRemoved) == 1)
            return;
        try
        {
            var editors = EditorProcesses.Snapshot();
            foreach (var icon in _projectIcons)
                icon.SetEditor(EditorProcesses.FindFor(editors, icon.Entry.Path));

            // Check every second while an editor is loading or closing, so the dot updates promptly.
            _runningScanTimer.Interval =
                _projectIcons.Any(i => i.ShownState is EditorState.Starting or EditorState.Closing) ? 1000 : 3000;
        }
        catch (Exception ex)
        {
            Log.Warn($"Editor process scan failed: {ex.Message}");
        }
    }

    private void ShowFirstRunHint()
    {
        Config.ShownTrayHint = true;
        CommitConfig();

        // Give Explorer a moment to settle (matters when starting at sign-in).
        var timer = new System.Windows.Forms.Timer { Interval = 2500 };
        timer.Tick += (_, _) =>
        {
            timer.Dispose();
            _trayHintBalloonPending = true;
            _managerIcon.ShowBalloonTip(15000, "UnrealTray is running",
                "Windows may hide new tray icons. To keep your project icons visible, go to Settings > " +
                "Personalization > Taskbar > Other system tray icons and turn them on. Click here to open it.",
                ToolTipIcon.Info);
        };
        timer.Start();

        if (!Config.TrayProjects.Any())
            ShowSettings();
    }

    /// <summary>
    /// Settings allocates a burst of short-lived objects (discovery, list drawing). The GC would
    /// otherwise keep that memory around indefinitely in an app that then sits idle in the tray,
    /// so compact and hand it back to Windows once the window is gone.
    /// </summary>
    private static void ReleaseMemory()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

    private void RunOnUiThread(Action action)
    {
        try
        {
            if (!_uiInvoker.IsDisposed)
                _uiInvoker.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not marshal to UI thread: {ex.Message}");
        }
    }

    /// <summary>
    /// Pulls every icon out of the tray. Safe to call from any thread and more than once;
    /// used on normal exit and from the fatal-exception handler.
    /// </summary>
    public void RemoveAllIcons()
    {
        if (Interlocked.Exchange(ref _iconsRemoved, 1) == 1)
            return;

        foreach (var icon in _projectIcons.ToArray())
        {
            try { icon.Dispose(); } catch { /* best effort */ }
        }
        try
        {
            _managerIcon.Visible = false;
            _managerIcon.Dispose();
        }
        catch { /* best effort */ }
    }

    protected override void ExitThreadCore()
    {
        _settingsForm?.Close();
        RemoveAllIcons();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _runningScanTimer.Dispose();
            RemoveAllIcons();
            _showSettingsWait.Unregister(null);
            _exitWait.Unregister(null);
            _settingsForm?.Dispose();
            _managerMenu.Dispose();
            _appIcon.Dispose();
            _uiInvoker.Dispose();
            if (Current == this)
                Current = null;
        }
        base.Dispose(disposing);
    }
}
