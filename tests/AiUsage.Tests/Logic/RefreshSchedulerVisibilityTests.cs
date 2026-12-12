using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>The slower pace while the widget cannot be seen, and the catch-up read when it can be seen again.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class RefreshSchedulerVisibilityTests
{
    private static readonly TimeSpan Normal = TimeSpan.FromSeconds(60);

    private static (RefreshScheduler Scheduler, RefreshSchedulerPowerTests.FakeClock Clock, List<string> Log) Create(
        IReadOnlyList<IUsageProvider> providers, int notVisibleMinutes)
    {
        var clock = new RefreshSchedulerPowerTests.FakeClock();
        var log = new List<string>();
        var scheduler = new RefreshScheduler(providers, Normal, clock, retryDelay: TimeSpan.Zero, logInfo: log.Add);
        scheduler.SetNotVisibleFloor(TimeSpan.FromMinutes(notVisibleMinutes));
        return (scheduler, clock, log);
    }

    private static Task Tick(RefreshScheduler scheduler, bool visible) => Task.WhenAll(scheduler.Tick(windowVisible: visible));

    [Fact]
    public async Task While_not_visible_a_read_waits_for_the_chosen_floor()
    {
        var provider = new CountingProvider("codex");
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 10);
        await Tick(scheduler, visible: true);
        await Tick(scheduler, visible: false);

        clock.Advance(TimeSpan.FromMinutes(9));
        await Tick(scheduler, visible: false);
        Assert.Equal(1, provider.FetchCount);

        clock.Advance(TimeSpan.FromMinutes(1));
        await Tick(scheduler, visible: false);
        Assert.Equal(2, provider.FetchCount);
    }

    [Fact]
    public async Task A_read_already_waiting_at_the_normal_pace_is_stretched_when_the_widget_goes_out_of_sight()
    {
        var provider = new CountingProvider("codex");
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 10);
        await Tick(scheduler, visible: true);

        clock.Advance(TimeSpan.FromSeconds(30));
        await Tick(scheduler, visible: false);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Tick(scheduler, visible: false);

        Assert.Equal(1, provider.FetchCount);
    }

    [Fact]
    public async Task A_zero_floor_keeps_the_normal_pace_while_not_visible()
    {
        var provider = new CountingProvider("codex");
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 0);
        await Tick(scheduler, visible: false);

        clock.Advance(Normal);
        await Tick(scheduler, visible: false);

        Assert.Equal(2, provider.FetchCount);
    }

    [Fact]
    public async Task A_floor_below_the_normal_interval_never_makes_reads_faster()
    {
        var provider = new CountingProvider("codex");
        var clock = new RefreshSchedulerPowerTests.FakeClock();
        var scheduler = new RefreshScheduler([provider], TimeSpan.FromMinutes(20), clock, logInfo: _ => { });
        scheduler.SetNotVisibleFloor(TimeSpan.FromMinutes(5));
        await Tick(scheduler, visible: true);

        await Tick(scheduler, visible: false);
        clock.Advance(TimeSpan.FromMinutes(6));
        await Tick(scheduler, visible: false);

        Assert.Equal(1, provider.FetchCount);
    }

    [Fact]
    public async Task Coming_back_reads_at_once_what_is_older_than_the_normal_interval()
    {
        var old = new CountingProvider("codex");
        var (scheduler, clock, _) = Create([old], notVisibleMinutes: 30);
        await Tick(scheduler, visible: false);

        clock.Advance(TimeSpan.FromMinutes(5));
        await Tick(scheduler, visible: false);
        Assert.Equal(1, old.FetchCount);

        await Tick(scheduler, visible: true);
        Assert.Equal(2, old.FetchCount);
    }

    [Fact]
    public async Task Coming_back_leaves_a_recently_read_provider_alone()
    {
        var provider = new CountingProvider("codex");
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 30);
        await Tick(scheduler, visible: false);

        clock.Advance(TimeSpan.FromSeconds(20));
        await Tick(scheduler, visible: true);

        Assert.Equal(1, provider.FetchCount);
    }

    [Fact]
    public async Task Coming_back_does_not_skip_the_providers_own_minimum_spacing()
    {
        var web = new CountingProvider("claude") { MinRefreshInterval = TimeSpan.FromMinutes(5) };
        var (scheduler, clock, _) = Create([web], notVisibleMinutes: 30);
        await Tick(scheduler, visible: false);

        clock.Advance(TimeSpan.FromMinutes(2));
        await Tick(scheduler, visible: true);

        Assert.Equal(1, web.FetchCount);
    }

    [Fact]
    public async Task Coming_back_keeps_the_backoff_of_a_provider_that_failed()
    {
        var provider = new CountingProvider("codex") { Fail = true };
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 5);
        await Tick(scheduler, visible: true);
        Assert.Equal(1, provider.FetchCount);

        clock.Advance(TimeSpan.FromSeconds(70));
        await Tick(scheduler, visible: false);
        await Tick(scheduler, visible: true);

        Assert.Equal(1, provider.FetchCount);
    }

    [Fact]
    public async Task Coming_back_caps_the_hidden_pace_of_a_failing_provider_at_the_backoff_limit()
    {
        var provider = new CountingProvider("codex") { Fail = true };
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 30);
        await Tick(scheduler, visible: true);
        await Tick(scheduler, visible: false);
        await Tick(scheduler, visible: true);

        clock.Advance(TimeSpan.FromMinutes(10));
        await Tick(scheduler, visible: true);

        Assert.Equal(2, provider.FetchCount);
    }

    [Fact]
    public async Task A_pause_still_holds_the_catch_up_read_back()
    {
        var provider = new CountingProvider("claude") { HasLocalSource = false };
        var (scheduler, clock, _) = Create([provider], notVisibleMinutes: 30);
        await Tick(scheduler, visible: false);
        scheduler.PauseFor(TimeSpan.FromHours(1));

        clock.Advance(TimeSpan.FromMinutes(5));
        await Tick(scheduler, visible: true);

        Assert.Equal(1, provider.FetchCount);
    }

    [Fact]
    public async Task The_change_is_logged_once_per_change_with_the_chosen_minutes()
    {
        var provider = new CountingProvider("codex");
        var (scheduler, clock, log) = Create([provider], notVisibleMinutes: 15);
        await Tick(scheduler, visible: true);

        await Tick(scheduler, visible: false);
        clock.Advance(TimeSpan.FromSeconds(1));
        await Tick(scheduler, visible: false);
        await Tick(scheduler, visible: true);
        await Tick(scheduler, visible: true);

        Assert.Single(log, line => line == "Refresh: widget not visible, reads every 15 min");
        Assert.Single(log, line => line == "Refresh: widget visible again");
    }

    [Fact]
    public async Task The_log_says_the_pace_is_kept_when_the_floor_is_zero()
    {
        var (scheduler, _, log) = Create([new CountingProvider("codex")], notVisibleMinutes: 0);
        await Tick(scheduler, visible: true);
        await Tick(scheduler, visible: false);

        Assert.Single(log, line => line == "Refresh: widget not visible, reads keep the normal pace");
    }

    private sealed class CountingProvider(string id) : IUsageProvider
    {
        public string Id { get; } = id;
        public string DisplayName => Id;
        public TimeSpan? MinRefreshInterval { get; init; }
        public bool RunsOnUiThread => false;
        public bool HasLocalSource { get; init; } = true;
        public bool Fail { get; set; }
        public int FetchCount { get; private set; }

        public Task<ProviderSnapshot> FetchAsync(CancellationToken ct)
        {
            FetchCount++;
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(Fail
                ? new ProviderSnapshot(Id, [], null, SourceKind.None, now, null, ProviderStatus.Failed, new ProviderError("Status_Failed_Reason"))
                : new ProviderSnapshot(Id, [], "plus", SourceKind.LocalFile, now, now, ProviderStatus.Ok, null));
        }
    }
}
