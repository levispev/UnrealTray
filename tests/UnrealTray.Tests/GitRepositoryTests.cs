using System.Diagnostics;
using System.Runtime.CompilerServices;
using UnrealTray.Config;
using UnrealTray.Unreal;

namespace UnrealTray.Tests;

/// <summary>Pulls into a real clone of a local remote, with changes pushed from a second clone.</summary>
public class GitRepositoryTests : TestFolder
{
    private readonly string _mine, _theirs;

    // Ignore the machine's git config, so results don't depend on it.
    [ModuleInitializer]
    internal static void IsolateGit()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", "NUL");
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
        foreach (var role in new[] { "AUTHOR", "COMMITTER" })
        {
            Environment.SetEnvironmentVariable($"GIT_{role}_NAME", "Test");
            Environment.SetEnvironmentVariable($"GIT_{role}_EMAIL", "test@example.invalid");
        }
    }

    public GitRepositoryTests()
    {
        _mine = Path.Combine(Folder, "mine");
        _theirs = Path.Combine(Folder, "theirs");
        Git(Folder, "init --quiet --bare --initial-branch=main remote.git");
        Git(Folder, "clone --quiet remote.git theirs");
        Write(_theirs, "Game.uproject", "{}");
        Write(_theirs, "Config/A.ini", "original");
        Write(_theirs, "Content/B.uasset", "original");
        Write(_theirs, ".gitignore", "ignored.txt");
        Push();
        Git(Folder, "clone --quiet remote.git mine");
    }

    private ProjectEntry Project => ProjectEntry.FromPath(Path.Combine(_mine, "Game.uproject"));

    private async Task<ToolResult> Pull()
    {
        var result = await GitRepository.PullAsync(Project, _mine);
        Assert.NotNull(result);
        return result;
    }

    private static string Git(string folder, string args)
    {
        using var process = Process.Start(new ProcessStartInfo("git", args)
        {
            WorkingDirectory = folder,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {args} failed");
        return output;
    }

    private void Push()
    {
        Git(_theirs, "add --all --force");
        Git(_theirs, "commit --quiet --message change");
        Git(_theirs, "push --quiet --set-upstream origin main");
    }

    private string Mine(string file) => File.ReadAllText(Path.Combine(_mine, file));

    private string State() => Git(_mine, "rev-parse HEAD") + Git(_mine, "status --porcelain") + Git(_mine, "stash list");

    /// <summary>Checks that a pull fails, says why, and changes nothing.</summary>
    private async Task AssertRefused(string expectedMessage)
    {
        var before = State();
        var result = await Pull();
        Assert.False(result.Success);
        Assert.Contains(expectedMessage, result.Message);
        Assert.Equal(before, State());
    }

    [Fact]
    public async Task UpToDate()
    {
        var result = await Pull();
        Assert.True(result.Success);
        Assert.Contains("already up to date", result.Message);
    }

    [Fact]
    public async Task UpdatesAndKeepsUnrelatedEdits()
    {
        Write(_theirs, "Content/B.uasset", "theirs");
        Write(_theirs, "Content/Größe 地図.uasset", "new");
        Push();
        Write(_mine, "Config/A.ini", "mine");

        var result = await Pull();

        Assert.True(result.Success, result.Message);
        Assert.Equal("1 new commit, 2 files changed.", result.Message);
        Assert.Equal("theirs", Mine("Content/B.uasset"));
        Assert.Equal("new", Mine("Content/Größe 地図.uasset"));
        Assert.Equal("mine", Mine("Config/A.ini"));
    }

    [Theory]
    [InlineData("Source/Game/Game.cpp", true)]
    [InlineData("Plugins/P/Source/P.Build.cs", true)]
    [InlineData("Tools/Tool.cs", false)]
    [InlineData("Source/notes.txt", false)]
    public async Task MentionsCodeChanges(string file, bool expected)
    {
        Write(_theirs, file, "x");
        Push();
        var result = await Pull();
        Assert.True(result.Success, result.Message);
        Assert.Equal(expected, result.Message.Contains("C++ code changed"));
    }

    [Theory]
    [InlineData("Config/A.ini")] // Tracked and edited.
    [InlineData("New.ini")] // Untracked.
    [InlineData("ignored.txt")] // Git would replace ignored files without asking.
    public async Task RefusesToOverwriteLocalChanges(string file)
    {
        Write(_theirs, file, "theirs");
        Write(_theirs, "Content/B.uasset", "theirs");
        Push();
        Write(_mine, file, "mine");
        Git(_mine, "config merge.autoStash true");

        await AssertRefused(Path.GetFileName(file));

        Assert.Equal("mine", Mine(file));
        Assert.Equal("original", Mine("Content/B.uasset"));
    }

    [Fact]
    public async Task RefusesWhenBothSidesHaveCommits()
    {
        Write(_theirs, "Config/A.ini", "theirs");
        Push();
        Git(_mine, "commit --quiet --allow-empty --message mine");
        Git(_mine, "config pull.rebase true");
        await AssertRefused("Merge or rebase");
    }

    [Fact]
    public async Task RefusesWhenAFileIsInUse()
    {
        Write(_theirs, "Config/A.ini", "theirs");
        Write(_theirs, "Content/B.uasset", "theirs");
        Push();

        using (File.OpenRead(Path.Combine(_mine, "Content/B.uasset")))
            await AssertRefused("B.uasset is in use");

        Assert.Equal("original", Mine("Config/A.ini"));
        Assert.True((await Pull()).Success);
    }

    [Fact]
    public async Task PutsFilesBackWhenGitFailsPartway()
    {
        // Git updates A.ini, then the filter fails on B.uasset, as LFS does when it can't get a file.
        Write(_theirs, "Config/A.ini", "theirs");
        Write(_theirs, "Config/Added/New.ini", "theirs");
        Write(_theirs, "Content/B.uasset", "theirs");
        Write(_theirs, "Content/C.umap", "theirs");
        Push();
        Write(_mine, ".git/info/attributes", "*.uasset filter=broken");
        Git(_mine, "config filter.broken.smudge \"sed /theirs/Q1\"");
        Git(_mine, "config filter.broken.clean cat");
        Git(_mine, "config filter.broken.required true");
        Write(_mine, "Mine.txt", "mine");

        await AssertRefused("put back as they were");

        Assert.Equal("original", Mine("Config/A.ini"));
        Assert.Equal("original", Mine("Content/B.uasset"));
        Assert.False(Directory.Exists(Path.Combine(_mine, "Config/Added")));
        Assert.Equal("mine", Mine("Mine.txt"));

        Git(_mine, "config filter.broken.smudge cat");
        Assert.True((await Pull()).Success);
    }

    [Fact]
    public async Task ChangesNothingWhenAnLfsFileIsMissing()
    {
        Git(_theirs, "lfs install --local");
        Write(_theirs, ".gitattributes", "*.uasset filter=lfs diff=lfs merge=lfs -text");
        Write(_theirs, "Config/A.ini", "theirs");
        Write(_theirs, "Content/B.uasset", "theirs");
        Push();
        Directory.Delete(Path.Combine(Folder, "remote.git", "lfs"), recursive: true);
        Git(_mine, "lfs install --local");

        await AssertRefused("LFS");

        Assert.Equal("original", Mine("Config/A.ini"));
        Assert.Equal("original", Mine("Content/B.uasset"));
    }

    [Fact]
    public async Task PullsLfsFilesEvenIfAnotherOneIsMissing()
    {
        Git(_theirs, "lfs install --local");
        Git(_mine, "lfs install --local --skip-smudge");
        Write(_theirs, ".gitattributes", "*.uasset filter=lfs diff=lfs merge=lfs -text");
        Write(_theirs, "Content/Lost.uasset", "lost");
        Push();
        Assert.True((await Pull()).Success);
        Directory.Delete(Path.Combine(Folder, "remote.git", "lfs"), recursive: true);
        Git(_mine, "lfs install --local --force");

        Write(_theirs, "Content/New.uasset", "theirs");
        Push();
        var result = await Pull();

        Assert.True(result.Success, result.Message);
        Assert.Equal("theirs", Mine("Content/New.uasset"));
    }

    [Fact]
    public async Task PutsFilesBackAroundOnesDeletedLocally()
    {
        // Git doesn't count a deleted file as a local change, so it goes ahead and writes it again.
        Write(_theirs, "Config/A.ini", "theirs");
        Write(_theirs, "Config/Added.ini", "theirs");
        Write(_theirs, "Content/B.uasset", "theirs");
        Push();
        File.Delete(Path.Combine(_mine, "Config/A.ini"));
        Write(_mine, ".git/info/attributes", "*.uasset filter=broken");
        Git(_mine, "config filter.broken.smudge \"sed /theirs/Q1\"");
        Git(_mine, "config filter.broken.clean cat");
        Git(_mine, "config filter.broken.required true");

        await AssertRefused("put back as they were");

        Assert.False(File.Exists(Path.Combine(_mine, "Config/A.ini")));
        Assert.Equal("original", Mine("Content/B.uasset"));
    }

    [Fact]
    public async Task PutsFilesBackWhenAPathIsTooLong()
    {
        Git(_theirs, "config core.longpaths true");
        Git(_mine, "config core.longpaths false");
        Write(_theirs, "Config/A.ini", "theirs");
        Write(_theirs, $"Content/{new string('x', 120)}/{new string('y', 120)}/New.uasset", "theirs");
        Push();
        await AssertRefused("put back as they were");
        Assert.Equal("original", Mine("Config/A.ini"));
    }

    [Fact]
    public async Task KeepsAFileEditedDuringTheUpdate()
    {
        // The filter stands in for someone saving C.umap while git is still updating.
        Write(_theirs, "Content/B.uasset", "theirs");
        Write(_theirs, "Content/C.umap", "theirs");
        Push();
        Write(_mine, ".git/info/attributes", "*.uasset filter=broken");
        Git(_mine, "config filter.broken.smudge \"echo edited > Content/C.umap; exit 1\"");
        Git(_mine, "config filter.broken.clean cat");
        Git(_mine, "config filter.broken.required true");

        var result = await Pull();

        Assert.False(result.Success);
        Assert.Equal("edited", Mine("Content/C.umap").Trim());
    }

    [Fact]
    public async Task DoesNotWaitForWhatAHookLeavesRunning()
    {
        Write(_theirs, "Config/A.ini", "theirs");
        Push();
        Write(_mine, ".git/hooks/post-merge", "#!/bin/sh\nsleep 12 &\n");

        var pull = Pull();

        Assert.Same(pull, await Task.WhenAny(pull, Task.Delay(9000, TestContext.Current.CancellationToken)));
        Assert.True((await pull).Success);
        await Task.Delay(4000, TestContext.Current.CancellationToken); // The folder can't be deleted while it runs.
    }

    [Fact]
    public async Task CanBeCancelledWhileDownloading()
    {
        Write(_theirs, "Config/A.ini", "theirs");
        Push();
        Git(_mine, "config remote.origin.uploadpack \"sleep 30; git-upload-pack\"");
        Assert.False(GitRepository.CanCancel(_mine));
        var before = State();

        var pull = GitRepository.PullAsync(Project, _mine);
        await Task.Delay(2000, TestContext.Current.CancellationToken);
        Assert.True(GitRepository.CanCancel(_mine));
        GitRepository.Cancel(_mine);

        Assert.Same(pull, await Task.WhenAny(pull, Task.Delay(5000, TestContext.Current.CancellationToken)));
        Assert.Null(await pull);
        Assert.False(GitRepository.IsPulling(_mine));
        Assert.Equal(before, State());
    }

    [Fact]
    public void IgnoresGitFilesPointingToAServer()
    {
        Write(Folder, "bait/.git", @"gitdir: \\server.invalid\share\.git");
        Assert.False(GitRepository.HasRemote(Path.Combine(Folder, "bait")));
        Assert.Null(GitRepository.CurrentBranch(Path.Combine(Folder, "bait")));
    }

    [Fact]
    public async Task MentionsSubmodules()
    {
        Git(_theirs, "-c protocol.file.allow=always submodule --quiet add ../remote.git Plugins/P");
        Push();
        var result = await Pull();
        Assert.True(result.Success, result.Message);
        Assert.Contains("Submodules changed", result.Message);
    }

    [Fact]
    public async Task NoticesWhenTheRemoteBranchIsGone()
    {
        Git(_mine, "checkout --quiet -b feature");
        Git(_mine, "push --quiet --set-upstream origin feature");
        Assert.True((await Pull()).Success);
        Git(Folder, "--git-dir=remote.git branch -D feature");
        await AssertRefused("Couldn't fetch");
    }

    [Fact]
    public async Task RefusesWithoutARemoteBranch()
    {
        Git(_mine, "checkout --quiet -b local");
        await AssertRefused("isn't linked to a remote branch");
        Git(_mine, "checkout --quiet --detach");
        await AssertRefused("No branch");
    }

    [Fact]
    public async Task RefusesASecondPullAtTheSameTime()
    {
        var first = Pull();
        Assert.True(GitRepository.IsPulling(_mine));
        Assert.Contains("already being updated", (await Pull()).Message);
        Assert.True((await first).Success);
        Assert.False(GitRepository.IsPulling(_mine));
    }

    [Fact]
    public void ReadsCurrentBranch()
    {
        Assert.Equal("main", GitRepository.CurrentBranch(_mine));

        Git(_mine, "worktree add --quiet -b feature/new-map ../worktree");
        Assert.Equal("feature/new-map", GitRepository.CurrentBranch(Path.Combine(Folder, "worktree")));
        Assert.Equal("main", GitRepository.CurrentBranch(_mine));

        Git(_mine, "checkout --quiet --detach");
        Assert.Null(GitRepository.CurrentBranch(_mine));
        Assert.Null(GitRepository.CurrentBranch(Folder));
    }

    [Fact]
    public void FindsRepositoryAndRemote()
    {
        Write(_mine, "Games/Sub/Sub.uproject", "{}");
        Assert.Equal(_mine, GitRepository.FindRoot(ProjectEntry.FromPath(Path.Combine(_mine, "Games/Sub/Sub.uproject"))));
        Assert.True(GitRepository.HasRemote(_mine));

        Git(_mine, "worktree add --quiet ../worktree");
        Assert.True(GitRepository.HasRemote(Path.Combine(Folder, "worktree")));

        Git(_mine, "remote remove origin");
        Assert.False(GitRepository.HasRemote(_mine));
        Assert.False(GitRepository.HasRemote(Path.Combine(Folder, "worktree")));
    }
}
