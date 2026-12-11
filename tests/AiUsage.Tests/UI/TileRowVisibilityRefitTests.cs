using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// Showing or hiding a whole row inside a tile (the free credit row, the balance line) changes the
/// tile list's height and, for a frame, its width (a scroll bar appears). Only the refit that runs
/// before the next frame is drawn keeps the window from flickering, so every such flip has to reach
/// <see cref="MainViewModel.TileLayoutChanged"/>, the one event the window answers with its
/// synchronous fit plus the data-bind settle passes. The window itself only exists on a real
/// desktop, so this pins the wiring up to that event; the frame sequence was checked on the VM.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public sealed class TileRowVisibilityRefitTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ClaudeApiCredit CreditWithGrant =
        new(18.40m, "USD", new ClaudeCreditGrant(100m, 81.50m, Now.AddDays(12)));

    private readonly List<DisposableTestDirectory> _directories = [];

    public void Dispose()
    {
        foreach (var directory in _directories)
            directory.Dispose();
    }

    private (MainViewModel Vm, ProviderTileViewModel Tile, Func<int> Refits) Build(bool withGrant = true)
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-row-refit");
        _directories.Add(directory);
        var vm = new MainViewModel(new SettingsStore(directory), new AppSettings(), [new Provider()],
            new HistoryStore(directory, () => Now));
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");
        tile.Apply(Snapshot(), Now);
        if (withGrant)
            tile.SetApiCredit(CreditWithGrant);

        var refits = 0;
        vm.TileLayoutChanged += (_, _) => refits++;
        return (vm, tile, () => refits);
    }

    private static ProviderSnapshot Snapshot() => new(
        "claude",
        [
            new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300),
            new UsageWindow("Window_Weekly", WindowKind.Weekly, 55, Now.AddDays(3), 10080),
        ],
        "Max", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null);

    [Fact]
    public void The_free_credit_switch_refits_the_window_once_per_flip()
    {
        var (_, tile, refits) = Build();
        Assert.True(tile.ShowApiGrant);

        tile.ShowApiGrantRow = false;
        Assert.False(tile.ShowApiGrant);
        Assert.Equal(1, refits());

        tile.ShowApiGrantRow = true;
        Assert.True(tile.ShowApiGrant);
        Assert.Equal(2, refits());
    }

    [Fact]
    public void The_free_credit_switch_changes_no_layout_while_the_console_lists_no_grant()
    {
        var (_, tile, refits) = Build(withGrant: false);
        Assert.False(tile.ShowApiGrant);

        tile.ShowApiGrantRow = false;
        tile.ShowApiGrantRow = true;

        Assert.Equal(0, refits());
    }

    [Fact]
    public void A_grant_that_appears_or_goes_away_refits_the_window_too()
    {
        var (_, tile, refits) = Build(withGrant: false);

        tile.SetApiCredit(CreditWithGrant);
        Assert.True(tile.ShowApiGrant);
        Assert.True(refits() >= 1, "the grant row and the balance line appeared without a refit");

        var afterShow = refits();
        tile.SetApiCredit(null);
        Assert.False(tile.ShowApiGrant);
        Assert.True(refits() > afterShow, "the grant row went away without a refit");
    }

    [Fact]
    public void A_flip_on_a_hidden_tile_asks_for_no_refit()
    {
        var (vm, tile, refits) = Build();
        vm.SetHidden("claude", hidden: true);
        var before = refits();

        tile.ShowApiGrantRow = false;

        Assert.Equal(before, refits());
    }

    [Fact]
    public void A_repeated_balance_read_does_not_refit_again()
    {
        var (_, tile, refits) = Build();
        var before = refits();

        tile.SetApiCredit(CreditWithGrant with { Amount = 18.40m });
        tile.SetApiCredit(CreditWithGrant);

        Assert.Equal(before, refits());
    }

    private sealed class Provider : IUsageProvider
    {
        public string Id => "claude";

        public string DisplayName => "claude";

        public bool RunsOnUiThread => true;

        public Task<ProviderSnapshot> FetchAsync(CancellationToken ct) => Task.FromResult(Snapshot());
    }
}
