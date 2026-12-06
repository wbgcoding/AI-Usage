using AiUsage.Models;
using AiUsage.Providers.Parsing;
using AiUsage.Stats;

namespace AiUsage.Services;

/// <summary>The ready-made sets of notification switches offered at the top of the notification settings.
/// <see cref="Custom"/> is never applied: it is what <see cref="NotificationPresets.Detect"/> reports when
/// the switches match none of the other three.</summary>
public enum NotificationPreset
{
    Essentials,
    Normal,
    All,
    Custom,
}

/// <summary>Applies and recognises the notification presets. A preset covers seven switches: the global
/// limit-reached, early-warning, reset and unused-quota ones, and per account the early unused-quota,
/// waiting-agent and unusual-usage ones. The last two exist only for providers that support them, so an
/// account of any other provider is left alone and ignored when detecting. Not covered: the tile's own
/// notification switch, thresholds, the forecast lead, the days of the early notice, quiet hours and the
/// waiting mark.</summary>
public static class NotificationPresets
{
    /// <summary>One preset's value for each covered switch.</summary>
    private readonly record struct Values(
        bool LimitReached, bool Forecast, bool Reset, bool UnusedQuota, bool UnusedEarly, bool Waiting, bool Unusual);

    private static readonly NotificationPreset[] Detectable = [NotificationPreset.Essentials, NotificationPreset.Normal, NotificationPreset.All];

    private static Values For(NotificationPreset preset) => preset switch
    {
        NotificationPreset.Essentials => new(true, true, false, false, false, false, false),
        NotificationPreset.Normal => new(true, true, true, true, true, false, false),
        NotificationPreset.All => new(true, true, true, true, true, true, true),
        _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Custom has no values of its own."),
    };

    /// <summary>Sets every covered switch of <paramref name="settings"/> to the preset's values; the
    /// per-account ones for every account the settings hold. <see cref="NotificationPreset.Custom"/> changes nothing.</summary>
    public static void Apply(NotificationPreset preset, AppSettings settings)
    {
        if (preset == NotificationPreset.Custom)
            return;

        var values = For(preset);
        settings.LimitReachedAlertEnabled = values.LimitReached;
        settings.ForecastAlertEnabled = values.Forecast;
        settings.NotifyOnReset = values.Reset;
        settings.NotifyUnusedQuota = values.UnusedQuota;
        foreach (var (accountKey, providerSettings) in settings.Providers)
        {
            providerSettings.UnusedEarlyEnabled = values.UnusedEarly;
            if (SupportsWaiting(accountKey))
                providerSettings.NotifyWaitingEnabled = values.Waiting;
            if (SupportsUnusual(accountKey))
                providerSettings.NotifyUnusualUsage = values.Unusual;
        }
    }

    /// <summary>The preset whose values every covered switch of <paramref name="settings"/> has, or
    /// <see cref="NotificationPreset.Custom"/> when none matches. A switch an account's provider does not
    /// support is not compared.</summary>
    public static NotificationPreset Detect(AppSettings settings)
    {
        foreach (var preset in Detectable)
        {
            if (Matches(preset, settings))
                return preset;
        }

        return NotificationPreset.Custom;
    }

    private static bool Matches(NotificationPreset preset, AppSettings settings)
    {
        var values = For(preset);
        if (settings.LimitReachedAlertEnabled != values.LimitReached || settings.ForecastAlertEnabled != values.Forecast
            || settings.NotifyOnReset != values.Reset || settings.NotifyUnusedQuota != values.UnusedQuota)
            return false;

        foreach (var (accountKey, providerSettings) in settings.Providers)
        {
            if (providerSettings.UnusedEarlyEnabled != values.UnusedEarly
                || SupportsWaiting(accountKey) && providerSettings.NotifyWaitingEnabled != values.Waiting
                || SupportsUnusual(accountKey) && providerSettings.NotifyUnusualUsage != values.Unusual)
                return false;
        }

        return true;
    }

    // The same tests the tile properties SupportsAttention and SupportsUnusualUsage use, for an account key.
    private static bool SupportsWaiting(string accountKey) => AttentionDetector.CanDetect(ProviderRegistry.BaseProviderId(accountKey));

    private static bool SupportsUnusual(string accountKey) => ProviderCoverage.HasLocalTokenData(ProviderRegistry.BaseProviderId(accountKey));
}
