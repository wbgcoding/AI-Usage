using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class LevelAnnouncementTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(30, 70, "A11y.Level.Warn")] // normal to yellow
    [InlineData(60, 61, "A11y.Level.Warn")] // just over the yellow edge
    [InlineData(70, 90, "A11y.Level.Critical")] // yellow to red
    [InlineData(30, 90, "A11y.Level.Critical")] // straight to red
    [InlineData(90, 100, "A11y.Level.Full")] // red to full
    [InlineData(30, 100, "A11y.Level.Full")] // anything to full
    [InlineData(99, 99.6, "A11y.Level.Full")]
    [InlineData(30, 40, null)] // rise inside a level
    [InlineData(70, 80, null)]
    [InlineData(90, 95, null)]
    [InlineData(100, 100, null)] // stays full
    [InlineData(70, 30, null)] // falling levels say nothing
    [InlineData(100, 90, null)]
    [InlineData(90, 70, null)]
    public void TheDecisionTable(double before, double after, string? expected)
    {
        Assert.Equal(expected, UsageRowViewModel.AnnouncementKeyFor(before, after));
    }

    private static ProviderSnapshot Snapshot(double percent) => new(
        "claude", [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, percent, Now.AddHours(2), 300)],
        "Plus", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null);

    [Fact]
    public void ARiseOfAShownWindowIsAnnouncedWithProviderWindowAndPercent()
    {
        var tile = new ProviderTileViewModel("claude", "Claude");
        var heard = new List<string>();
        tile.LevelAnnounced += heard.Add;

        tile.Apply(Snapshot(30), Now); // first sight: nothing to compare with
        tile.Apply(Snapshot(70), Now);
        tile.Apply(Snapshot(72), Now); // same level
        tile.Apply(Snapshot(40), Now); // falls

        var text = Assert.Single(heard);
        Assert.Contains("Claude", text);
        Assert.Contains("70", text);
    }

    [Fact]
    public void AHiddenTileAnnouncesNothing()
    {
        var tile = new ProviderTileViewModel("claude", "Claude") { IsHidden = true };
        var heard = new List<string>();
        tile.LevelAnnounced += heard.Add;

        tile.Apply(Snapshot(30), Now);
        tile.Apply(Snapshot(95), Now);

        Assert.Empty(heard);
    }

    [Fact]
    public void TwoOtherWindowsSwappingRowSlotsAnnounceNothing()
    {
        static ProviderSnapshot Others(params (string Label, double Percent)[] windows) => new(
            "claude", windows.Select(w => new UsageWindow(w.Label, WindowKind.Other, w.Percent, Now.AddHours(2), 300)).ToList(),
            "Plus", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null);

        var tile = new ProviderTileViewModel("claude", "Claude");
        var heard = new List<string>();
        tile.LevelAnnounced += heard.Add;

        tile.Apply(Others(("A", 95), ("B", 10)), Now);
        tile.Apply(Others(("B", 10), ("A", 95)), Now); // same numbers, the slots swap

        Assert.Empty(heard);
    }

    private static ProviderSnapshot WithStatus(ProviderStatus status, int windows = 1) => new(
        "claude", windows == 0 ? [] : [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 30, Now.AddHours(2), 300)],
        "Plus", SourceKind.LocalFile, Now, Now, status, null);

    private static (ProviderTileViewModel Tile, List<string> Heard) TileWith(ProviderStatus first)
    {
        var tile = new ProviderTileViewModel("claude", "Claude");
        var heard = new List<string>();
        tile.LevelAnnounced += heard.Add;
        tile.Apply(WithStatus(first), Now); // first sight: never announced
        return (tile, heard);
    }

    [Theory]
    [InlineData(ProviderStatus.NotSignedIn, "A11y.Status.SignIn")]
    [InlineData(ProviderStatus.Failed, "A11y.Status.Error")]
    [InlineData(ProviderStatus.SourceUnavailable, "A11y.Status.Error")]
    [InlineData(ProviderStatus.Blocked, "A11y.Status.Error")]
    public void AChangeIntoASignInOrErrorStatusIsAnnouncedOnce(ProviderStatus entered, string key)
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);

        tile.Apply(WithStatus(entered), Now.AddMinutes(1));
        tile.Apply(WithStatus(entered), Now.AddMinutes(2)); // the same status again

        Assert.Equal([LocalizationService.Instance.Format(key, "Claude")], heard);
    }

    [Fact]
    public void StaleAndNoLocalDataAreNeverAnnounced()
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);

        tile.Apply(WithStatus(ProviderStatus.Stale), Now.AddMinutes(1));
        tile.Apply(WithStatus(ProviderStatus.NoLocalData, 0), Now.AddMinutes(30));

        Assert.Empty(heard);
    }

    [Theory]
    [InlineData(ProviderStatus.Ok)]
    [InlineData(ProviderStatus.Failed)]
    [InlineData(ProviderStatus.NotSignedIn)]
    public void TheFirstSnapshotOfATileIsNeverAnnounced(ProviderStatus first)
    {
        var tile = new ProviderTileViewModel("claude", "Claude");
        var heard = new List<string>();
        tile.LevelAnnounced += heard.Add;

        tile.Apply(WithStatus(first, 0), Now);

        Assert.Empty(heard);
    }

    private static ProviderSnapshot FailedWith(FailureKind kind) => new(
        "claude", [], null, SourceKind.WebSession, Now, null, ProviderStatus.Failed,
        new ProviderError("Status_Failed_Reason", Kind: kind));

    [Fact]
    public void ANetworkFailureWhileOfflineIsNotAnnouncedBecauseTheBannerSaysSo()
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);
        tile.SuppressNetworkNotice = true;

        tile.Apply(FailedWith(FailureKind.Network), Now.AddMinutes(1));

        Assert.Empty(heard);
    }

    [Theory]
    [InlineData(true, FailureKind.ServerError)]
    [InlineData(false, FailureKind.Network)]
    public void AnyOtherFailureIsStillAnnouncedWhileOfflineOrOnline(bool offline, FailureKind kind)
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);
        tile.SuppressNetworkNotice = offline;

        tile.Apply(FailedWith(kind), Now.AddMinutes(1));

        Assert.Equal([LocalizationService.Instance.Format("A11y.Status.Error", "Claude")], heard);
    }

    [Fact]
    public void AHiddenTileSaysNothingAboutItsStatus()
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);
        tile.IsHidden = true;

        tile.Apply(WithStatus(ProviderStatus.Failed, 0), Now.AddMinutes(1));

        Assert.Empty(heard);
    }

    [Fact]
    public void AtMostOneStatusSentenceComesPerTenMinutes()
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);

        tile.Apply(WithStatus(ProviderStatus.Failed, 0), Now.AddMinutes(1)); // kept failure: announced
        tile.Apply(WithStatus(ProviderStatus.Ok), Now.AddMinutes(2));
        tile.Apply(WithStatus(ProviderStatus.NotSignedIn, 0), Now.AddMinutes(5)); // inside the window
        Assert.Single(heard);

        tile.Apply(WithStatus(ProviderStatus.Ok), Now.AddMinutes(6));
        tile.Apply(WithStatus(ProviderStatus.Failed, 0), Now.AddMinutes(12)); // 11 minutes after the first
        Assert.Equal(2, heard.Count);
    }

    [Fact]
    public void AFailureThatKeepsTheNumbersOnShowIsAnnouncedWhenTheNoticeAppearsNotAgain()
    {
        var (tile, heard) = TileWith(ProviderStatus.Ok);

        tile.Apply(WithStatus(ProviderStatus.NotSignedIn, 0), Now.AddMinutes(1));
        Assert.True(tile.IsShowingLastValues);
        tile.Apply(WithStatus(ProviderStatus.NotSignedIn, 0), Now.AddMinutes(30));

        Assert.Equal([LocalizationService.Instance.Format("A11y.Status.SignIn", "Claude")], heard);
    }
}
