using System.Diagnostics;
using UnrealTray.Unreal;

namespace UnrealTray.Tests;

public class EditorProcessesTests : TestFolder
{
    private readonly List<Process> _started = [];

    private string Project => Path.Combine(Folder, "Foo.uproject");

    /// <summary>Runs a copy of cmd.exe that waits, under another name and with an editor's arguments.</summary>
    private int Start(string exe, string args = "")
    {
        var path = Path.Combine(Folder, exe);
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), path, overwrite: true);
        var process = Process.Start(new ProcessStartInfo(path, $"/c pause & rem \"{Project}\" {args}")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        })!;
        _started.Add(process);
        return process.Id;
    }

    [Fact]
    public void FindsEditorsButNotGamesOrCommandlets()
    {
        var editor = Start("UnrealEditor.exe");
        var debugGame = Start("UnrealEditor-Win64-DebugGame.exe");
        Start("UE4Editor.exe", "-game");
        Start("UE4Editor-Win64-DebugGame.exe", "-run=Cook");
        Start("UnrealEditor-Cmd.exe");

        var found = EditorProcesses.FindAllFor(EditorProcesses.Snapshot(), Project);

        Assert.Equal(new[] { editor, debugGame }.Order(), found.Select(p => p.Pid).Order());
        Assert.All(found, p => Assert.Equal(EditorState.Starting, p.State));
    }

    [Fact]
    public void FindsProjectsInsideAFolder()
    {
        Start("UnrealEditor.exe");

        Assert.True(EditorProcesses.IsAnyOpenIn(Folder));
        Assert.True(EditorProcesses.IsAnyOpenIn(Path.GetDirectoryName(Folder)!));
        Assert.False(EditorProcesses.IsAnyOpenIn(Folder[..^1]));
    }

    [Fact]
    public void PrefersTheEditorWithAWindow()
    {
        var loading = new EditorProcess(1, [Project], EditorState.Starting, IntPtr.Zero);
        var open = new EditorProcess(2, [Project], EditorState.Open, new IntPtr(123));
        var other = new EditorProcess(3, [@"C:\Other.uproject"], EditorState.Open, new IntPtr(456));

        Assert.Equal(open, EditorProcesses.FindFor([other, loading, open], Project));
        Assert.Equal(loading, EditorProcesses.FindFor([other, loading], Project.ToUpperInvariant()));
        Assert.Null(EditorProcesses.FindFor([other], Project));
    }

    public override void Dispose()
    {
        foreach (var process in _started)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            process.Dispose();
        }
        base.Dispose();
    }
}
