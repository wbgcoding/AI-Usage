using AiUsage.Models;
using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>The plan verdict: a clear "larger plan" or "smaller plan" statement from four weeks of quota history,
/// and nothing in every unclear case.</summary>
[Trait("Layer", "Logic")]
public class PlanVerdictTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    /// <summary>One weekly period per entry of <paramref name="peaks"/> (oldest first), each a week long, the last one ending
    /// a day before <see cref="Now"/>; three readings per period, the top one the peak. The oldest reading is an hour more than the
    /// periods span old, so the first period loses its first reading to the four-week stretch.</summary>
    private static List<HistoryPoint> Weekly(string plan, params double[] peaks)
    {
        var points = new List<HistoryPoint>();
        for (var week = 0; week < peaks.Length; week++)
        {
            var start = Now.AddDays(-7 * (peaks.Length - week)).AddHours(-1);
            var reset = start.AddDays(7);
            points.Add(new HistoryPoint(1, start, WindowKind.Weekly, 0, reset, Plan: plan));
            points.Add(new HistoryPoint(1, start.AddDays(3), WindowKind.Weekly, peaks[week] / 2, reset, Plan: plan));
            points.Add(new HistoryPoint(1, start.AddDays(6), WindowKind.Weekly, peaks[week], reset, Plan: plan));
        }

        return points;
    }

    /// <summary>A five-hour period every five hours over <paramref name="days"/> days, the first <paramref name="reached"/>
    /// of the last ones at the limit, the rest at 20 percent.</summary>
    private static List<HistoryPoint> FiveHour(string plan, int days, int reached)
    {
        var periods = days * 24 / 5;
        var points = new List<HistoryPoint>();
        for (var i = 0; i < periods; i++)
        {
            var start = Now.AddHours(-5 * (periods - i)).AddMinutes(1);
            var peak = i >= periods - reached ? 100 : 20;
            points.Add(new HistoryPoint(1, start.AddHours(2), WindowKind.FiveHour, peak, start.AddHours(5), Plan: plan));
        }

        return points;
    }

    private static PlanVerdictResult? Verdict(string provider, string plan, IEnumerable<HistoryPoint> points) =>
        PlanVerdict.Evaluate(provider, [new ForecastAccount(provider, plan, [.. points])], plan, Now);

    [Fact]
    public void No_verdict_with_less_than_four_weeks()
    {
        // Three weeks of readings, the limit hit every week: too short to judge.
        Assert.Null(Verdict("claude", "Max", Weekly("Max", 100, 100, 100)));
        // Four periods, but the oldest reading is 27 days old.
        Assert.Null(Verdict("claude", "Max", Weekly("Max", 100, 100, 100, 100).Where(point => Now - point.Timestamp < TimeSpan.FromDays(27))));
    }

    [Fact]
    public void Up_when_weekly_limit_hit_in_two_weeks()
    {
        var verdict = Verdict("claude", "Max", Weekly("Max", 100, 60, 100, 30));

        Assert.NotNull(verdict);
        Assert.Equal(PlanVerdictKind.UpWeekly, verdict.Kind);
        Assert.Equal(2, verdict.Count);
        Assert.Equal(4, verdict.Total);
        Assert.Equal("Ultra", verdict.OtherPlan);
    }

    [Fact]
    public void Up_when_five_hour_limit_hit_eight_times()
    {
        var verdict = Verdict("gemini", "Plus", FiveHour("Plus", 29, 8));

        Assert.NotNull(verdict);
        Assert.Equal(PlanVerdictKind.UpFiveHour, verdict.Kind);
        Assert.Equal(8, verdict.Count);
        Assert.Equal("Pro", verdict.OtherPlan);

        // One less is not enough.
        Assert.Null(Verdict("gemini", "Plus", FiveHour("Plus", 29, 7)));
    }

    [Fact]
    public void Weekly_wins_when_both_limits_are_hit_often()
    {
        var points = Weekly("Max", 100, 100, 100, 100).Concat(FiveHour("Max", 29, 20));

        Assert.Equal(PlanVerdictKind.UpWeekly, Verdict("claude", "Max", points)?.Kind);
    }

    [Fact]
    public void Down_when_never_at_limit_and_peak_at_most_15()
    {
        var verdict = Verdict("claude", "Max", Weekly("Max", 10, 15, 8, 12));

        Assert.NotNull(verdict);
        Assert.Equal(PlanVerdictKind.Down, verdict.Kind);
        Assert.Equal(15, verdict.Highest);
        Assert.Equal("Pro", verdict.OtherPlan);

        // A peak above 15 percent is no clear picture.
        Assert.Null(Verdict("claude", "Max", Weekly("Max", 10, 16, 8, 12)));
    }

    [Fact]
    public void Down_needs_every_window_to_stay_low()
    {
        var points = Weekly("Max", 10, 12, 8, 12).Concat(FiveHour("Max", 29, 0));

        // The five-hour window sits at 20 percent in this series.
        Assert.Null(Verdict("claude", "Max", points));
    }

    [Fact]
    public void No_verdict_on_top_plan_for_up_or_lowest_plan_for_down()
    {
        Assert.Null(Verdict("claude", "Ultra", Weekly("Ultra", 100, 100, 100, 100)));
        Assert.Null(Verdict("claude", "Pro", Weekly("Pro", 5, 5, 5, 5)));
        Assert.Null(Verdict("codex", "Pro", Weekly("Pro", 100, 100, 100, 100)));
        Assert.Null(Verdict("gemini", "Plus", Weekly("Plus", 5, 5, 5, 5)));
    }

    [Fact]
    public void No_verdict_for_unknown_plan()
    {
        Assert.Null(Verdict("claude", "Free", Weekly("Free", 100, 100, 100, 100)));
        Assert.Null(Verdict("codex", "Business", Weekly("Business", 100, 100, 100, 100)));
        Assert.Null(Verdict("cursor", "Pro", Weekly("Pro", 100, 100, 100, 100)));
        Assert.Null(PlanVerdict.Evaluate("claude", [new ForecastAccount("claude", null, Weekly("Max", 100, 100, 100, 100))], null, Now));
    }

    [Fact]
    public void No_verdict_for_mixed_signals()
    {
        // The limit once, the rest middling: neither larger nor smaller.
        Assert.Null(Verdict("claude", "Max", Weekly("Max", 100, 40, 50, 30)));
        // Low weekly use, but the five-hour window hit the limit now and then.
        Assert.Null(Verdict("claude", "Max", Weekly("Max", 10, 12, 8, 12).Concat(FiveHour("Max", 29, 3))));
    }

    [Fact]
    public void No_verdict_for_several_accounts_on_one_plan()
    {
        var accounts = new[]
        {
            new ForecastAccount("claude", "Max", Weekly("Max", 100, 100, 100, 100)),
            new ForecastAccount("claude#2", "Max", Weekly("Max", 100, 100, 100, 100)),
        };

        Assert.Null(PlanVerdict.Evaluate("claude", accounts, "Max", Now));
    }

    [Fact]
    public void Readings_of_an_earlier_plan_do_not_count()
    {
        // Pro for the first four weeks (limit hit), Max since the last one: Max has no four weeks of its own yet.
        var points = Weekly("Pro", 100, 100, 100, 100, 100).Take(12).Concat(Weekly("Max", 100)).ToList();

        Assert.Null(PlanVerdict.Evaluate("claude", [new ForecastAccount("claude", "Max", points)], "Max", Now));
    }
}
