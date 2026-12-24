using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using UnrealTray.Util;

namespace UnrealTray.Unreal;

internal enum EditorState
{
    /// <summary>Process running, main editor window not up yet (splash screen / loading).</summary>
    Starting,
    /// <summary>Main editor window is up and responding.</summary>
    Open,
    /// <summary>Main editor window is flagged as hung by Windows and doesn't answer messages.</summary>
    NotResponding,
    /// <summary>
    /// Main window gone but the process is still shutting down. Never reported by a snapshot (it
    /// looks like Starting); the tray icon infers it from having seen this process open.
    /// </summary>
    Closing,
}

/// <summary>
/// A running editor process: the .uproject files on its command line (as full paths), its state,
/// and its main editor window once that exists.
/// </summary>
internal sealed record EditorProcess(int Pid, IReadOnlyList<string> Projects, EditorState State, IntPtr MainWindow);

/// <summary>
/// Finds running Unreal Editor instances, which project each has open (from their command lines;
/// the .uproject path is always on it) and whether each is loading, open or hung. Also brings
/// their windows to the front and ends them.
/// </summary>
internal static partial class EditorProcesses
{
    // UnrealEditor.exe, or UnrealEditor-Win64-DebugGame.exe when the editor is started from an IDE in
    // the DebugGame configuration. The -Cmd versions are the same program for command-line use.
    [GeneratedRegex(@"^(UnrealEditor|UE4Editor)(-Win(64|Arm64)-(DebugGame|Debug))?(?<cmd>-Cmd)?\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex EditorExe();

    internal static bool IsEditorExe(string exe) => EditorExe().Match(exe) is { Success: true } m && !m.Groups["cmd"].Success;

    /// <summary>
    /// Every editor that's running. Leaves out the same exe running as something else: a standalone
    /// game, a dedicated server or a commandlet such as a cook.
    /// </summary>
    public static List<EditorProcess> Snapshot()
    {
        var found = new List<(int Pid, string CommandLine)>();
        foreach (var (pid, _, exe) in ProcessList())
        {
            if (IsEditorExe(exe) && ReadCommandLine(pid) is { } commandLine && IsEditorSession(commandLine))
                found.Add((pid, commandLine));
        }
        if (found.Count == 0)
            return new List<EditorProcess>();

        var mainWindows = FindMainEditorWindows(found.Select(f => f.Pid).ToHashSet());
        return found.Select(f =>
        {
            var window = mainWindows.GetValueOrDefault(f.Pid);
            var state = window == IntPtr.Zero ? EditorState.Starting
                : IsHung(window) ? EditorState.NotResponding
                : EditorState.Open;
            return new EditorProcess(f.Pid, ProjectsOnCommandLine(f.CommandLine), state, window);
        }).ToList();
    }

    /// <summary>
    /// Windows' hung flag alone isn't enough: it can be set for an editor sitting in the background
    /// that still answers messages within milliseconds. So when the flag is set, ask the window
    /// directly, and only believe it if there's no answer in time.
    /// </summary>
    private static bool IsHung(IntPtr window)
    {
        if (!IsHungAppWindow(window))
            return false;

        // No SMTO_ABORTIFHUNG: it gives up early based on the same flag. Failures other than a
        // timeout (e.g. the window closed in the meantime) say nothing about being hung.
        return SendMessageTimeout(window, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_NORMAL, HungReplyTimeoutMs, out _) == IntPtr.Zero
               && Marshal.GetLastPInvokeError() == ERROR_TIMEOUT;
    }

    /// <summary>The editor process that has this project open, if any. One with its main window up wins over one still loading.</summary>
    public static EditorProcess? FindFor(IEnumerable<EditorProcess> snapshot, string uprojectPath) =>
        FindAllFor(snapshot, uprojectPath).OrderBy(p => p.MainWindow == IntPtr.Zero).FirstOrDefault();

    /// <summary>Every editor process that has this project open (normally one).</summary>
    public static List<EditorProcess> FindAllFor(IEnumerable<EditorProcess> snapshot, string uprojectPath)
    {
        var wanted = AppPaths.Normalize(uprojectPath);
        return snapshot.Where(p =>
            p.Projects.Any(project => string.Equals(project, wanted, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>Whether an editor has any project inside this folder open.</summary>
    public static bool IsAnyOpenIn(string folder)
    {
        var prefix = Path.TrimEndingDirectorySeparator(AppPaths.Normalize(folder)) + Path.DirectorySeparatorChar;
        return Snapshot().Any(p => p.Projects.Any(project => project.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    // Processes the editor starts for its own use, which go when it goes. Anything else it started,
    // like an IDE opened from inside Unreal, is a child process too but is deliberately left running.
    private static readonly HashSet<string> EditorHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "ShaderCompileWorker.exe", "LiveCodingConsole.exe", "InterchangeWorker.exe", "UnrealBuildTool.exe",
        "CrashReportClient.exe", "CrashReportClientEditor.exe", "UnrealCEFSubProcess.exe", "EpicWebHelper.exe",
    };

    // An editor exe started by the editor is a standalone game or a commandlet.
    private static bool IsEditorHelper(string exe) => EditorHelpers.Contains(exe) || EditorExe().IsMatch(exe);

    /// <summary>
    /// Ends the given editor processes and the Unreal helper processes they started (shader compile
    /// workers, Live Coding, game instances...). Other child processes are left alone. Returns the
    /// error messages for any that couldn't be ended.
    /// </summary>
    public static List<string> Terminate(IEnumerable<int> pids)
    {
        var processes = ProcessList();
        var errors = new List<string>();
        foreach (var pid in pids)
        {
            // Collect the helpers before ending the editor, then end the editor first so it can't start new ones.
            foreach (var target in HelperDescendants(pid, processes).Prepend(pid))
            {
                try
                {
                    using var process = Process.GetProcessById(target);
                    var name = process.ProcessName;
                    process.Kill();
                    process.WaitForExit(3000); // So the next scan doesn't still see it.
                    Log.Info($"Ended {name} ({target})");
                }
                catch (ArgumentException)
                {
                    // Already exited.
                }
                catch (Exception ex)
                {
                    Log.Error($"Could not end process {target}", ex);
                    errors.Add(ex.Message);
                }
            }
        }
        return errors;
    }

    /// <summary>
    /// The editor's child processes that are Unreal helpers, and their helper children in turn.
    /// A non-helper child (e.g. an IDE) and everything under it is skipped.
    /// </summary>
    private static List<int> HelperDescendants(int root, List<(int Pid, int Parent, string Exe)> processes)
    {
        var result = new List<int>();
        var queue = new Queue<int>([root]);
        while (queue.TryDequeue(out var parent))
        {
            var parentStarted = StartTime(parent);
            foreach (var (pid, _, exe) in processes.Where(p => p.Parent == parent && p.Pid != parent))
            {
                // Parent IDs can be stale (Windows reuses process IDs), so a real child must have started after its parent.
                if (!IsEditorHelper(exe) || parentStarted is null || !(StartTime(pid) >= parentStarted))
                    continue;
                result.Add(pid);
                queue.Enqueue(pid);
            }
        }
        return result;
    }

    private static DateTime? StartTime(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Every running process with its parent's ID and exe name, from one Toolhelp snapshot.</summary>
    private static List<(int Pid, int Parent, string Exe)> ProcessList()
    {
        var list = new List<(int, int, string)>();
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == INVALID_HANDLE_VALUE)
            return list;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
                list.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return list;
    }

    /// <summary>
    /// The main editor window per process, in one pass over the top-level windows: the visible
    /// window titled "&lt;Project&gt; - Unreal Editor". While loading, the only window is the splash
    /// screen (class SplashScreenClass, titled "Unreal Editor - &lt;Project&gt;"), so a process
    /// without a main window is still starting.
    /// </summary>
    private static Dictionary<int, IntPtr> FindMainEditorWindows(HashSet<int> pids)
    {
        var result = new Dictionary<int, IntPtr>();
        var text = new System.Text.StringBuilder(256);
        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (!pids.Contains((int)pid) || result.ContainsKey((int)pid) || !IsWindowVisible(hWnd))
                return true;

            text.Clear();
            GetClassName(hWnd, text, text.Capacity);
            if (text.ToString() == "SplashScreenClass")
                return true;

            text.Clear();
            GetWindowText(hWnd, text, text.Capacity);
            if (text.ToString().Contains(" - Unreal Editor", StringComparison.OrdinalIgnoreCase))
                result[(int)pid] = hWnd;
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>False if the command line turns the editor exe into a game, a server or a commandlet.</summary>
    internal static bool IsEditorSession(string commandLine) =>
        !SplitCommandLine(commandLine).Skip(1).Any(arg =>
            arg.Equals("-game", StringComparison.OrdinalIgnoreCase) ||
            arg.Equals("-server", StringComparison.OrdinalIgnoreCase) ||
            arg.StartsWith("-run=", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Pulls the .uproject path(s) out of an editor command line, as full paths. They come in several
    /// shapes: absolute with backslashes (UnrealTray, shortcuts), absolute with forward slashes (the
    /// launcher, UnrealVersionSelector), relative to the editor's Binaries folder (the editor's own
    /// "Restart"), or as -project=path.
    /// </summary>
    internal static List<string> ProjectsOnCommandLine(string commandLine)
    {
        var args = SplitCommandLine(commandLine);
        var projects = new List<string>();
        if (args.Count == 0)
            return projects;

        // UE resolves a relative project path against its base directory: the folder the exe is in.
        var exeDir = Path.GetDirectoryName(AppPaths.Normalize(args[0])) ?? "";
        foreach (var raw in args.Skip(1))
        {
            var arg = raw.StartsWith("-project=", StringComparison.OrdinalIgnoreCase) ? raw["-project=".Length..].Trim('"') : raw;
            if (!arg.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase))
                continue;

            var path = arg.Replace('/', '\\');
            try
            {
                projects.Add(Path.IsPathFullyQualified(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(exeDir, path)));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Malformed path on someone else's command line; ignore it.
            }
        }
        return projects;
    }

    /// <summary>Splits a command line exactly the way the process itself will have (CommandLineToArgvW).</summary>
    private static List<string> SplitCommandLine(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var count);
        if (argv == IntPtr.Zero)
            return new List<string>();
        try
        {
            var args = new List<string>(count);
            for (int i = 0; i < count; i++)
                args.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size)) ?? "");
            return args;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    /// <summary>
    /// Brings the editor's main window to the front (or its splash screen while it's still loading),
    /// restoring it if minimized. Returns false if it has no window at all or has exited.
    /// </summary>
    public static bool Focus(EditorProcess editor)
    {
        var window = editor.MainWindow;
        if (window == IntPtr.Zero)
        {
            try
            {
                using var process = Process.GetProcessById(editor.Pid);
                window = process.MainWindowHandle;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
        if (window == IntPtr.Zero)
            return false;

        // Windows only lets the process that received the last input event take the foreground.
        // An empty synthetic input event counts, and unlike the Alt-key trick has no side effects.
        var input = new INPUT { type = INPUT_MOUSE };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());

        if (IsIconic(window))
            ShowWindow(window, SW_RESTORE);
        return SetForegroundWindow(window);
    }

    private static string? ReadCommandLine(int pid)
    {
        using var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle.IsInvalid)
            return null;

        NtQueryInformationProcess(handle, ProcessCommandLineInformation, IntPtr.Zero, 0, out var length);
        if (length <= 0)
            return null;

        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, length, out _) != 0)
                return null;

            // The buffer starts with a UNICODE_STRING whose Buffer points further into the same block.
            var text = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            return Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read command line of process {pid}: {ex.Message}");
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int ProcessCommandLineInformation = 60;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint INPUT_MOUSE = 0;
    private const int SW_RESTORE = 9;
    private const uint WM_NULL = 0x0;
    private const uint SMTO_NORMAL = 0x0;
    private const int ERROR_TIMEOUT = 1460;

    // Snapshots run on the UI thread, so this is also how long a hung editor can hold it up.
    private const uint HungReplyTimeoutMs = 500;

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi; // Largest member of the native union, so the struct size is right.
    }

    private const uint TH32CS_SNAPPROCESS = 0x2;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint message, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle handle, int infoClass, IntPtr info, int infoLength, out int returnLength);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
