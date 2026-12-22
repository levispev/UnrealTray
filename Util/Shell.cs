using System.Diagnostics;

namespace UnrealTray.Util;

/// <summary>Opening things with Windows: files, URIs and Explorer windows. Failures are logged, never thrown.</summary>
internal static class Shell
{
    /// <summary>Opens a file or URI with its default handler (e.g. a .sln in Visual Studio).</summary>
    public static bool Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open {target}: {ex.Message}");
            return false;
        }
    }

    public static void OpenTaskbarSettings() => Open("ms-settings:taskbar");

    /// <summary>
    /// Opens Explorer with the file selected, or on the folder itself, or on the file's folder if
    /// the file is gone. Runs explorer.exe directly: shell-executing a folder path can silently do
    /// nothing, depending on how folder verbs are registered on the machine.
    /// </summary>
    public static bool ShowInExplorer(string path)
    {
        var parent = Path.GetDirectoryName(path);
        var args = File.Exists(path) ? $"/select,\"{path}\""
            : Directory.Exists(path) ? $"\"{path}\""
            : Directory.Exists(parent) ? $"\"{parent}\""
            : null;
        if (args is null)
            return false;

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = false })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open Explorer at {path}: {ex.Message}");
            return false;
        }
    }
}
