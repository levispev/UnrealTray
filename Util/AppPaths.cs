namespace UnrealTray.Util;

internal static class AppPaths
{
    /// <summary>Settable so tests can keep out of the real one.</summary>
    public static string DataDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "UnrealTray");

    public static string ConfigFile => Path.Combine(DataDir, "config.json");

    /// <summary>Full, canonical form of a path for comparisons; the input unchanged if it isn't a valid path.</summary>
    public static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }
}
