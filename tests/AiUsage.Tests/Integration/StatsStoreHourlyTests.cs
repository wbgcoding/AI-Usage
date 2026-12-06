using AiUsage.Stats;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Integration")]
public class StatsStoreHourlyTests
{
    [Fact]
    public void HourlyTokenTotals_sums_per_day_and_hour_and_filters_by_provider_and_range()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-hourly");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", new DateOnly(2026, 11, 20), "modelA", "p1", 10, 20, 30, 40, Hour: 9),
            // Same hour, other model and project: summed into the same row.
            new StatsRecord("claude", new DateOnly(2026, 11, 20), "modelB", "p2", 1, 2, 3, 4, Hour: 9),
            new StatsRecord("claude", new DateOnly(2026, 11, 20), "modelA", "p1", 5, 0, 0, 0, Hour: 10),
            new StatsRecord("claude", new DateOnly(2026, 11, 21), "modelA", "p1", 7, 0, 0, 0, Hour: 9),
            // Outside the range on either side.
            new StatsRecord("claude", new DateOnly(2026, 11, 19), "modelA", "p1", 1000, 0, 0, 0, Hour: 9),
            new StatsRecord("claude", new DateOnly(2026, 11, 22), "modelA", "p1", 1000, 0, 0, 0, Hour: 9),
            // Another provider never bleeds in.
            new StatsRecord("codex", new DateOnly(2026, 11, 20), "modelC", "p1", 999, 0, 0, 0, Hour: 9),
        ]);

        var rows = store.HourlyTokenTotals("claude", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 21));

        Assert.NotNull(rows);
        Assert.Equal(3, rows.Count);
        Assert.Equal(100 + 10, rows.Single(r => r.Day == new DateOnly(2026, 11, 20) && r.Hour == 9).Tokens);
        Assert.Equal(5, rows.Single(r => r.Day == new DateOnly(2026, 11, 20) && r.Hour == 10).Tokens);
        Assert.Equal(7, rows.Single(r => r.Day == new DateOnly(2026, 11, 21)).Tokens);
    }

    [Fact]
    public void HourlyTokenTotals_agrees_with_SumTokensSince()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-hourly-sum");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", new DateOnly(2026, 11, 20), "modelA", "p1", 10, 20, 30, 40, Hour: 9),
            new StatsRecord("claude", new DateOnly(2026, 11, 21), "modelA", "p1", 7, 0, 0, 0, Hour: 23),
        ]);

        var rows = store.HourlyTokenTotals("claude", new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30))!;
        var sum = store.SumTokensSince("claude", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Local));

        Assert.Equal(sum, rows.Sum(r => r.Tokens));
    }

    [Fact]
    public void EarliestDay_is_the_oldest_record_of_the_provider_and_null_without_records()
    {
        using var dataDir = TestPaths.CreateDisposableDirectory("stats-earliest");
        var store = new StatsStore(dataDir);
        store.AddDelta([
            new StatsRecord("claude", new DateOnly(2026, 11, 21), "modelA", "p1", 7, 0, 0, 0, Hour: 1),
            new StatsRecord("claude", new DateOnly(2026, 10, 2), "modelA", "p1", 7, 0, 0, 0, Hour: 1),
            new StatsRecord("codex", new DateOnly(2026, 9, 1), "modelC", "p1", 7, 0, 0, 0, Hour: 1),
        ]);

        Assert.Equal(new DateOnly(2026, 10, 2), store.EarliestDay("claude"));
        Assert.Null(store.EarliestDay("gemini"));
    }
}
