using System.Text.Json;
using System.Text.Json.Serialization;
using UnrealTray.Util;

namespace UnrealTray.Config;

internal sealed class AppConfig
{
    public bool StartWithWindows { get; set; }
    public bool ShownTrayHint { get; set; }

    /// <summary>Informational notifications (launching, project files generated). Errors always show.</summary>
    public bool ShowNotifications { get; set; } = true;

    /// <summary>Settings window theme. The default follows Windows' light/dark setting.</summary>
    public ThemeMode Theme { get; set; } = ThemeMode.System;

    public List<ProjectEntry> Projects { get; set; } = new();

    /// <summary>
    /// Why an existing config file couldn't be read, or null. The app then runs on defaults, and
    /// <see cref="Save"/> refuses to write so those defaults can't replace the user's settings.
    /// </summary>
    [JsonIgnore]
    public string? LoadError { get; private init; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>
    /// Loads the config. A missing file gives an empty config, and a corrupt one is backed up
    /// first. A file that can't be read at all is left alone (see <see cref="LoadError"/>).
    /// </summary>
    public static AppConfig Load()
    {
        var path = AppPaths.ConfigFile;
        if (!File.Exists(path))
            return new AppConfig();

        try
        {
            var json = File.ReadAllText(path);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
                         ?? throw new JsonException("Config file is empty or null.");
            config.Normalize();
            return config;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backup = Path.Combine(AppPaths.DataDir, $"config.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            Log.Error($"Config is corrupt, backing up to {backup} and starting fresh", ex);
            try { File.Move(path, backup, overwrite: true); }
            catch (Exception moveEx)
            {
                Log.Error("Could not back up corrupt config", moveEx);
                return Unreadable(moveEx);
            }
            return new AppConfig();
        }
        catch (Exception ex)
        {
            Log.Error("Could not read config; running on defaults without saving", ex);
            return Unreadable(ex);
        }
    }

    // Not a first run, so the first-run hint stays off.
    private static AppConfig Unreadable(Exception ex) => new() { LoadError = ex.Message, ShownTrayHint = true };

    /// <summary>Writes to a temp file and then swaps it in, so a crash mid-write can't corrupt the config.</summary>
    public void Save()
    {
        if (LoadError is not null)
            throw new IOException($"The existing settings couldn't be read, so they were left as they are. {LoadError}");

        Directory.CreateDirectory(AppPaths.DataDir);
        var path = AppPaths.ConfigFile;
        var temp = path + ".tmp";

        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));

        if (File.Exists(path))
        {
            try
            {
                File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (IOException ex)
            {
                // File.Replace can fail on some filesystems (e.g. network shares); fall back to a move.
                Log.Warn($"File.Replace failed ({ex.Message}); falling back to move");
            }
        }

        File.Move(temp, path, overwrite: true);
    }

    private void Normalize()
    {
        Projects ??= new List<ProjectEntry>();
        Projects.RemoveAll(p => p is null || string.IsNullOrWhiteSpace(p.Path));

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Projects)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !seenIds.Add(p.Id))
            {
                p.Id = ProjectEntry.NewId();
                seenIds.Add(p.Id);
            }
            p.ExtraArgs ??= "";
        }
    }

    public ProjectEntry? FindByPath(string uprojectPath)
    {
        var full = AppPaths.Normalize(uprojectPath);
        return Projects.FirstOrDefault(p => string.Equals(AppPaths.Normalize(p.Path), full, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Projects that get a tray icon, in tray order.</summary>
    [JsonIgnore]
    public IEnumerable<ProjectEntry> TrayProjects => Projects.Where(p => p.ShowInTray);

    // Well clear of the IDs WinForms hands out itself (1, 2, 3...), which the manager icon uses.
    private const uint FirstTrayId = 100;

    /// <summary>
    /// Gives every tray project without a TrayId a new one (and fixes duplicates from hand-edited
    /// configs). Returns true if anything changed, so the caller knows to save.
    /// </summary>
    public bool AssignTrayIds()
    {
        var changed = false;
        var used = new HashSet<uint>();
        foreach (var p in Projects.Where(p => p.TrayId is not null))
        {
            if (!used.Add(p.TrayId!.Value))
            {
                p.TrayId = null;
                changed = true;
            }
        }

        var next = Math.Max(FirstTrayId, used.Count == 0 ? FirstTrayId : used.Max() + 1);
        foreach (var p in TrayProjects.Where(p => p.TrayId is null))
        {
            p.TrayId = next++;
            changed = true;
        }
        return changed;
    }
}

internal enum ThemeMode
{
    /// <summary>Follow Windows' app light/dark setting.</summary>
    System,
    Light,
    Dark,
}

internal enum IconMode
{
    /// <summary>The project's thumbnail or Project Browser screenshot, falling back to initials.</summary>
    ProjectImage,
    /// <summary>A generated tile with the project's initials.</summary>
    Initials,
    /// <summary>A user-chosen .ico/.png/.jpg/.bmp (<see cref="ProjectEntry.IconOverride"/>).</summary>
    Custom,
}

internal sealed class ProjectEntry
{
    public string Id { get; set; } = NewId();
    public string Path { get; set; } = "";
    public string? DisplayName { get; set; }
    /// <summary>Custom icon file. Kept when switching to another icon mode, so switching back restores it.</summary>
    public string? IconOverride { get; set; }

    /// <summary>
    /// Where the tray icon comes from. Null until the user picks one, which means Custom if
    /// <see cref="IconOverride"/> is set and ProjectImage otherwise.
    /// </summary>
    public IconMode? IconMode { get; set; }

    public string ExtraArgs { get; set; } = "";

    /// <summary>False keeps the project (and its settings) known to the app without a tray icon.</summary>
    public bool ShowInTray { get; set; } = true;

    /// <summary>
    /// Permanent ID for this project's tray icon, assigned the first time it goes in the tray. Windows
    /// keeps one taskbar-settings entry (and the user's show/hide choice) per icon ID, so a stable ID
    /// means one entry per project, rather than a new one every time an icon is re-created.
    /// </summary>
    public uint? TrayId { get; set; }

    public static string NewId() => Guid.NewGuid().ToString();

    public static ProjectEntry FromPath(string uprojectPath)
    {
        var full = System.IO.Path.GetFullPath(uprojectPath);
        return new ProjectEntry
        {
            Path = full,
            DisplayName = System.IO.Path.GetFileNameWithoutExtension(full),
        };
    }

    [JsonIgnore]
    public string ProjectName => System.IO.Path.GetFileNameWithoutExtension(Path);

    [JsonIgnore]
    public string ProjectDir => System.IO.Path.GetDirectoryName(Path) ?? "";

    /// <summary>Display name, falling back to the .uproject file name.</summary>
    [JsonIgnore]
    public string EffectiveName => string.IsNullOrWhiteSpace(DisplayName) ? ProjectName : DisplayName.Trim();

    [JsonIgnore]
    public IconMode EffectiveIconMode =>
        IconMode ?? (string.IsNullOrWhiteSpace(IconOverride) ? Config.IconMode.ProjectImage : Config.IconMode.Custom);

    [JsonIgnore]
    public bool Exists => File.Exists(Path);

    public override string ToString() => EffectiveName;
}
