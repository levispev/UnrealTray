using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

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

    /// <summary>Opens a file with a specific program.</summary>
    public static bool OpenWith(string exe, string file)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exe, [file]) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(file) })?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open {file} with {exe}: {ex.Message}");
            return false;
        }
    }

    /// <summary>The program Windows opens this type of file with, or null if there isn't one.</summary>
    public static string? DefaultApp(string file)
    {
        var exe = new StringBuilder(1024);
        var length = exe.Capacity;
        return AssocQueryString(0, ASSOCSTR_EXECUTABLE, Path.GetExtension(file), null, exe, ref length) == 0 &&
               exe.ToString() is var path && File.Exists(path) &&
               // What Windows gives for a file type nothing is registered for: the "Pick an app" window.
               !Path.GetFileName(path).Equals("OpenWith.exe", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;
    }

    private const int ASSOCSTR_EXECUTABLE = 2;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")]
    private static extern int AssocQueryString(int flags, int what, string extension, string? verb, StringBuilder result, ref int length);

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
