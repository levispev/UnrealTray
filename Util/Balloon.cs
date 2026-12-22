using System.Runtime.InteropServices;

namespace UnrealTray.Util;

/// <summary>
/// Shows a tray notification with a custom image. NotifyIcon.ShowBalloonTip only offers the stock
/// Info/Warning/Error icons, so Windows' toast shows a generic image; this calls Shell_NotifyIcon
/// directly with NIIF_USER and our own large icon on the same tray icon, so NotifyIcon's
/// BalloonTipClicked/BalloonTipClosed events still fire.
/// </summary>
internal static class Balloon
{
    /// <summary>Size of the notification image (the toast shows it at roughly 48px at 100% scaling).</summary>
    public static int ImageSize => Math.Clamp(SystemInformation.IconSize.Width * 2, 48, 128);

    /// <summary>
    /// Shows the notification with <paramref name="image"/>. Falls back to the stock balloon if the
    /// WinForms internals this relies on aren't there (a future .NET version) or the call fails.
    /// Keep <paramref name="image"/> alive while the notification may still be on screen.
    /// </summary>
    public static void Show(NotifyIcon notifyIcon, string title, string text, Icon image)
    {
        text = string.IsNullOrWhiteSpace(text) ? " " : text;
        if (TryShowCustom(notifyIcon, title, text, image))
            return;
        notifyIcon.ShowBalloonTip(3000, title, text, ToolTipIcon.Info);
    }

    private static bool TryShowCustom(NotifyIcon notifyIcon, string title, string text, Icon image)
    {
        try
        {
            if (!notifyIcon.Visible || !NotifyIconInternals.TryGetIdentity(notifyIcon, out var window, out var id))
                return false;

            var data = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = window,
                uID = id,
                uFlags = NIF_INFO,
                szInfo = Truncate(text, 255),
                szInfoTitle = Truncate(title, 63),
                dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON,
                hBalloonIcon = image.Handle,
            };
            return Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        catch (Exception ex)
        {
            Log.Warn($"Custom notification failed, using the standard one: {ex.Message}");
            return false;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private const uint NIM_MODIFY = 0x1;
    private const uint NIF_INFO = 0x10;
    private const uint NIIF_USER = 0x4;
    private const uint NIIF_LARGE_ICON = 0x20;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATAW data);
}
