using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace UnrealTray.Util;

/// <summary>
/// Gives the process an explicit AppUserModelID and registers its name and icon, so Windows
/// notifications show "UnrealTray" with the app icon in the toast header. Without this, Windows
/// derives an ID from the exe path and has no icon on file for it, so it shows a blank placeholder.
/// </summary>
internal static class AppIdentity
{
    public const string AppUserModelId = "UnrealTray";
    private const string RegistryKey = @"Software\Classes\AppUserModelId\" + AppUserModelId;

    /// <summary>Call at startup, before any window or tray icon is created.</summary>
    public static void Apply()
    {
        try
        {
            SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set AppUserModelID: {ex.Message}");
        }

        try
        {
            RegisterNameAndIcon();
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not register notification name/icon: {ex.Message}");
        }
    }

    /// <summary>
    /// The registration needs the icon as an image file on disk, so write the embedded app icon
    /// out as a PNG (only when it has changed) and point the registry at it.
    /// </summary>
    private static void RegisterNameAndIcon()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnrealTray");
        Directory.CreateDirectory(dir);
        var iconPath = Path.Combine(dir, "notification-icon.png");

        if (LargestPngFrame(IconFactory.AppIconBytes) is not { } png)
            return;
        if (!File.Exists(iconPath) || !File.ReadAllBytes(iconPath).AsSpan().SequenceEqual(png))
            File.WriteAllBytes(iconPath, png);

        using var key = Registry.CurrentUser.CreateSubKey(RegistryKey, writable: true);
        SetIfChanged(key, "DisplayName", "UnrealTray");
        SetIfChanged(key, "IconUri", iconPath);
    }

    /// <summary>
    /// The embedded app.ico stores its 256px frame as PNG (see tools\make-icon.ps1).
    /// System.Drawing.Icon skips that frame, so read it straight out of the ICO directory.
    /// </summary>
    private static byte[]? LargestPngFrame(byte[] ico)
    {
        int count = BitConverter.ToUInt16(ico, 4), bestSize = 0;
        byte[]? best = null;
        ReadOnlySpan<byte> pngSignature = stackalloc byte[] { 0x89, 0x50, 0x4E, 0x47 };
        for (int i = 0; i < count; i++)
        {
            var entry = 6 + 16 * i;
            int size = ico[entry] == 0 ? 256 : ico[entry];
            int length = BitConverter.ToInt32(ico, entry + 8), offset = BitConverter.ToInt32(ico, entry + 12);
            if (size > bestSize && offset + length <= ico.Length && ico.AsSpan(offset, 4).SequenceEqual(pngSignature))
            {
                bestSize = size;
                best = ico.AsSpan(offset, length).ToArray();
            }
        }
        return best;
    }

    private static void SetIfChanged(RegistryKey key, string name, string value)
    {
        if (key.GetValue(name) as string != value)
            key.SetValue(name, value, RegistryValueKind.String);
    }

    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SetCurrentProcessExplicitAppUserModelID([MarshalAs(UnmanagedType.LPWStr)] string appId);
}
