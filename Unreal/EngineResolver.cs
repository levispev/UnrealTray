using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace UnrealTray.Unreal;

internal sealed record EngineResolution(
    string? EngineAssociation,
    string? EngineRoot,
    string? EditorPath,
    string? EngineVersion,
    string Source,
    string? Error)
{
    public bool Success => EditorPath is not null;

    public static EngineResolution Fail(string? association, string source, string error) =>
        new(association, null, null, null, source, error);
}

/// <summary>
/// Works out which UnrealEditor.exe a .uproject should open with, the same way
/// UnrealVersionSelector does: launcher installs, registered source builds, or an
/// engine tree the project lives inside.
/// </summary>
internal static partial class EngineResolver
{
    private const string BuildsRegistryKey = @"Software\Epic Games\Unreal Engine\Builds";
    private const string LegacyLauncherRegistryKey = @"SOFTWARE\EpicGames\Unreal Engine";

    private static readonly JsonDocumentOptions LenientJson = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    [GeneratedRegex(@"^\d+\.\d+")]
    private static partial Regex VersionLike();

    public static EngineResolution Resolve(string uprojectPath)
    {
        if (!File.Exists(uprojectPath))
            return EngineResolution.Fail(null, "-", $"Project file not found: {uprojectPath}");

        string association;
        try
        {
            association = ReadEngineAssociation(uprojectPath);
        }
        catch (Exception ex)
        {
            return EngineResolution.Fail(null, "-", $"Could not read .uproject: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(association))
            return ResolveFromEnclosingEngineTree(uprojectPath);

        if (VersionLike().IsMatch(association))
            return ResolveLauncherInstall(association);

        // GUIDs are the usual case for source builds, but the Builds key can also
        // hold user-chosen names, so try a direct lookup for anything else too.
        return ResolveRegisteredBuild(association);
    }

    private static string ReadEngineAssociation(string uprojectPath)
    {
        using var stream = File.OpenRead(uprojectPath);
        using var doc = JsonDocument.Parse(stream, LenientJson);
        return doc.RootElement.TryGetProperty("EngineAssociation", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static EngineResolution ResolveLauncherInstall(string version)
    {
        const string source = "Epic Games Launcher";
        var appName = "UE_" + version;
        var datPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Epic\UnrealEngineLauncher\LauncherInstalled.dat");

        string? datError = null;
        if (File.Exists(datPath))
        {
            try
            {
                using var stream = File.OpenRead(datPath);
                using var doc = JsonDocument.Parse(stream, LenientJson);
                if (doc.RootElement.TryGetProperty("InstallationList", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.TryGetProperty("AppName", out var name) &&
                            string.Equals(name.GetString(), appName, StringComparison.OrdinalIgnoreCase) &&
                            item.TryGetProperty("InstallLocation", out var location) &&
                            location.GetString() is { Length: > 0 } root)
                        {
                            return FromEngineRoot(version, root, source);
                        }
                    }
                }
                datError = $"{appName} is not listed in {datPath}";
            }
            catch (Exception ex)
            {
                datError = $"Could not parse {datPath}: {ex.Message}";
            }
        }
        else
        {
            datError = $"Launcher install list not found at {datPath}";
        }

        // Older launcher installs (UE4 era) also registered themselves under HKLM.
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{LegacyLauncherRegistryKey}\{version}");
            if (key?.GetValue("InstalledDirectory") is string { Length: > 0 } legacyRoot)
                return FromEngineRoot(version, legacyRoot, source + " (registry)");
        }
        catch
        {
            // Ignore; we already have a better error message.
        }

        return EngineResolution.Fail(version, source, datError);
    }

    private static EngineResolution ResolveRegisteredBuild(string association)
    {
        const string source = "Registered engine build";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(BuildsRegistryKey);
            if (key is null)
                return EngineResolution.Fail(association, source, $@"No engine builds registered (HKCU\{BuildsRegistryKey} missing)");

            Guid.TryParse(association.Trim('{', '}'), out var wantedGuid);
            foreach (var valueName in key.GetValueNames())
            {
                bool match = string.Equals(valueName, association, StringComparison.OrdinalIgnoreCase) ||
                             (wantedGuid != Guid.Empty &&
                              Guid.TryParse(valueName.Trim('{', '}'), out var g) && g == wantedGuid);

                if (match && key.GetValue(valueName) is string { Length: > 0 } root)
                    return FromEngineRoot(association, root, source);
            }

            return EngineResolution.Fail(association, source, $@"Engine {association} is not registered under HKCU\{BuildsRegistryKey}");
        }
        catch (Exception ex)
        {
            return EngineResolution.Fail(association, source, $"Registry lookup failed: {ex.Message}");
        }
    }

    private static EngineResolution ResolveFromEnclosingEngineTree(string uprojectPath)
    {
        const string source = "Enclosing engine tree";
        var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(uprojectPath))!);
        for (; dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "Engine", "Binaries", "Win64")))
                return FromEngineRoot("", dir.FullName, source);
        }

        return EngineResolution.Fail("", source,
            "EngineAssociation is empty and no parent folder contains Engine\\Binaries\\Win64");
    }

    private static EngineResolution FromEngineRoot(string association, string engineRoot, string source)
    {
        var binaries = Path.Combine(engineRoot, "Engine", "Binaries", "Win64");
        var version = ReadBuildVersion(engineRoot);

        foreach (var exe in new[] { "UnrealEditor.exe", "UE4Editor.exe" })
        {
            var candidate = Path.Combine(binaries, exe);
            if (File.Exists(candidate))
                return new EngineResolution(association, engineRoot, candidate, version, source, null);
        }

        return new EngineResolution(association, engineRoot, null, version, source,
            $"No UnrealEditor.exe or UE4Editor.exe in {binaries}");
    }

    /// <summary>Reads Engine\Build\Build.version for a human-readable "5.4.2" style version.</summary>
    private static string? ReadBuildVersion(string engineRoot)
    {
        try
        {
            var path = Path.Combine(engineRoot, "Engine", "Build", "Build.version");
            if (!File.Exists(path))
                return null;

            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream, LenientJson);
            var root = doc.RootElement;
            int Get(string name) => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
            return $"{Get("MajorVersion")}.{Get("MinorVersion")}.{Get("PatchVersion")}";
        }
        catch
        {
            return null;
        }
    }
}
