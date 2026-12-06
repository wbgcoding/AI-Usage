using System.Globalization;

namespace AiUsage.Services;

/// <summary>The tokens of the running hour are unusually high for that hour of the day:
/// <paramref name="Ratio"/> times the usual of the last 14 days.</summary>
public sealed record UnusualUsageNotification(string ProviderId, string ProviderName, double Ratio)
{
    public string Text() => LocalizationService.Instance.Format(
        "Notify.UnusualUsage", ProviderName, Math.Floor(Ratio).ToString("N0", CultureInfo.CurrentCulture));
}
