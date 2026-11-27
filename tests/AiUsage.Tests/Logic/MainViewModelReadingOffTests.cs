using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

public partial class MainViewModelTests
{
    private (MainViewModel Vm, SkippableWebFakeProvider Provider, AppSettings Settings) BuildReadingOff(bool readingOff)
    {
        var settings = new AppSettings();
        settings.Providers["claude"] = new ProviderSettings { Visible = true, ReadingOff = readingOff };
        var provider = new SkippableWebFakeProvider("claude", settings: settings);
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, new List<IUsageProvider> { provider }, new HistoryStore(TempDirectory(), () => Now));
        return (vm, provider, settings);
    }

    [Fact]
    public void ReadingOffAccountIsNeverRead()
    {
        var (vm, provider, _) = BuildReadingOff(readingOff: true);
        var before = provider.FetchCount;

        vm.RefreshNow();
        vm.RefreshNow(userStarted: true);

        Assert.True(vm.IsAccountNotRead("claude"));
        Assert.Equal(before, provider.FetchCount);
    }

    [Fact]
    public void AnAccountThatIsReadStillGetsItsFetch()
    {
        var (vm, provider, _) = BuildReadingOff(readingOff: false);
        var before = provider.FetchCount;

        vm.RefreshNow();

        Assert.False(vm.IsAccountNotRead("claude"));
        Assert.True(provider.FetchCount > before);
    }

    [Fact]
    public void ReadingOffShowsThePlainStateInsteadOfASignInPrompt()
    {
        var (vm, _, _) = BuildReadingOff(readingOff: true);
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");

        // What the scheduler hands over for a skipped account.
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [], null, SourceKind.None, Now, null, ProviderStatus.NotSignedIn, null));

        Assert.Equal(ProviderStatus.SourceUnavailable, tile.Status);
        Assert.Equal(Localized("State.ReadingOff"), tile.HeadlineText);
        Assert.Equal("", tile.ReasonText);
        Assert.Null(tile.ActionLabelText);
    }

    [Fact]
    public void ALateResultOfASwitchedOffAccountChangesNothing()
    {
        var (vm, _, _) = BuildReadingOff(readingOff: true);
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [], null, SourceKind.None, Now, null, ProviderStatus.NotSignedIn, null));

        vm.OnSnapshotReady(new ProviderSnapshot("claude", [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 40, Now.AddHours(2), 300)],
            null, SourceKind.WebSession, Now, Now, ProviderStatus.Ok, null));

        Assert.Equal(ProviderStatus.SourceUnavailable, tile.Status);
        Assert.Empty(tile.Rows);
    }

    [Fact]
    public void SwitchingReadingOffPersistsItClearsTheTileAndSwitchingBackReadsAgain()
    {
        var (vm, provider, settings) = BuildReadingOff(readingOff: false);
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");
        var before = provider.FetchCount;

        tile.ReadingOff = true;

        Assert.True(settings.Providers["claude"].ReadingOff);
        Assert.Equal(ProviderStatus.SourceUnavailable, tile.Status);
        Assert.Equal(Localized("State.ReadingOff"), tile.HeadlineText);
        vm.RefreshNow();
        Assert.Equal(before, provider.FetchCount);

        tile.ReadingOff = false;

        Assert.False(settings.Providers["claude"].ReadingOff);
        Assert.True(provider.FetchCount > before);
    }
}
