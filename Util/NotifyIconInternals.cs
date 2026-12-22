using System.Reflection;

namespace UnrealTray.Util;

/// <summary>
/// The two private NotifyIcon fields UnrealTray needs: its hidden window (for calling Shell_NotifyIcon
/// directly) and its icon ID (which WinForms numbers 1, 2, 3... in creation order). Every use falls
/// back to normal WinForms behavior if a future .NET version renames them.
/// </summary>
internal static class NotifyIconInternals
{
    private static readonly FieldInfo? WindowField =
        typeof(NotifyIcon).GetField("_window", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? IdField =
        typeof(NotifyIcon).GetField("_id", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>The window handle and icon ID that identify this icon to the shell, if available.</summary>
    public static bool TryGetIdentity(NotifyIcon icon, out IntPtr window, out uint id)
    {
        window = WindowField?.GetValue(icon) is NativeWindow nativeWindow ? nativeWindow.Handle : IntPtr.Zero;
        id = IdField?.GetValue(icon) is uint value ? value : 0;
        return window != IntPtr.Zero && id != 0;
    }

    /// <summary>
    /// Replaces the icon's ID. Must be called before the icon is first shown, since the shell is
    /// told the ID when the icon is added.
    /// </summary>
    public static void TrySetId(NotifyIcon icon, uint id)
    {
        try
        {
            if (IdField?.FieldType == typeof(uint))
                IdField.SetValue(icon, id);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set tray icon ID {id}; using the default: {ex.Message}");
        }
    }
}
