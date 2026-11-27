using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>A tile dims its values once its last successful read is older than an hour, or than three
/// reads at a long interval; the provider's own stale rule stays as it is.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class TileOutdatedTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static ProviderTileViewModel ReadAt(DateTimeOffset readAt, TimeSpan interval)
    {
        var tile = new ProviderTileViewModel("claude", "Claude") { ReadInterval = interval };
        tile.Apply(new ProviderSnapshot(
            ProviderId: "claude",
            Windows: [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300)],
            PlanType: "Pro",
            SourceKind: SourceKind.WebSession,
            FetchedAt: readAt,
            DataTimestamp: readAt,
            Status: ProviderStatus.Ok,
            Error: null), readAt);
        return tile;
    }

    [Fact]
    public void A_read_61_minutes_old_at_a_one_minute_interval_dims()
    {
        var tile = ReadAt(Now.AddMinutes(-61), TimeSpan.FromMinutes(1));
        Assert.False(tile.DimAsOld);

        tile.TickCountdowns(Now);

        Assert.True(tile.IsOutdated);
        Assert.True(tile.DimAsOld);
        Assert.False(tile.IsStale);
    }

    [Fact]
    public void A_read_two_hours_old_at_a_sixty_minute_interval_does_not_dim()
    {
        var tile = ReadAt(Now.AddHours(-2), TimeSpan.FromMinutes(60));

        tile.TickCountdowns(Now);

        Assert.False(tile.IsOutdated);
        Assert.False(tile.DimAsOld);
    }

    [Fact]
    public void A_fresh_read_lifts_the_dimming_again()
    {
        var tile = ReadAt(Now.AddMinutes(-61), TimeSpan.FromMinutes(1));
        tile.TickCountdowns(Now);
        var raised = new List<string?>();
        tile.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        tile.Apply(new ProviderSnapshot(
            ProviderId: "claude",
            Windows: [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 43, Now.AddHours(2), 300)],
            PlanType: "Pro",
            SourceKind: SourceKind.WebSession,
            FetchedAt: Now,
            DataTimestamp: Now,
            Status: ProviderStatus.Ok,
            Error: null), Now);

        Assert.False(tile.DimAsOld);
        Assert.Contains(nameof(ProviderTileViewModel.DimAsOld), raised);
    }

    [Theory]
    [InlineData(null, 60)]
    [InlineData(1, 60)]
    [InlineData(20, 60)]
    [InlineData(30, 90)]
    [InlineData(60, 180)]
    public void The_limit_is_an_hour_or_three_reads(int? intervalMinutes, int expectedMinutes)
    {
        var interval = intervalMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : (TimeSpan?)null;

        Assert.Equal(TimeSpan.FromMinutes(expectedMinutes), ProviderTileViewModel.OutdatedAfter(interval));
    }

    private sealed class FloorProvider(string id, TimeSpan? floor) : IUsageProvider
    {
        public string Id { get; } = id;
        public string DisplayName => Id;
        public TimeSpan? MinRefreshInterval => floor;

        public Task<ProviderSnapshot> FetchAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void The_scheduler_names_each_accounts_interval_by_its_own_rule()
    {
        var scheduler = new RefreshScheduler(
            [new FloorProvider("claude", TimeSpan.FromMinutes(5)), new FloorProvider("cursor", null)], TimeSpan.FromMinutes(1));

        Assert.Equal(TimeSpan.FromMinutes(5), scheduler.ResolvedIntervalOf("claude"));
        Assert.Equal(TimeSpan.FromMinutes(1), scheduler.ResolvedIntervalOf("cursor"));
        Assert.Null(scheduler.ResolvedIntervalOf("unknown"));
    }
}
