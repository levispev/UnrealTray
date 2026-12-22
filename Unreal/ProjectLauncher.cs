using System.Diagnostics;
using UnrealTray.Config;
using UnrealTray.Util;

namespace UnrealTray.Unreal;

internal sealed record LaunchResult(bool Success, string Message);

internal static class ProjectLauncher
{
    /// <summary>
    /// Starts the editor for a project. If the engine can't be resolved, falls back to
    /// shell-opening the .uproject so UnrealVersionSelector gets a chance.
    /// </summary>
    public static LaunchResult Launch(ProjectEntry project, string? additionalArgs = null)
    {
        var uproject = project.Path;
        if (!File.Exists(uproject))
            return new LaunchResult(false, $"Project file not found:\n{uproject}");

        var args = CombineArgs(project.ExtraArgs, additionalArgs);
        var resolution = EngineResolver.Resolve(uproject);

        if (resolution.Success)
        {
            try
            {
                var psi = new ProcessStartInfo(resolution.EditorPath!)
                {
                    Arguments = $"\"{uproject}\" {args}".TrimEnd(),
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(resolution.EditorPath!)!,
                };
                Log.Info($"Launching {project.EffectiveName}: \"{psi.FileName}\" {psi.Arguments}");
                using var _ = Process.Start(psi);

                var version = resolution.EngineVersion ?? resolution.EngineAssociation;
                return new LaunchResult(true, string.IsNullOrEmpty(version)
                    ? Path.GetFileName(resolution.EditorPath!)
                    : $"Unreal Engine {version}");
            }
            catch (Exception ex)
            {
                Log.Error($"Failed to start editor for {project.EffectiveName}", ex);
                return new LaunchResult(false, $"Could not start {Path.GetFileName(resolution.EditorPath!)}:\n{ex.Message}");
            }
        }

        Log.Warn($"Engine resolution failed for {project.EffectiveName} ({resolution.Source}): {resolution.Error}. " +
                 "Falling back to shell-opening the .uproject.");
        if (!string.IsNullOrWhiteSpace(args))
            Log.Warn($"Extra args \"{args}\" are dropped in the UnrealVersionSelector fallback.");

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(uproject) { UseShellExecute = true });
            return new LaunchResult(true, "Engine not resolved, opening via UnrealVersionSelector");
        }
        catch (Exception ex)
        {
            Log.Error($"Shell-open fallback failed for {uproject}", ex);
            return new LaunchResult(false, $"{resolution.Error}\n\nOpening the .uproject directly also failed: {ex.Message}");
        }
    }

    private static string CombineArgs(string? extra, string? additional)
    {
        extra = extra?.Trim() ?? "";
        additional = additional?.Trim() ?? "";
        if (additional.Length == 0)
            return extra;

        // Don't pass e.g. "-log" twice if it's already in the per-project args.
        var existing = extra.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (existing.Contains(additional, StringComparer.OrdinalIgnoreCase))
            return extra;

        return $"{extra} {additional}".Trim();
    }
}
