using UnrealTray.Unreal;

namespace UnrealTray.Tests;

public class CommandLineTests
{
    private const string Editor = @"""C:\UE 5.8\Engine\Binaries\Win64\UnrealEditor.exe""";

    [Theory]
    [InlineData(@"""D:\My Games\Foo\Foo.uproject""", @"D:\My Games\Foo\Foo.uproject")]
    [InlineData(@"D:/Games/Foo/Foo.uproject -log", @"D:\Games\Foo\Foo.uproject")]
    [InlineData(@"-log -project=""D:\My Games\Foo.uproject""", @"D:\My Games\Foo.uproject")]
    [InlineData(@"""-project=D:\My Games\Foo.uproject""", @"D:\My Games\Foo.uproject")]
    [InlineData(@"D:\Games\Foo\FOO.UPROJECT", @"D:\Games\Foo\FOO.UPROJECT")]
    // The editor's own Restart passes a path relative to its Binaries folder.
    [InlineData(@"../../../../Games/Foo/Foo.uproject", @"C:\Games\Foo\Foo.uproject")]
    public void FindsProject(string args, string expected) =>
        Assert.Equal([expected], EditorProcesses.ProjectsOnCommandLine($"{Editor} {args}"));

    [Theory]
    [InlineData("")]
    [InlineData("-log")]
    [InlineData(@"D:\Games\Foo.uproject.bak")]
    public void FindsNoProject(string args) =>
        Assert.Empty(EditorProcesses.ProjectsOnCommandLine($"{Editor} {args}"));

    [Theory]
    [InlineData("", true)]
    [InlineData("-log -skipcompile", true)]
    [InlineData("-gamepad", true)]
    [InlineData(@"""-ExecCmds=py run.py -game""", true)]
    [InlineData("-game", false)]
    [InlineData("-GAME -windowed", false)]
    [InlineData("-server -log", false)]
    [InlineData("-run=Cook -targetplatform=Windows", false)]
    public void RecognizesEditorSessions(string args, bool expected) =>
        Assert.Equal(expected, EditorProcesses.IsEditorSession($@"{Editor} D:\Foo\Foo.uproject {args}"));

    [Theory]
    [InlineData("UnrealEditor.exe", true)]
    [InlineData("UE4Editor.exe", true)]
    [InlineData("unrealeditor.exe", true)]
    [InlineData("UnrealEditor-Win64-DebugGame.exe", true)]
    [InlineData("UE4Editor-Win64-DebugGame.exe", true)]
    [InlineData("UnrealEditor-Win64-Debug.exe", true)]
    [InlineData("UnrealEditor-Cmd.exe", false)]
    [InlineData("UnrealEditor-Win64-DebugGame-Cmd.exe", false)]
    [InlineData("UnrealEditorServices.exe", false)]
    [InlineData("MyUnrealEditor.exe", false)]
    public void RecognizesEditorExes(string exe, bool expected) =>
        Assert.Equal(expected, EditorProcesses.IsEditorExe(exe));
}
