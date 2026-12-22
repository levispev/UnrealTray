using UnrealTray.Config;
using UnrealTray.Util;

namespace UnrealTray;

internal static class Program
{
    // "Local\" names are per Windows session, so each signed-in user gets their own instance.
    private const string MutexName = @"Local\UnrealTray.SingleInstance.3F6C2B1E";
    private const string ShowSettingsEventName = @"Local\UnrealTray.ShowSettings.3F6C2B1E";
    private const string ExitEventName = @"Local\UnrealTray.Exit.3F6C2B1E";

    /// <summary>
    /// Runs the tray app. If it's already running, a second launch opens the running
    /// instance's Settings instead; <c>--exit</c> asks the running instance to quit cleanly.
    /// </summary>
    [STAThread]
    private static void Main(string[] args)
    {
        bool exitRequested = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            SignalExistingInstance(exitRequested ? ExitEventName : ShowSettingsEventName);
            return;
        }
        if (exitRequested)
            return;

        // Before any window or tray icon exists, so notifications are attributed to it.
        AppIdentity.Apply();

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        var config = AppConfig.Load();
        Theme.Apply(config.Theme); // Has to be set before the first window exists.

        // UI-thread exceptions: log and keep running.
        // Anything else is fatal: pull our icons out of the tray before the process dies,
        // otherwise they linger as ghosts until hovered.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            Log.Error("Unhandled UI exception", e.Exception);
            TrayContext.Current?.ShowError("UnrealTray hit an error", e.Exception.Message);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Error("Fatal unhandled exception", e.ExceptionObject as Exception);
            TrayContext.Current?.RemoveAllIcons();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => TrayContext.Current?.RemoveAllIcons();

        using var showSettingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSettingsEventName);
        using var exitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);

        Log.Info($"Starting UnrealTray {Application.ProductVersion} from {Environment.ProcessPath}");
        TrayContext? context = null;
        try
        {
            context = new TrayContext(config, showSettingsSignal, exitSignal);
            Application.Run(context);
        }
        finally
        {
            context?.Dispose();
            Log.Info("Exited");
        }
    }

    private static void SignalExistingInstance(string eventName)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out var handle))
            {
                using (handle)
                    handle.Set();
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not signal running instance: {ex.Message}");
        }
    }
}
