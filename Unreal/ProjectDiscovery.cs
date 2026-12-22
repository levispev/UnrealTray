using System.Globalization;
using System.Text.RegularExpressions;
using UnrealTray.Util;

namespace UnrealTray.Unreal;

internal sealed record DiscoveredProject(string Path, DateTime? LastOpened);

/// <summary>
/// Finds .uproject files the way the editor's Project Browser knows about them: each engine
/// version's recently-opened list, plus the folders projects were created in.
/// </summary>
internal static partial class ProjectDiscovery
{
    private const int FolderScanDepth = 2;

    // Folders inside a project (or a repo) that never contain other projects and can be huge.
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Saved", "Intermediate", "Binaries", "DerivedDataCache", "Content", "Plugins", "Source",
        "Config", "Build", "Platforms", "node_modules",
    };

    [GeneratedRegex("ProjectName=\"([^\"]+)\"")]
    private static partial Regex ProjectNameField();

    [GeneratedRegex(@"LastOpenTime=(\d{4}\.\d{2}\.\d{2}-\d{2}\.\d{2}\.\d{2})")]
    private static partial Regex LastOpenTimeField();

    public static List<DiscoveredProject> Discover()
    {
        var lastOpened = new Dictionary<string, DateTime?>(StringComparer.OrdinalIgnoreCase);
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Unreal Projects"),
        };

        foreach (var ini in EditorSettingsFiles())
            ReadEditorSettings(ini, lastOpened, folders);

        foreach (var folder in folders)
            ScanFolder(folder, FolderScanDepth, lastOpened);

        return lastOpened
            .Where(kv => File.Exists(kv.Key))
            .Select(kv => new DiscoveredProject(kv.Key, kv.Value))
            .ToList();
    }

    /// <summary>%LOCALAPPDATA%\UnrealEngine\&lt;version&gt;\Saved\Config\WindowsEditor (UE5) or \Windows (UE4).</summary>
    private static IEnumerable<string> EditorSettingsFiles()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnrealEngine");
        if (!Directory.Exists(root))
            yield break;

        foreach (var versionDir in SafeDirectories(root))
        {
            foreach (var platform in new[] { "WindowsEditor", "Windows" })
            {
                var ini = Path.Combine(versionDir, "Saved", "Config", platform, "EditorSettings.ini");
                if (File.Exists(ini))
                    yield return ini;
            }
        }
    }

    private static void ReadEditorSettings(string ini, Dictionary<string, DateTime?> lastOpened, HashSet<string> folders)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(ini);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read {ini}: {ex.Message}");
            return;
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimStart('+', ' ', '\t');
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            var key = line[..eq];
            var value = line[(eq + 1)..].Trim();
            if (key.Equals("RecentlyOpenedProjectFiles", StringComparison.OrdinalIgnoreCase))
            {
                // UE5: (ProjectName="C:/Projects/MyGame/MyGame.uproject",LastOpenTime=2026.01.31-18.30.00); UE4: a bare path.
                var nameMatch = ProjectNameField().Match(value);
                var path = nameMatch.Success ? nameMatch.Groups[1].Value : value.Trim('"');
                Add(lastOpened, path, ParseLastOpenTime(value));
            }
            else if (key.Equals("CreatedProjectPaths", StringComparison.OrdinalIgnoreCase) && value.Length > 0)
            {
                folders.Add(value.Trim('"'));
            }
        }
    }

    private static DateTime? ParseLastOpenTime(string value)
    {
        var match = LastOpenTimeField().Match(value);
        // UE stores this as UTC.
        return match.Success && DateTime.TryParseExact(match.Groups[1].Value, "yyyy.MM.dd-HH.mm.ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)
            ? utc.ToLocalTime()
            : null;
    }

    private static void ScanFolder(string dir, int depth, Dictionary<string, DateTime?> lastOpened)
    {
        if (!Directory.Exists(dir))
            return;

        try
        {
            var projects = Directory.GetFiles(dir, "*.uproject");
            foreach (var project in projects)
                Add(lastOpened, project, null);

            // A project folder won't have other projects nested inside it.
            if (projects.Length > 0 || depth <= 0)
                return;

            foreach (var sub in SafeDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (!name.StartsWith('.') && !SkippedFolders.Contains(name))
                    ScanFolder(sub, depth - 1, lastOpened);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable folder; skip it.
        }
    }

    private static void Add(Dictionary<string, DateTime?> lastOpened, string path, DateTime? opened)
    {
        // Invalid paths come back unchanged and are dropped by Discover's File.Exists filter.
        var full = AppPaths.Normalize(path);
        if (!full.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase))
            return;

        if (!lastOpened.TryGetValue(full, out var existing) || (opened is not null && (existing is null || opened > existing)))
            lastOpened[full] = opened ?? existing;
    }

    private static string[] SafeDirectories(string dir)
    {
        try { return Directory.GetDirectories(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }
}
