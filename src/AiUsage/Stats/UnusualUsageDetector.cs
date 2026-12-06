namespace AiUsage.Stats;

/// <summary>Decides whether the tokens of the running hour are unusually high for that hour of the day,
/// compared with the same hour on each of the 14 days before today. Pure: the caller reads the history
/// from <see cref="StatsStore"/>.</summary>
public static class UnusualUsageDetector
{
    /// <summary>How many days of history the baseline needs and averages over.</summary>
    public const int BaselineDays = 14;

    /// <summary>The ratio to the usual from which an hour counts as unusual.</summary>
    public const double MinRatio = 3;

    /// <summary>The smallest baseline a ratio is formed against, so a quiet hour does not make every use look huge.</summary>
    public const long MinBaselineTokens = 500_000;

    /// <summary>The least the running hour must have used, whatever the ratio.</summary>
    public const long MinCurrentTokens = 2_000_000;

    /// <summary>The ratio of <paramref name="currentTokens"/> to the usual for <paramref name="hour"/>, or
    /// null when this hour is not unusual or the history is too short to tell. <paramref name="history"/>
    /// holds the hours of the <see cref="BaselineDays"/> days before <paramref name="today"/>;
    /// <paramref name="earliestDay"/> is the oldest day the provider has any record for, so a day without
    /// use inside the window still counts as history.</summary>
    public static double? Evaluate(
        IReadOnlyList<HourTokens> history, DateOnly? earliestDay, DateOnly today, int hour, long currentTokens)
    {
        if (earliestDay is not { } earliest || earliest > today.AddDays(-BaselineDays))
            return null;

        var first = today.AddDays(-BaselineDays);
        var sum = 0L;
        foreach (var row in history)
        {
            if (row.Hour == hour && row.Day >= first && row.Day < today)
                sum += row.Tokens;
        }

        var baseline = (double)sum / BaselineDays;
        var ratio = currentTokens / Math.Max(baseline, MinBaselineTokens);
        return ratio >= MinRatio && currentTokens >= MinCurrentTokens ? ratio : null;
    }
}
