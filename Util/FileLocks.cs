using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UnrealTray.Util;

/// <summary>Finds files that another program has open in a way that stops them being replaced.</summary>
internal static class FileLocks
{
    public static string? FirstLocked(IEnumerable<string> paths) => paths.FirstOrDefault(IsLocked);

    // Delete access catches ordinary open files, write access catches loaded DLLs. They're separate
    // attempts because a read-only file always refuses write access.
    private static bool IsLocked(string path) => IsRefused(path, DELETE) || IsRefused(path, GENERIC_WRITE);

    private static bool IsRefused(string path, uint access)
    {
        // The prefix allows paths over 260 characters, which are common in Unreal projects.
        using var handle = CreateFileW(@"\\?\" + Path.GetFullPath(path), access, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        return handle.IsInvalid && Marshal.GetLastPInvokeError() == ERROR_SHARING_VIOLATION;
    }

    private const uint DELETE = 0x00010000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_ALL = 0x7;
    private const uint OPEN_EXISTING = 3;
    private const int ERROR_SHARING_VIOLATION = 32;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flags, IntPtr templateFile);
}
