using System.Diagnostics;
using UnrealTray.Config;
using UnrealTray.Util;

namespace UnrealTray.Unreal;

internal sealed record ToolResult(bool Success, string Message, string? LogPath = null);

/// <summary>C++ helpers: generating Visual Studio project files and finding the solution.</summary>
internal static class ProjectTools
{
    /// <summary>Blueprint-only projects have no Source folder and nothing to generate.</summary>
    public static bool HasCppSource(ProjectEntry project) =>
        Directory.Exists(Path.Combine(project.ProjectDir, "Source"));

    /// <summary>&lt;Name&gt;.sln, or .slnx (newer UE/VS), or any solution in the project folder.</summary>
    public static string? FindSolution(ProjectEntry project)
    {
        var dir = project.ProjectDir;
        if (!Directory.Exists(dir))
            return null;

        foreach (var ext in new[] { ".sln", ".slnx" })
        {
            var named = Path.Combine(dir, project.ProjectName + ext);
            if (File.Exists(named))
                return named;
        }
        try
        {
            return Directory.EnumerateFiles(dir, "*.sln").Concat(Directory.EnumerateFiles(dir, "*.slnx")).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Runs UnrealBuildTool's project-file generation (Build.bat -projectfiles) for the project's
    /// engine, hidden, with its output written to a log file. Completes when UBT exits.
    /// </summary>
    public static async Task<ToolResult> GenerateProjectFilesAsync(ProjectEntry project)
    {
        var resolution = EngineResolver.Resolve(project.Path);
        if (resolution.EngineRoot is null)
            return new ToolResult(false, resolution.Error ?? "Engine not found.");

        var buildBat = Path.Combine(resolution.EngineRoot, "Engine", "Build", "BatchFiles", "Build.bat");
        if (!File.Exists(buildBat))
            return new ToolResult(false, $"Build.bat not found at {buildBat}");

        // Installed (launcher) engines are detected by UBT itself; source builds also get engine projects.
        var installed = File.Exists(Path.Combine(resolution.EngineRoot, "Engine", "Build", "InstalledBuild.txt"));
        var args = $"-projectfiles -project=\"{project.Path}\" -game {(installed ? "" : "-engine ")}-progress";

        var logDir = Path.Combine(AppPaths.DataDir, "logs");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, $"GenerateProjectFiles-{project.ProjectName}.log");

        // cmd /c is needed to run a .bat without a shell window.
        var psi = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{buildBat}\" {args}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = project.ProjectDir,
        };

        Log.Info($"Generating project files for {project.EffectiveName}: \"{buildBat}\" {args}");
        try
        {
            using var process = new Process { StartInfo = psi };
            await using var log = new StreamWriter(logPath, append: false);
            await log.WriteLineAsync($"> \"{buildBat}\" {args}");
            var gate = new object();
            void Write(string? line)
            {
                if (line is null)
                    return;
                lock (gate)
                    log.WriteLine(line);
            }
            process.OutputDataReceived += (_, e) => Write(e.Data);
            process.ErrorDataReceived += (_, e) => Write(e.Data);

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync();

            lock (gate)
                log.WriteLine($"> exit code {process.ExitCode}");

            return process.ExitCode == 0
                ? new ToolResult(true, "Done", logPath)
                : new ToolResult(false, $"UnrealBuildTool exited with code {process.ExitCode}. Click to open the log.", logPath);
        }
        catch (Exception ex)
        {
            Log.Error($"Project file generation failed for {project.EffectiveName}", ex);
            return new ToolResult(false, ex.Message, File.Exists(logPath) ? logPath : null);
        }
    }
}
