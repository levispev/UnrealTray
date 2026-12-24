using System.Runtime.CompilerServices;
using UnrealTray.Util;

namespace UnrealTray.Tests;

/// <summary>A temporary folder that's deleted afterwards.</summary>
public abstract class TestFolder : IDisposable
{
    protected string Folder { get; } = Directory.CreateTempSubdirectory("UnrealTrayTests-").FullName;

    // Keeps the app's logs out of the real data folder.
    [ModuleInitializer]
    internal static void RedirectDataDir()
    {
        var folder = Directory.CreateTempSubdirectory("UnrealTrayTests-data-").FullName;
        AppPaths.DataDir = folder;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(folder, recursive: true);
    }

    protected static void Write(string folder, string file, string text)
    {
        var path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public virtual void Dispose()
    {
        // Git marks its object files read-only, which stops Directory.Delete.
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Folder, recursive: true);
        GC.SuppressFinalize(this);
    }
}
