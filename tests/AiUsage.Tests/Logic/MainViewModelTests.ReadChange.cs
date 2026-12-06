using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>A tile that reports a changed provider answer: one forced update check, and the tile's
/// install link reaches the main window.</summary>
public partial class MainViewModelTests
{
    [Fact]
    public async Task TheFirstChangedReadStartsExactlyOneForcedUpdateCheckAndTheTilesFollowItsResult()
    {
        var (vm, _, _) = Build(new AppSettings());
        var fetches = 0;
        var release = new UpdateCheck.Release("v9.0.0", "https://github.com/wbgcoding/AI-Usage/releases/tag/v9.0.0");
        vm.Update.FetchLatestRelease = _ => { fetches++; return Task.FromResult<UpdateCheck.Release?>(release); };
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300);
        ProviderSnapshot Read(bool changed) =>
            new("claude", [window], null, SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null, ReadChanged: changed);

        vm.OnSnapshotReady(Read(changed: false));
        Assert.Equal(0, fetches);

        vm.OnSnapshotReady(Read(changed: true));
        await TestWait.UntilAsync(() => vm.Update.HasUpdate);
        // A second changed read in a row is no new transition; after a clean one the rate limit holds
        // the next forced check back, so nothing more is fetched.
        vm.OnSnapshotReady(Read(changed: true));
        vm.OnSnapshotReady(Read(changed: false));
        vm.OnSnapshotReady(Read(changed: true));

        Assert.Equal(1, fetches);
        Assert.All(vm.Tiles, tile => Assert.Equal("9.0.0", tile.ReadChangeFixVersion));
    }

    [Fact]
    public void ATileInstallRequestReachesTheMainWindowThroughTheViewModel()
    {
        var (vm, _, _) = Build(new AppSettings());
        var raised = 0;
        vm.InstallUpdateRequested += (_, _) => raised++;

        vm.Tiles[0].InstallUpdateCommand.Execute(null);

        Assert.Equal(1, raised);
    }
}
