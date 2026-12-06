using AiUsage.Stats;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class UnusualUsageDetectorTests
{
    private static readonly DateOnly Today = new(2026, 12, 6);

    /// <summary>The same <paramref name="tokens"/> at <paramref name="hour"/> on each of the 14 days before today.</summary>
    private static List<HourTokens> Flat(long tokens, int hour = 10) =>
        Enumerable.Range(1, UnusualUsageDetector.BaselineDays).Select(d => new HourTokens(Today.AddDays(-d), hour, tokens)).ToList();

    [Fact]
    public void Fewer_than_fourteen_days_of_history_never_fire()
    {
        var ratio = UnusualUsageDetector.Evaluate(Flat(1_000_000), Today.AddDays(-13), Today, 10, 50_000_000);

        Assert.Null(ratio);
    }

    [Fact]
    public void No_record_at_all_never_fires()
    {
        Assert.Null(UnusualUsageDetector.Evaluate([], null, Today, 10, 50_000_000));
    }

    [Fact]
    public void Three_times_the_usual_with_two_million_tokens_fires()
    {
        // The usual is 1 M for this hour, so 3 M is exactly three times.
        var ratio = UnusualUsageDetector.Evaluate(Flat(1_000_000), Today.AddDays(-30), Today, 10, 3_000_000);

        Assert.Equal(3.0, ratio);
    }

    [Fact]
    public void Three_times_the_usual_with_only_one_million_tokens_does_not_fire()
    {
        var history = Flat(333_000);

        Assert.Null(UnusualUsageDetector.Evaluate(history, Today.AddDays(-30), Today, 10, 1_000_000));
    }

    [Fact]
    public void A_zero_baseline_is_measured_against_the_floor_of_five_hundred_thousand()
    {
        // 2 M against the 500 k floor is 4x, not a division by zero.
        var ratio = UnusualUsageDetector.Evaluate([], Today.AddDays(-30), Today, 10, 2_000_000);

        Assert.Equal(4.0, ratio);
    }

    [Fact]
    public void A_flat_history_never_fires()
    {
        Assert.Null(UnusualUsageDetector.Evaluate(Flat(5_000_000), Today.AddDays(-30), Today, 10, 5_000_000));
    }

    [Fact]
    public void Only_the_same_clock_hour_counts_as_the_baseline()
    {
        var history = Flat(10_000_000, hour: 9);

        var ratio = UnusualUsageDetector.Evaluate(history, Today.AddDays(-30), Today, 10, 2_000_000);

        Assert.Equal(4.0, ratio);
    }

    [Fact]
    public void Missing_days_inside_the_window_count_as_zero()
    {
        // 7 of 14 days with 2 M: the mean is 1 M, so 3 M is three times.
        var history = Flat(2_000_000).Take(7).ToList();

        Assert.Equal(3.0, UnusualUsageDetector.Evaluate(history, Today.AddDays(-30), Today, 10, 3_000_000));
    }
}
