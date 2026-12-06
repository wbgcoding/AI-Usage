using AiUsage.Models;

namespace AiUsage.Stats;

/// <summary>What kind of plan verdict the forecast shows.</summary>
public enum PlanVerdictKind
{
    /// <summary>The weekly limit was reached in several weeks; the next larger plan avoids that.</summary>
    UpWeekly,

    /// <summary>The five-hour limit was reached often; the next larger plan avoids that.</summary>
    UpFiveHour,

    /// <summary>No window ever came near its limit; the next smaller plan would have been enough.</summary>
    Down,
}

/// <summary>A plan verdict: <see cref="Count"/> of <see cref="Total"/> periods at the limit (the up kinds), the
/// <see cref="Highest"/> value any window reached (the down kind) and the display name of the plan it points to.</summary>
public sealed record PlanVerdictResult(PlanVerdictKind Kind, int Count, int Total, double Highest, string OtherPlan);

/// <summary>
/// Says whether a smaller or a larger plan would fit, from the last four weeks of the quota history of the plan in use.
/// Only a clear picture gives a verdict: too little history, an unknown plan, the top or bottom of the ladder, mixed
/// signals or several accounts on one plan give none. Pure: no clock, no file access.
/// </summary>
public static class PlanVerdict
{
    /// <summary>The history the plan needs before it is judged, and the stretch the verdict looks at.</summary>
    internal const int MinHistoryDays = 28;
    internal const int WindowDays = 28;

    /// <summary>Up: the weekly limit reached in at least this many weekly periods, or the five-hour limit this many times.</summary>
    internal const int UpWeeksReached = 2;
    internal const int UpFiveHourReached = 8;

    /// <summary>Down: no window ever went above this percent.</summary>
    internal const double DownMaxPeak = 15;

    /// <summary>A weekly window needs this many periods in the stretch before it counts as seen.</summary>
    private const int MinWeeklyPeriods = 4;

    /// <summary>Each provider's plans from the smallest to the largest (lower case).</summary>
    private static readonly Dictionary<string, string[]> Ladders = new(StringComparer.Ordinal)
    {
        ["claude"] = ["pro", "max", "ultra"],
        ["codex"] = ["plus", "pro"],
        ["gemini"] = ["plus", "pro", "ultra"],
    };

    /// <summary>The verdict for the readings of <paramref name="plan"/> in <paramref name="accounts"/>, or null.</summary>
    public static PlanVerdictResult? Evaluate(string providerId, IReadOnlyList<ForecastAccount> accounts, string? plan, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(plan))
            return null;

        var hash = providerId.IndexOf('#');
        var provider = (hash >= 0 ? providerId[..hash] : providerId).ToLowerInvariant();
        if (!Ladders.TryGetValue(provider, out var ladder))
            return null;

        var rung = Array.FindIndex(ladder, name => string.Equals(name, plan.Trim(), StringComparison.OrdinalIgnoreCase));
        if (rung < 0)
            return null;

        // Several accounts on one plan would blur "weeks at the limit" into account weeks: no clear statement then.
        var onPlan = StatsPlanForecast.ForPlan(accounts, plan);
        if (onPlan.Count != 1)
            return null;

        var points = onPlan[0].Points;
        if (now - points.Min(point => point.Timestamp) < TimeSpan.FromDays(MinHistoryDays))
            return null;

        var since = now.AddDays(-WindowDays);
        var recent = points.Where(point => point.Timestamp >= since).ToList();
        if (recent.Count == 0)
            return null;

        var rows = StatsLimitsAggregator.Build([(provider, recent)]);
        var weekly = rows.FirstOrDefault(row => row.Window == WindowKind.Weekly && row.WindowLabelKey == StatsLimitsAggregator.WeeklyKey);
        var fiveHour = rows.FirstOrDefault(row => row.Window == WindowKind.FiveHour && row.WindowLabelKey == StatsLimitsAggregator.FiveHourKey);
        if (weekly is null && fiveHour is null)
            return null;

        // A provider with a weekly window must show enough weeks of it; one with only a five-hour window is judged on the age check above.
        if (weekly is { PeriodCount: < MinWeeklyPeriods })
            return null;

        var larger = rung + 1 < ladder.Length ? DisplayName(ladder[rung + 1]) : null;
        var smaller = rung >= 1 ? DisplayName(ladder[rung - 1]) : null;
        if (larger is not null)
        {
            if (weekly is { ReachedCount: >= UpWeeksReached })
                return new PlanVerdictResult(PlanVerdictKind.UpWeekly, weekly.ReachedCount, weekly.PeriodCount, weekly.Highest, larger);
            if (fiveHour is { ReachedCount: >= UpFiveHourReached })
                return new PlanVerdictResult(PlanVerdictKind.UpFiveHour, fiveHour.ReachedCount, fiveHour.PeriodCount, fiveHour.Highest, larger);
        }

        if (smaller is not null && rows.All(row => row.ReachedCount == 0 && row.Highest <= DownMaxPeak))
            return new PlanVerdictResult(PlanVerdictKind.Down, 0, 0, rows.Max(row => row.Highest), smaller);

        return null;
    }

    /// <summary>The plan name as written to the user: first letter capitalized. Independent of the price list, which has no
    /// entry for every plan on the ladder.</summary>
    private static string DisplayName(string plan) => char.ToUpperInvariant(plan[0]) + plan[1..];
}
