using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using UnrealTray.Config;
using UnrealTray.Util;

namespace UnrealTray.Unreal;

/// <summary>
/// Updates a project's git repository. Only ever fast-forwards: if that isn't possible, or would
/// overwrite local changes, nothing is touched and the result says why.
/// </summary>
internal static class GitRepository
{
    private static readonly string[] CodeExtensions = { ".h", ".hpp", ".inl", ".c", ".cpp", ".cs" };

    // How long to wait for the rest of git's output once it has exited.
    private const int OutputGraceMs = 2000;

    // Files to name in one git command, because a command line has a maximum length.
    private const int BatchSize = 50;

    // Repositories being updated right now. Only used from the UI thread.
    private static readonly Dictionary<string, Operation> Pulling = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Operation
    {
        public CancellationTokenSource Cancel { get; } = new();
        public bool Cancellable { get; private set; } = true;

        /// <summary>From here on the update can't be cancelled. False if it already has been.</summary>
        public bool TryFinishCancellable()
        {
            Cancellable = false;
            return !Cancel.IsCancellationRequested;
        }
    }

    /// <summary>The repository folder containing the project, which may be a parent folder, or null.</summary>
    public static string? FindRoot(ProjectEntry project)
    {
        for (var dir = project.ProjectDir; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            // A file rather than a folder in worktrees and submodules.
            var git = Path.Combine(dir, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return dir;
        }
        return null;
    }

    /// <summary>
    /// Whether the repository has a remote to pull from. Reads git's config file rather than running
    /// git, because this is checked every time the menu opens.
    /// </summary>
    public static bool HasRemote(string root)
    {
        try
        {
            var gitDir = GitDir(root);
            // A worktree's folder points to the main repository's, which has the config.
            var common = Path.Combine(gitDir, "commondir");
            if (File.Exists(common))
                gitDir = Path.Combine(gitDir, File.ReadAllText(common).Trim());
            return File.ReadLines(Path.Combine(gitDir, "config"))
                .Any(line => line.TrimStart().StartsWith("[remote \"", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The branch that's checked out, or null if there isn't one. Read from git's files, like <see cref="HasRemote"/>.</summary>
    public static string? CurrentBranch(string root)
    {
        const string prefix = "ref: refs/heads/";
        try
        {
            var head = File.ReadAllText(Path.Combine(GitDir(root), "HEAD")).Trim();
            // Repositories in git's reftable format keep the branch elsewhere and have this placeholder.
            return head.StartsWith(prefix, StringComparison.Ordinal) && head != prefix + ".invalid" ? head[prefix.Length..] : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The .git folder. In worktrees and submodules, .git is a file that says where it is.</summary>
    private static string GitDir(string root)
    {
        var git = Path.Combine(root, ".git");
        if (!File.Exists(git))
            return git;
        var target = Path.GetFullPath(Path.Combine(root, File.ReadAllText(git).Replace("gitdir:", "").Trim()));
        // Opening a menu shouldn't connect to whatever server a downloaded project names.
        if (target.StartsWith(@"\\") && !root.StartsWith(@"\\"))
            throw new IOException($"{git} points to a network folder.");
        return target;
    }

    public static bool IsPulling(string root) => Pulling.ContainsKey(root);

    /// <summary>Whether an update is still downloading. Once it starts changing files, it has to finish.</summary>
    public static bool CanCancel(string root) =>
        Pulling.TryGetValue(root, out var pull) && pull is { Cancellable: true, Cancel.IsCancellationRequested: false };

    public static void Cancel(string root)
    {
        if (CanCancel(root))
            Pulling[root].Cancel.Cancel();
    }

    /// <summary>Fetches the current branch and fast-forwards to it. Null if it was cancelled. Call from the UI thread.</summary>
    public static async Task<ToolResult?> PullAsync(ProjectEntry project, string root)
    {
        var operation = new Operation();
        if (!Pulling.TryAdd(root, operation))
            return new ToolResult(false, "This repository is already being updated.");

        // With the ID, since two clones of a project have the same name and can be pulled at once.
        var logPath = Path.Combine(AppPaths.DataDir, "logs", $"GitPull-{project.ProjectName}-{project.Id}.log");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            await using var log = new StreamWriter(logPath, append: false);
            var result = await PullAsync(project, new Runner(root, log), operation.Cancel);
            Log.Info($"Git pull for {project.EffectiveName} in {root}: {result.Message}");
            return result with { LogPath = logPath };
        }
        catch (OperationCanceledException)
        {
            Log.Info($"Git pull for {project.EffectiveName} cancelled");
            return null;
        }
        catch (Win32Exception ex)
        {
            Log.Error("Could not start git", ex);
            return new ToolResult(false, "Git couldn't be started. Check that it's installed and on your PATH.");
        }
        catch (Exception ex)
        {
            Log.Error($"Git pull failed for {project.EffectiveName}", ex);
            return new ToolResult(false, ex.Message, File.Exists(logPath) ? logPath : null);
        }
        finally
        {
            Pulling.Remove(root);
        }
    }

    private static async Task<ToolResult> PullAsync(ProjectEntry project, Runner git, CancellationTokenSource cancel)
    {
        const string editorOpen = "The Unreal Editor must be closed, because it locks files that may need updating.";
        if (EditorProcesses.IsAnyOpenIn(git.Root))
            return new ToolResult(false, editorOpen);

        var branch = await git.Run("symbolic-ref", "--quiet", "--short", "HEAD");
        if (!branch.Ok)
            return new ToolResult(false, "No branch is checked out.");
        var name = branch.Output.Trim();
        if (!(await git.Run("rev-parse", "--verify", "--quiet", "@{upstream}")).Ok)
            return new ToolResult(false, $"The branch {name} isn't linked to a remote branch.");

        // Naming the branch makes this fail if it was deleted on the remote. A plain fetch would
        // succeed, and the last known state of the branch would look up to date.
        var remote = (await git.Run("config", $"branch.{name}.remote")).Output.Trim();
        var remoteBranch = (await git.Run("config", $"branch.{name}.merge")).Output.Trim();
        if (!(await git.Run(cancel.Token, "fetch", "--quiet", remote, remoteBranch)).Ok)
            return new ToolResult(false, $"Couldn't fetch {name} from the remote. Click to open the log.");

        var counts = await git.Run("rev-list", "--left-right", "--count", "HEAD...@{upstream}");
        var parts = counts.Output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (!counts.Ok || parts.Length != 2)
            return new ToolResult(false, "Couldn't compare with the remote branch. Click to open the log.");
        var (ahead, behind) = (int.Parse(parts[0]), int.Parse(parts[1]));

        if (behind == 0)
            return new ToolResult(true, ahead == 0
                ? $"{name} is already up to date."
                : $"{name} is already up to date, with {Count(ahead, "commit")} not pushed yet.");
        if (ahead > 0)
            return new ToolResult(false,
                $"{name} has {Count(ahead, "local commit")} and the remote has {Count(behind, "new one")}. Merge or rebase in your git client.");

        // Read before updating, because HEAD moves.
        var changes = ParseChanges((await git.Run("diff", "--raw", "--no-abbrev", "--no-renames", "-z", "HEAD", "@{upstream}")).Output);
        var incomingFiles = changes.Where(change => !change.IsSubmodule).ToList();
        var incoming = incomingFiles.Select(change => change.Path).ToList();

        // Otherwise LFS downloads files one by one during the update, and a missing one stops it halfway.
        if (await UsesLfs(git) && !await FetchLfs(git, cancel.Token, remote, incoming))
            return new ToolResult(false, "Couldn't download the LFS files, so nothing was changed. Click to open the log.");

        // The editor may have been opened during a long fetch.
        if (EditorProcesses.IsAnyOpenIn(git.Root))
            return new ToolResult(false, editorOpen);
        // Git doesn't check this first: it would update the other files and leave the project half done.
        if (await Task.Run(() => FileLocks.FirstLocked(incoming.Select(path => Path.Combine(git.Root, path)))) is { } locked)
            return new ToolResult(false, $"{Path.GetFileName(locked)} is in use by another program. Close it and try again.");

        // Also before updating: if git fails partway, its own changes would look like the user's.
        var blocking = await FindLocalChanges(git, incoming);
        var absent = incoming.Where(path => !File.Exists(Path.Combine(git.Root, path))).ToHashSet();

        // Stopping git while it's writing files is what would leave them half updated.
        if (!Pulling[git.Root].TryFinishCancellable())
            throw new OperationCanceledException();

        // Autostash off, whatever the user's config says: reapplying a stash can leave conflicts behind.
        // Without --no-overwrite-ignore, git silently replaces ignored files that the update adds.
        var merge = await git.Run("-c", "merge.autoStash=false", "merge", "--ff-only", "--no-overwrite-ignore", "--quiet", "@{upstream}");
        if (!merge.Ok)
        {
            var restored = await PutBack(git, incomingFiles, blocking, absent);
            if (restored is null && blocking.Count > 0)
                return new ToolResult(false,
                    $"Your local changes to {Path.GetFileName(blocking[0])}{(blocking.Count > 1 ? $" and {Count(blocking.Count - 1, "other file")}" : "")} " +
                    "would be overwritten. Commit or stash them first.");
            return new ToolResult(false, restored switch
            {
                null => "Git couldn't update the files, so nothing was changed. Click to open the log.",
                true => "Git couldn't update all the files, so they were put back as they were. Click to open the log.",
                false => "Git couldn't finish the update, and some files may have changed. Click to open the log.",
            });
        }

        var message = $"{Count(behind, "new commit")}, {Count(changes.Count, "file")} changed.";
        if (incoming.Any(path => IsProjectCode(project, git.Root, path)))
            message += " C++ code changed.";
        if (changes.Any(change => change.IsSubmodule))
            message += " Submodules changed too, and need updating separately.";
        return new ToolResult(true, message);
    }

    /// <summary>Whether the update has files kept in LFS, and LFS is set up to download them on checkout.</summary>
    private static async Task<bool> UsesLfs(Runner git)
    {
        var smudge = await git.Run("config", "filter.lfs.smudge");
        return smudge.Ok && !smudge.Output.Contains("--skip") &&
               Environment.GetEnvironmentVariable("GIT_LFS_SKIP_SMUDGE") is null or "" or "0" &&
               (await git.Run("grep", "--quiet", "filter=lfs", "@{upstream}", "--", ":(glob)**/.gitattributes")).Ok;
    }

    /// <summary>Downloads the update's LFS files. True if every one that will be written is there.</summary>
    private static async Task<bool> FetchLfs(Runner git, CancellationToken cancel, string remote, List<string> incoming)
    {
        if ((await git.Run(cancel, "lfs", "fetch", remote, "@{upstream}")).Ok)
            return true;

        // It also fails over files this update doesn't touch, so look for the ones it does.
        const string mediaDir = "LocalMediaDir=";
        var store = (await git.Run("lfs", "env")).Output.Split('\n').FirstOrDefault(line => line.StartsWith(mediaDir))?[mediaDir.Length..].Trim();
        var files = await git.Run("lfs", "ls-files", "--long", "@{upstream}"); // "<64-digit id> - <path>"
        if (store is null || !files.Ok)
            return false;
        var needed = incoming.ToHashSet();
        return files.Output.Split('\n').Where(line => line.Length > 67 && needed.Contains(line[67..].TrimEnd('\r')))
            .All(line => File.Exists(Path.Combine(store, line[..2], line[2..4], line[..64])));
    }

    /// <summary>Incoming files that are modified locally, or that exist without being tracked.</summary>
    private static async Task<List<string>> FindLocalChanges(Runner git, List<string> incoming)
    {
        var modified = SplitPaths((await git.Run("diff", "--name-only", "--no-renames", "-z", "HEAD")).Output).ToHashSet();
        // Ignoring case, so a file whose name only changes case doesn't look like an untracked one.
        var tracked = SplitPaths((await git.Run("ls-tree", "-r", "--name-only", "-z", "HEAD")).Output).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return incoming.Where(path => modified.Contains(path) ||
                                      (!tracked.Contains(path) && File.Exists(Path.Combine(git.Root, path)))).ToList();
    }

    /// <summary>
    /// Undoes an update that git gave up on partway, which it doesn't do itself. Only touches files that
    /// are missing or hold exactly what the update has for them, in case one was edited in the meantime.
    /// Null if there was nothing to undo, otherwise whether everything is back as it was.
    /// </summary>
    /// <param name="blocking">Files with local changes from before the update.</param>
    /// <param name="absent">Files that didn't exist before the update.</param>
    private static async Task<bool?> PutBack(Runner git, List<Change> incoming, List<string> blocking, HashSet<string> absent)
    {
        // The branch did move, so the files belong to it now.
        if ((await git.Run("merge-base", "--is-ancestor", "@{upstream}", "HEAD")).Ok)
            return false;

        var added = absent.Where(path => File.Exists(Path.Combine(git.Root, path))).ToList();
        var changed = await ChangedFiles();
        if (added.Count == 0 && changed.Count == 0)
            return null;

        var fromUpdate = await FindFromUpdate(git, incoming, added.Concat(changed));
        try
        {
            foreach (var path in added.Where(fromUpdate.Contains))
            {
                var file = Path.Combine(git.Root, path);
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
                for (var dir = Path.GetDirectoryName(file)!; dir.Length > git.Root.Length && !Directory.EnumerateFileSystemEntries(dir).Any(); dir = Path.GetDirectoryName(dir)!)
                    Directory.Delete(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Could not undo part of an update in {git.Root}: {ex.Message}");
        }

        foreach (var batch in changed.Where(path => fromUpdate.Contains(path) || !File.Exists(Path.Combine(git.Root, path))).Chunk(BatchSize))
            await git.Run(["--literal-pathspecs", "checkout", "--quiet", "HEAD", "--", .. batch]);
        return !added.Any(path => File.Exists(Path.Combine(git.Root, path))) && (await ChangedFiles()).Count == 0;

        async Task<List<string>> ChangedFiles() =>
            SplitPaths((await git.Run("diff", "--name-only", "--no-renames", "-z", "HEAD")).Output)
                .Intersect(incoming.Select(change => change.Path)).Except(blocking).ToList();
    }

    /// <summary>The files whose content is exactly what the update has for them.</summary>
    private static async Task<HashSet<string>> FindFromUpdate(Runner git, List<Change> incoming, IEnumerable<string> paths)
    {
        // Ignoring case, because a rename that only changes case is one file on disk but two changes.
        var hashes = incoming.ToLookup(change => change.Path, change => change.NewHash, StringComparer.OrdinalIgnoreCase);
        var result = new HashSet<string>();
        foreach (var batch in paths.Where(path => File.Exists(Path.Combine(git.Root, path))).Chunk(BatchSize))
        {
            var found = (await git.Run(["hash-object", "--", .. batch])).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            result.UnionWith(batch.Zip(found).Where(file => hashes[file.First].Contains(file.Second.Trim())).Select(file => file.First));
        }
        return result;
    }

    private sealed record Change(string Path, bool IsSubmodule, string NewHash);

    /// <summary>Reads "git diff --raw -z": ":oldmode newmode oldhash newhash status", then the path.</summary>
    private static List<Change> ParseChanges(string output) =>
        SplitPaths(output).Chunk(2).Where(pair => pair.Length == 2).Select(pair =>
        {
            var fields = pair[0].TrimStart(':').Split(' ');
            return new Change(pair[1], fields[0] == "160000" || fields[1] == "160000", fields[3]);
        }).ToList();

    /// <summary>C++ and build scripts in the project's Source or Plugins folders.</summary>
    private static bool IsProjectCode(ProjectEntry project, string root, string path)
    {
        if (!CodeExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return false;
        var inProject = Path.GetRelativePath(project.ProjectDir, Path.Combine(root, path));
        return inProject.StartsWith(@"Source\", StringComparison.OrdinalIgnoreCase) ||
               inProject.StartsWith(@"Plugins\", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> SplitPaths(string output) =>
        output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    /// <summary>Runs git commands hidden in one repository, logging each command and its messages.</summary>
    private sealed class Runner(string root, StreamWriter log)
    {
        public string Root => root;

        public Task<(bool Ok, string Output)> Run(params string[] args) => Run(CancellationToken.None, args);

        /// <summary>Throws OperationCanceledException, after ending git, if it's cancelled.</summary>
        public async Task<(bool Ok, string Output)> Run(CancellationToken cancel, params string[] args)
        {
            var psi = new ProcessStartInfo("git", args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = root,
            };
            // There's no console to type into, so a text prompt would hang forever. Make git and ssh
            // fail instead; sign-in windows, like Git Credential Manager's, still work.
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["SSH_ASKPASS_REQUIRE"] = "force";

            await log.WriteLineAsync($"> git {string.Join(' ', args)}");
            using var process = Process.Start(psi)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync(cancel);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or AggregateException)
                {
                    Log.Warn($"Could not end git: {ex.Message}");
                }
                await log.WriteLineAsync("> cancelled");
                throw;
            }

            // Something a hook leaves running can hold these open long after git is done.
            await Task.WhenAny(Task.WhenAll(output, errors), Task.Delay(OutputGraceMs, CancellationToken.None));
            await log.WriteAsync(errors.IsCompletedSuccessfully ? errors.Result : "");
            await log.WriteLineAsync($"> exit code {process.ExitCode}");
            return (process.ExitCode == 0, output.IsCompletedSuccessfully ? output.Result : "");
        }
    }
}
