using UnrealTray.Unreal;

namespace UnrealTray.Tests;

public class CodeEditorTests : TestFolder
{
    [Theory]
    [InlineData("Rider", "rider64.exe", "Rider")]
    [InlineData("Rider uproject", "rider64.exe", "Rider")]
    [InlineData("Rider 2026.1 uproject", "rider64.exe", "Rider")]
    [InlineData("VisualStudioCode", "Code.exe", "Visual Studio Code")]
    [InlineData("VisualStudio2022", "devenv.exe", "2022")]
    [InlineData("VisualStudio2026", "devenv.exe", "2026")]
    public void KnowsUnrealsEditors(string accessor, string exe, string name) =>
        Assert.Equal((exe, name), CodeEditor.AppFor(accessor));

    [Theory]
    [InlineData("VisualStudioSourceCodeAccessor")]
    [InlineData("10X Editor")]
    [InlineData("None")]
    [InlineData("")]
    public void LeavesOthersToWindows(string accessor) => Assert.Null(CodeEditor.AppFor(accessor));

    [Theory]
    [InlineData("Rider uproject", true)]
    [InlineData("Rider 2026.1 uproject", true)]
    [InlineData("Rider", false)]
    [InlineData("VisualStudio2022", false)]
    public void KnowsWhenRiderOpensTheProjectFile(string accessor, bool expected) =>
        Assert.Equal(expected, CodeEditor.OpensUproject(accessor));

    [Fact]
    public void ReadsUnrealsSetting()
    {
        Write(Folder, "Set.ini", "[/Script/Other]\r\nX=1\r\n\r\n[/Script/SourceCodeAccess.SourceCodeAccessSettings]\r\nPreferredAccessor=Rider uproject\r\n");
        Write(Folder, "Unset.ini", "[/Script/Other]\r\nX=1\r\n");

        Assert.Equal("Rider uproject", CodeEditor.ReadPreferredAccessor(Path.Combine(Folder, "Set.ini")));
        Assert.Null(CodeEditor.ReadPreferredAccessor(Path.Combine(Folder, "Unset.ini")));
        Assert.Null(CodeEditor.ReadPreferredAccessor(Path.Combine(Folder, "Missing.ini")));
    }
}
