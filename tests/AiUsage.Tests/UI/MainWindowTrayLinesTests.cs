using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// MainWindow.BuildTrayLines is the pure projection UpdateTray hands to the tray tooltip - pulled
/// out specifically so it is testable without a live window (same pattern as
/// MainWindow.IsRefreshShortcut). A hidden tile must drop out even while it still has real numbers;
/// a Stale tile must still count, since it keeps showing its last real numbers (dimmed) on the main
/// page and should not silently vanish from the tray the moment a fetch goes stale.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class MainWindowTrayLinesTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static ProviderTileViewModel Tile(string id, ProviderStatus status, bool hidden = false, string? realProviderId = null)
    {
        var tile = new ProviderTileViewModel(id, id, realProviderId);
        tile.Apply(
            new ProviderSnapshot(
                ProviderId: id,
                Windows: [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300)],
                PlanType: null,
                SourceKind: SourceKind.LocalFile,
                FetchedAt: Now,
                DataTimestamp: Now,
                Status: status,
                Error: null),
            Now);
        tile.IsHidden = hidden;
        return tile;
    }

    [Fact]
    public void HiddenTilesDropOutButOkAndStaleTilesBothContribute()
    {
        var tiles = new[]
        {
            Tile("hidden", ProviderStatus.Ok, hidden: true),
            Tile("claude", ProviderStatus.Ok),
            Tile("codex", ProviderStatus.Stale),
        };

        var lines = MainWindow.BuildTrayLines(tiles);

        Assert.Equal(2, lines.Count);
        Assert.Contains(lines, l => l.DisplayName == "claude");
        Assert.Contains(lines, l => l.DisplayName == "codex");
    }

    [Fact]
    public void TheLinesKeepTheOrderOfTheTilesTheyAreGiven()
    {
        var tiles = new[] { Tile("gemini", ProviderStatus.Ok), Tile("claude", ProviderStatus.Ok), Tile("codex", ProviderStatus.Ok) };

        var lines = MainWindow.BuildTrayLines(tiles);

        Assert.Equal(["gemini", "claude", "codex"], lines.Select(l => l.DisplayName));
    }

    [Fact]
    public void AnOwnAccountNameShowsInBracketsInTheTrayLine()
    {
        var named = Tile("claude", ProviderStatus.Ok);
        named.AccountName = "Work";
        var plain = Tile("codex", ProviderStatus.Ok);

        var lines = MainWindow.BuildTrayLines([named, plain]);

        Assert.Equal("claude (Work)", lines[0].DisplayName);
        Assert.Equal("codex", lines[1].DisplayName);
    }

    [Fact]
    public void TwoAccountsOfTheSameProviderGetTwoDifferentTrayLines()
    {
        var tiles = new[]
        {
            Tile("claude", ProviderStatus.Ok),
            Tile("claude#2", ProviderStatus.Ok, realProviderId: "claude"),
        };

        var lines = MainWindow.BuildTrayLines(tiles);

        Assert.Equal(2, lines.Count);
        Assert.NotEqual(lines[0].DisplayName, lines[1].DisplayName);
    }

    [Fact]
    public void ASecondCallWithNothingChangedSkipsTheTraySummary()
    {
        var tiles = new[] { Tile("claude", ProviderStatus.Ok) };
        var memo = new TrayTooltipMemo();

        var firstChanged = MainWindow.TryComputeTraySummary(tiles, memo, out var firstText, out _, out _, out _);
        var secondChanged = MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out _, out _);

        Assert.True(firstChanged);
        Assert.False(secondChanged);
        Assert.False(string.IsNullOrEmpty(firstText));
    }

    [Fact]
    public void AChangedTileReportsChangeAgainAfterAnUnchangedCall()
    {
        var tiles = new List<ProviderTileViewModel> { Tile("claude", ProviderStatus.Ok) };
        var memo = new TrayTooltipMemo();
        MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out _, out _);
        MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out _, out _);

        tiles.Add(Tile("codex", ProviderStatus.Ok));
        var changed = MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out _, out _);

        Assert.True(changed);
    }

    private static ProviderTileViewModel TileAt(string id, double percent)
    {
        var tile = new ProviderTileViewModel(id, id, null);
        tile.Apply(
            new ProviderSnapshot(
                ProviderId: id,
                Windows: [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, percent, Now.AddHours(2), 300)],
                PlanType: null,
                SourceKind: SourceKind.LocalFile,
                FetchedAt: Now,
                DataTimestamp: Now,
                Status: ProviderStatus.Ok,
                Error: null),
            Now);
        return tile;
    }

    [Fact]
    public void OnAutomaticTheTrayIconShowsTheHighestUsage()
    {
        var tiles = new[] { TileAt("claude", 20), TileAt("codex", 55) };

        MainWindow.TryComputeTraySummary(tiles, new TrayTooltipMemo(), out _, out _, out var percent, out _, trayProvider: "Auto");

        Assert.Equal(55, percent);
    }

    [Fact]
    public void AChosenProviderIsShownInTheTrayIconEvenWhenAnotherIsHigher()
    {
        var tiles = new[] { TileAt("claude", 20), TileAt("codex", 55) };

        MainWindow.TryComputeTraySummary(tiles, new TrayTooltipMemo(), out _, out _, out var percent, out _, trayProvider: "claude");

        Assert.Equal(20, percent);
    }

    [Fact]
    public void AChosenProviderWithoutNumbersFallsBackToTheHighestUsage()
    {
        var tiles = new[] { TileAt("claude", 20), TileAt("codex", 55) };

        MainWindow.TryComputeTraySummary(tiles, new TrayTooltipMemo(), out _, out _, out var percent, out _, trayProvider: "gemini");

        Assert.Equal(55, percent);
    }

    [Fact]
    public void ChangingTheChosenProviderRefreshesTheIconEvenThoughTheTooltipStaysTheSame()
    {
        var tiles = new[] { TileAt("claude", 20), TileAt("codex", 55) };
        var memo = new TrayTooltipMemo();
        MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out _, out _, trayProvider: "Auto");

        var changed = MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out var percent, out _, trayProvider: "claude");

        Assert.True(changed);
        Assert.Equal(20, percent);
    }

    private static ProviderTileViewModel TileWithBothWindows(string id, double fiveHour, double weekly)
    {
        var tile = new ProviderTileViewModel(id, id, null);
        tile.Apply(
            new ProviderSnapshot(
                ProviderId: id,
                Windows:
                [
                    new UsageWindow("Window_FiveHour", WindowKind.FiveHour, fiveHour, Now.AddHours(2), 300),
                    new UsageWindow("Window_Weekly", WindowKind.Weekly, weekly, Now.AddDays(3), 10080),
                ],
                PlanType: null,
                SourceKind: SourceKind.LocalFile,
                FetchedAt: Now,
                DataTimestamp: Now,
                Status: ProviderStatus.Ok,
                Error: null),
            Now);
        return tile;
    }

    [Theory]
    [InlineData("Auto", 70)]
    [InlineData("FiveHour", 20)]
    [InlineData("Weekly", 70)]
    public void AChosenWindowIsTheOneTheTrayIconShows(string trayWindow, int expected)
    {
        var tiles = new[] { TileWithBothWindows("claude", fiveHour: 20, weekly: 70) };

        MainWindow.TryComputeTraySummary(tiles, new TrayTooltipMemo(), out _, out _, out var percent, out _, "claude", trayWindow);

        Assert.Equal(expected, percent);
    }

    [Fact]
    public void AChosenWindowTheTileDoesNotReportFallsBackToTheHighest()
    {
        var tiles = new[] { TileAt("claude", 20), TileAt("codex", 55) };

        MainWindow.TryComputeTraySummary(tiles, new TrayTooltipMemo(), out _, out _, out var percent, out _, "Auto", "Weekly");

        Assert.Equal(55, percent);
    }

    private static ProviderTileViewModel TileWithWindows(string id, params UsageWindow[] windows)
    {
        var tile = new ProviderTileViewModel(id, id, null);
        tile.Apply(
            new ProviderSnapshot(id, windows, null, SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null),
            Now);
        return tile;
    }

    [Fact]
    public void AChosenFiveHourWindowThatThePlanDroppedMovesOnToTheWeeklyWindow()
    {
        // A plan without a five-hour window: weekly at 30, a model row at 80. The tray shows the
        // weekly number, not the highest row.
        var tiles = new[]
        {
            TileWithWindows("claude",
                new UsageWindow("Window_Weekly", WindowKind.Weekly, 30, Now.AddDays(3), 10080),
                new UsageWindow("Window_Opus", WindowKind.Other, 80, Now.AddDays(3), 10080)),
        };

        MainWindow.TryComputeTraySummary(tiles, new TrayTooltipMemo(), out _, out _, out var percent, out _, "claude", "FiveHour");

        Assert.Equal(30, percent);
    }

    [Fact]
    public void AChosenWindowHiddenOnTheTileMovesOnToTheNextShownWindow()
    {
        var tile = TileWithWindows("claude",
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 90, Now.AddHours(2), 300),
            new UsageWindow("Window_Weekly", WindowKind.Weekly, 25, Now.AddDays(3), 10080),
            new UsageWindow("Window_Opus", WindowKind.Other, 60, Now.AddDays(3), 10080));
        tile.ShowFiveHour = false;

        MainWindow.TryComputeTraySummary([tile], new TrayTooltipMemo(), out _, out _, out var percent, out _, "claude", "FiveHour");

        Assert.Equal(25, percent);
    }

    [Fact]
    public void ADroppedFallbackComesBackToTheStoredWindowOnceItIsShownAgain()
    {
        var memo = new TrayTooltipMemo();
        var ultra = new[] { TileWithWindows("claude", new UsageWindow("Window_Weekly", WindowKind.Weekly, 30, Now.AddDays(3), 10080)) };
        MainWindow.TryComputeTraySummary(ultra, memo, out _, out _, out var fallback, out _, "claude", "FiveHour");

        var pro = new[] { TileWithBothWindows("claude", fiveHour: 12, weekly: 30) };
        MainWindow.TryComputeTraySummary(pro, memo, out _, out _, out var back, out _, "claude", "FiveHour");

        Assert.Equal(30, fallback);
        Assert.Equal(12, back);
    }

    [Fact]
    public void ChangingTheChosenWindowRefreshesTheIcon()
    {
        var tiles = new[] { TileWithBothWindows("claude", fiveHour: 20, weekly: 70) };
        var memo = new TrayTooltipMemo();
        MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out _, out _, "claude", "Auto");

        var changed = MainWindow.TryComputeTraySummary(tiles, memo, out _, out _, out var percent, out _, "claude", "FiveHour");

        Assert.True(changed);
        Assert.Equal(20, percent);
    }

    private static ProviderTileViewModel TileKeepingValuesAfter(string id, double percent, ProviderStatus failure)
    {
        var tile = TileAt(id, percent);
        tile.Apply(
            new ProviderSnapshot(
                ProviderId: id,
                Windows: [],
                PlanType: null,
                SourceKind: SourceKind.None,
                FetchedAt: Now.AddMinutes(5),
                DataTimestamp: null,
                Status: failure,
                Error: new ProviderError("Error.Generic")),
            Now.AddMinutes(5));
        return tile;
    }

    [Fact]
    public void ACurrentTileHasNoNote()
    {
        var line = Assert.Single(MainWindow.BuildTrayLines([TileAt("claude", 30)]));

        Assert.Null(line.Note);
    }

    [Fact]
    public void AStaleTileCarriesTheAsOfNote()
    {
        var line = Assert.Single(MainWindow.BuildTrayLines([Tile("codex", ProviderStatus.Stale)]));

        Assert.False(string.IsNullOrEmpty(line.Note));
        Assert.Contains(TrayTooltipBuilder.ShortTime(Now), line.Note);
    }

    [Fact]
    public void AKeptTileAfterALostSignInSaysSignInNeeded()
    {
        var tile = TileKeepingValuesAfter("claude", 40, ProviderStatus.NotSignedIn);

        var line = Assert.Single(MainWindow.BuildTrayLines([tile]));

        Assert.Equal(LocalizationService.Instance["Tray.Note.SignIn"], line.Note);
    }

    private static ProviderTileViewModel WaitingTile(string id, bool attentionDisabled = false)
    {
        var tile = new ProviderTileViewModel(id, id) { AttentionDisabled = attentionDisabled };
        tile.Apply(
            new ProviderSnapshot(
                ProviderId: id,
                Windows: [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300)],
                PlanType: null,
                SourceKind: SourceKind.LocalFile,
                FetchedAt: Now,
                DataTimestamp: Now,
                Status: ProviderStatus.Ok,
                Error: null) with { IsWaitingForUser = true, WaitingSince = Now },
            Now);
        return tile;
    }

    private static ProviderTileViewModel SignInTile(string id)
    {
        var tile = new ProviderTileViewModel(id, id) { SupportsInAppSignIn = true };
        tile.Apply(
            new ProviderSnapshot(id, [], null, SourceKind.None, Now, null, ProviderStatus.NotSignedIn, null), Now);
        return tile;
    }

    [Fact]
    public void AWaitingTileSaysSoInItsLine()
    {
        var line = Assert.Single(MainWindow.BuildTrayLines([WaitingTile("claude")]));

        Assert.Equal(LocalizationService.Instance["Tray.Waiting"], line.Note);
    }

    [Fact]
    public void ADismissedWaitOrASwitchedOffMarkAddsNoWaitingText()
    {
        var dismissed = WaitingTile("claude");
        dismissed.DismissWaitingCommand.Execute(null);
        var off = WaitingTile("codex", attentionDisabled: true);

        var lines = MainWindow.BuildTrayLines([dismissed, off]);

        Assert.All(lines, l => Assert.Null(l.Note));
    }

    [Fact]
    public void ATileWithoutNumbersThatNeedsASignInGetsALineAndTheBadge()
    {
        var tile = SignInTile("claude");

        var line = Assert.Single(MainWindow.BuildTrayLines([tile]));

        Assert.Equal(LocalizationService.Instance["Tray.Note.SignIn"], line.Note);
        Assert.Null(line.FiveHourPercent);
        Assert.True(MainWindow.NeedsTrayBadge([tile]));
    }

    [Fact]
    public void TheBadgeFollowsAShownSignInOrWaitingTileOnly()
    {
        Assert.False(MainWindow.NeedsTrayBadge([TileAt("claude", 30)]));
        Assert.True(MainWindow.NeedsTrayBadge([TileAt("claude", 30), WaitingTile("codex")]));
        Assert.False(MainWindow.NeedsTrayBadge([WaitingTile("codex", attentionDisabled: true)]));
        var hidden = WaitingTile("codex");
        hidden.IsHidden = true;
        var hiddenSignIn = SignInTile("claude");
        hiddenSignIn.IsHidden = true;
        Assert.False(MainWindow.NeedsTrayBadge([hidden, hiddenSignIn]));
    }

    [Fact]
    public void DismissingAWaitRefreshesTheTrayAndDropsTheBadge()
    {
        var tile = WaitingTile("claude");
        var memo = new TrayTooltipMemo();
        MainWindow.TryComputeTraySummary([tile], memo, out _, out _, out _, out _);
        Assert.True(MainWindow.NeedsTrayBadge([tile]));

        tile.DismissWaitingCommand.Execute(null);

        Assert.False(MainWindow.NeedsTrayBadge([tile]));
        Assert.True(MainWindow.TryComputeTraySummary([tile], memo, out _, out _, out _, out _));
    }

    [Fact]
    public void ADimmedIconNeedsTheTopRowToComeFromOldValues()
    {
        var current = TileAt("claude", 20);
        var old = TileKeepingValuesAfter("codex", 80, ProviderStatus.Failed);

        MainWindow.TryComputeTraySummary([current, old], new TrayTooltipMemo(), out _, out _, out _, out var dimmedTop);
        MainWindow.TryComputeTraySummary([current], new TrayTooltipMemo(), out _, out _, out _, out var dimmedCurrent);
        MainWindow.TryComputeTraySummary([TileAt("claude", 90), old], new TrayTooltipMemo(), out _, out _, out _, out var dimmedOther);

        Assert.True(dimmedTop);
        Assert.False(dimmedCurrent);
        Assert.False(dimmedOther);
    }

    [Fact]
    public void FlippingOnlyTheDimmedStateRefreshesTheIcon()
    {
        var tile = TileAt("claude", 40);
        var memo = new TrayTooltipMemo();
        MainWindow.TryComputeTraySummary([tile], memo, out _, out _, out _, out var before);

        tile.Apply(
            new ProviderSnapshot("claude", [], null, SourceKind.None, Now.AddMinutes(1), null,
                ProviderStatus.Failed, new ProviderError("Error.Generic")),
            Now.AddMinutes(1));
        var changed = MainWindow.TryComputeTraySummary([tile], memo, out _, out _, out var percent, out var after);

        Assert.False(before);
        Assert.True(after);
        Assert.Equal(40, percent);
        Assert.True(changed);
    }
}
