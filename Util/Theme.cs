using UnrealTray.Config;

namespace UnrealTray.Util;

/// <summary>Light/dark theming via WinForms' built-in color modes.</summary>
internal static class Theme
{
    /// <summary>
    /// Sets the app-wide color mode. Call before any window is created; windows that already exist
    /// don't fully re-theme, so on a live change the caller recreates the Settings window.
    /// </summary>
    public static void Apply(ThemeMode mode)
    {
        try
        {
            Application.SetColorMode(mode switch
            {
                ThemeMode.Light => SystemColorMode.Classic,
                ThemeMode.Dark => SystemColorMode.Dark,
                _ => SystemColorMode.System,
            });
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set color mode {mode}: {ex.Message}");
        }
    }

    public static bool IsDark => Application.IsDarkModeEnabled;

    /// <summary>Error-text red with enough contrast on the current background.</summary>
    public static Color ErrorText => IsDark ? Color.FromArgb(255, 138, 128) : Color.Firebrick;

    /// <summary>
    /// Makes a LinkLabel readable in dark mode. WinForms doesn't adapt its default dark-blue
    /// link color, which all but disappears on a dark background.
    /// </summary>
    public static void Style(LinkLabel link)
    {
        if (IsDark)
            link.LinkColor = Color.FromArgb(99, 180, 255);
    }
}
