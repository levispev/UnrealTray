using System.Security;
using Microsoft.Win32;
using UnrealTray.Config;
using UnrealTray.Util;

namespace UnrealTray.Unreal;

/// <summary>The file that opens a project's code, and the program to open it in, if known.</summary>
internal sealed record CodeWorkspace(string Path, string? App)
{
    public bool Open() => App is null || App == Shell.DefaultApp(Path) ? Shell.Open(Path) : Shell.OpenWith(App, Path);
}

/// <summary>
/// Finds the IDE a project's code opens in: the one chosen in Unreal under Editor Preferences >
/// Source Code, or whatever Windows opens solutions with if that isn't set or can't be found.
/// </summary>
internal static class CodeEditor
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string UninstallKey32 = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    private const int MissingRecheckMs = 60_000;

    // Looking through the installed programs is too slow to do every time a menu opens.
    private static readonly Dictionary<(string Exe, string Name), (string? File, long Tick)> Installed = new();

    public static CodeWorkspace? Find(ProjectEntry project)
    {
        var accessor = PreferredAccessor(project);
        var preferred = accessor is not null && AppFor(accessor) is var (exe, name) ? FindInstalled(exe, name) : null;
        // Rider can open the .uproject itself, and then there may never be a solution.
        if (preferred is not null && OpensUproject(accessor!) && ProjectTools.HasCppSource(project))
            return new CodeWorkspace(project.Path, preferred);
        if (preferred is not null && Path.GetFileName(preferred).Equals("Code.exe", StringComparison.OrdinalIgnoreCase))
        {
            // VS Code would show a solution as text. Unreal generates a workspace file for it instead.
            var workspace = Path.Combine(project.ProjectDir, project.ProjectName + ".code-workspace");
            if (File.Exists(workspace))
                return new CodeWorkspace(workspace, preferred);
            preferred = null;
        }
        return ProjectTools.FindSolution(project) is { } solution
            ? new CodeWorkspace(solution, preferred ?? Shell.DefaultApp(solution))
            : null;
    }

    private static string? PreferredAccessor(ProjectEntry project) =>
        SettingsFile(EngineResolver.Resolve(project.Path)) is { } ini ? ReadPreferredAccessor(ini) : null;

    internal static bool OpensUproject(string accessor) =>
        accessor.StartsWith("Rider", StringComparison.OrdinalIgnoreCase) && accessor.EndsWith("uproject", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The exe for one of Unreal's source code accessors, and text its name in Windows' list of
    /// installed programs has to contain. Null for ones that don't open solutions, and for
    /// "VisualStudioSourceCodeAccessor", which means any version: Windows picks a suitable one itself.
    /// </summary>
    internal static (string Exe, string Name)? AppFor(string accessor)
    {
        // "Rider", or with a version or "uproject" after it.
        if (accessor.StartsWith("Rider", StringComparison.OrdinalIgnoreCase))
            return ("rider64.exe", "Rider");
        if (accessor.Equals("VisualStudioCode", StringComparison.OrdinalIgnoreCase))
            return ("Code.exe", "Visual Studio Code");
        const string visualStudio = "VisualStudio";
        if (accessor.StartsWith(visualStudio + "20", StringComparison.OrdinalIgnoreCase))
            return ("devenv.exe", accessor[visualStudio.Length..]);
        return null;
    }

    /// <summary>Installed engines keep editor settings per version in the user's profile, source builds in their own folder.</summary>
    private static string? SettingsFile(EngineResolution engine)
    {
        if (engine.EngineRoot is null || engine.EngineVersion is null)
            return null;
        var engineDir = Path.Combine(engine.EngineRoot, "Engine");
        var saved = File.Exists(Path.Combine(engineDir, "Build", "InstalledBuild.txt"))
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnrealEngine",
                string.Join('.', engine.EngineVersion.Split('.').Take(2)), "Saved")
            : Path.Combine(engineDir, "Saved");
        return new[] { "WindowsEditor", "Windows" } // UE5, UE4
            .Select(platform => Path.Combine(saved, "Config", platform, "EditorSettings.ini"))
            .FirstOrDefault(File.Exists);
    }

    internal static string? ReadPreferredAccessor(string ini)
    {
        const string key = "PreferredAccessor=";
        try
        {
            return File.ReadLines(ini)
                .FirstOrDefault(line => line.StartsWith(key, StringComparison.OrdinalIgnoreCase))?[key.Length..].Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FindInstalled(string exe, string name)
    {
        if (Installed.TryGetValue((exe, name), out var known) &&
            (known.File is null ? Environment.TickCount64 - known.Tick < MissingRecheckMs : File.Exists(known.File)))
            return known.File;

        string? file = null;
        try
        {
            file = SearchInstalled(exe, name);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.Warn($"Could not look for {name} in the installed programs: {ex.Message}");
        }
        Installed[(exe, name)] = (file, Environment.TickCount64);
        return file;
    }

    private static string? SearchInstalled(string exe, string name)
    {
        foreach (var (root, path) in new[] { (Registry.CurrentUser, UninstallKey), (Registry.LocalMachine, UninstallKey), (Registry.LocalMachine, UninstallKey32) })
        {
            using var programs = root.OpenSubKey(path);
            foreach (var id in programs?.GetSubKeyNames() ?? [])
            {
                using var program = programs!.OpenSubKey(id);
                // The icon is the exe itself, sometimes quoted or followed by an icon index.
                if (program?.GetValue("DisplayIcon") is string icon &&
                    icon.Split(',')[0].Trim('"') is var file &&
                    file.EndsWith(@"\" + exe, StringComparison.OrdinalIgnoreCase) &&
                    program.GetValue("DisplayName") is string displayName &&
                    displayName.Contains(name, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(file))
                {
                    return file;
                }
            }
        }
        return null;
    }
}
