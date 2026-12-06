using AiUsage.Models;

namespace AiUsage.Services;

/// <summary>A weekly window is about to reset with quota left over. Two kinds: the short one twelve
/// hours before the reset when at least 40 % is still unused, and the <paramref name="Early"/> one a few
/// days before it when the pace so far projects to <paramref name="ProjectedPercent"/> or less.
/// <paramref name="Label"/> plays the same role as on <see cref="ThresholdNotification"/>.</summary>
public sealed record UnusedQuotaNotification(
    string ProviderId, string ProviderDisplayName, string Label, int FreePercent, DateTimeOffset ResetsAt,
    bool Early, int ProjectedPercent)
{
    /// <summary>How long before the reset the short notice comes.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromHours(12);

    /// <summary>The most a window may have used for the short notice (at least 40 % free).</summary>
    public const double MaxUsedPercent = 60;

    /// <summary>The most the pace may project to by the reset for the early notice.</summary>
    public const double EarlyMaxProjectedPercent = 70;

    /// <summary>The length of the weekly window the early projection runs over.</summary>
    public static readonly TimeSpan WeekLength = TimeSpan.FromDays(7);

    /// <summary>The percentage the pace so far reaches by the reset: what is used divided by the share of
    /// the week already gone. <paramref name="remaining"/> is at most six days, so that share is never
    /// below one seventh.</summary>
    public static double Project(double usedPercent, TimeSpan remaining) =>
        usedPercent / (1 - remaining / WeekLength);

    public string Text(DateTimeOffset now)
    {
        var loc = LocalizationService.Instance;
        var windowLabel = StatusTextMap.Resolve(Label.Length > 0 ? Label : ThresholdNotification.FallbackLabel(WindowKind.Weekly));
        var countdown = CountdownFormatter.Format(ResetsAt, now);
        return Early
            ? loc.Format("Notify.UnusedQuotaEarly", ProviderDisplayName, windowLabel, countdown, ProjectedPercent)
            : loc.Format("Notify.UnusedQuota", ProviderDisplayName, windowLabel, countdown, FreePercent);
    }
}
