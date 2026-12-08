using AiUsage.Services;
using AiUsage.Storage;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The read-only folder lookup of the headless <c>--status</c> call: it must find the folder
/// the widget writes into without creating or probing anything.</summary>
[Trait("Layer", "Logic")]
public sealed class StatusDirectoryTests : IDisposable
{
    private readonly DisposableTestDirectory _root = TestPaths.CreateDisposableDirectory("ai-usage-status-dir");

    public void Dispose() => _root.Dispose();

    private string Folder(string name)
    {
        var path = Path.Combine(_root.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void WriteStatus(string directory) => File.WriteAllText(StatusFileWriter.PathIn(directory), "{}");

    [Fact]
    public void NothingIsCreatedWhenNoDataFolderExists()
    {
        var appData = Folder("appdata");
        var temp = Folder("temp");

        var found = AppPaths.FindStatusDirectory(appData, temp, exeFolder: null, installed: true);

        Assert.Equal(Path.Combine(appData, "AI-Usage"), found);
        Assert.False(Directory.Exists(found));
    }

    [Fact]
    public void APointerTargetWithAStatusFileWins()
    {
        var appData = Folder("appdata");
        var pointed = Folder("moved");
        Directory.CreateDirectory(Path.Combine(appData, "AI-Usage"));
        File.WriteAllText(Path.Combine(appData, "AI-Usage", "location.txt"), pointed);
        WriteStatus(pointed);

        Assert.Equal(pointed, AppPaths.FindStatusDirectory(appData, Folder("temp"), exeFolder: null, installed: true));
    }

    [Fact]
    public void AnUnreachablePointerTargetFallsBackWithoutCreatingIt()
    {
        var appData = Folder("appdata");
        var missing = Path.Combine(_root.Path, "unplugged", "data");
        Directory.CreateDirectory(Path.Combine(appData, "AI-Usage"));
        File.WriteAllText(Path.Combine(appData, "AI-Usage", "location.txt"), missing);

        var found = AppPaths.FindStatusDirectory(appData, Folder("temp"), exeFolder: null, installed: true);

        Assert.Equal(Path.Combine(appData, "AI-Usage"), found);
        Assert.False(Directory.Exists(missing));
    }

    [Fact]
    public void APortableCopyReadsTheDataFolderBesideItOnlyWhenItHoldsAStatus()
    {
        var appData = Folder("appdata");
        Directory.CreateDirectory(Path.Combine(appData, "AI-Usage"));
        var exeFolder = Folder("portable");
        var beside = Folder(Path.Combine("portable", "data"));

        Assert.Equal(Path.Combine(appData, "AI-Usage"), AppPaths.FindStatusDirectory(appData, Folder("temp"), exeFolder, installed: false));

        WriteStatus(beside);
        Assert.Equal(beside, AppPaths.FindStatusDirectory(appData, Folder("temp"), exeFolder, installed: false));
        Assert.Equal(Path.Combine(appData, "AI-Usage"), AppPaths.FindStatusDirectory(appData, Folder("temp"), exeFolder, installed: true));
    }
}
