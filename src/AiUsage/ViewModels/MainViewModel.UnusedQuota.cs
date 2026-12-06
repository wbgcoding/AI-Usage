using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>The notices about a weekly window that is about to reset with quota left, routed like
    /// <see cref="ResetRaised"/> (quiet hours and a mute drop them). The short one needs <see
    /// cref="Models.AppSettings.NotifyUnusedQuota"/>, the early one the tile's own switch.</summary>
    public event Action<UnusedQuotaNotification>? UnusedQuotaRaised;

    // Which (account, window, rule, reset instant) already got its notice. In memory only: a restart
    // inside the window may repeat one notice, which is accepted.
    private readonly List<(string ProviderId, string Label, bool Early, DateTimeOffset ResetsAt)> _unusedQuotaSent = [];

    /// <summary>Called by <see cref="Tick"/>: every weekly row a tile shows gets each of its two notices
    /// at most once per reset, unless the tile's notifications are off. A notice the quiet hours, the
    /// pause or a mute would drop is not marked as sent, so it still comes once they end while the
    /// reset is in range.</summary>
    internal void EvaluateUnusedQuota(DateTimeOffset now)
    {
        _unusedQuotaSent.RemoveAll(sent => sent.ResetsAt + NotificationService.PeriodTolerance <= now);
        foreach (var tile in Tiles)
        {
            var providerSettings = GetOrCreateProviderSettings(tile.ProviderId);
            if (tile.IsHidden || !providerSettings.NotificationsEnabled)
                continue;

            foreach (var row in tile.Rows)
            {
                if (row.Kind != WindowKind.Weekly || row.ResetsAt is not { } resetsAt)
                    continue;

                var remaining = resetsAt - now;
                if (remaining <= TimeSpan.Zero)
                    continue;

                if (remaining <= UnusedQuotaNotification.Lead)
                {
                    if (_settings.NotifyUnusedQuota && row.UsedPercent <= UnusedQuotaNotification.MaxUsedPercent)
                        Raise(tile, row, resetsAt, early: false, projected: 0);
                }
                else if (providerSettings.UnusedEarlyEnabled && remaining <= TimeSpan.FromDays(SettingsRanges.ClampUnusedEarlyDays(providerSettings.UnusedEarlyDays)))
                {
                    var projected = UnusedQuotaNotification.Project(row.UsedPercent, remaining);
                    if (projected <= UnusedQuotaNotification.EarlyMaxProjectedPercent)
                        Raise(tile, row, resetsAt, early: true, projected: StatusTextMap.UsagePercent(projected));
                }
            }
        }

        void Raise(ProviderTileViewModel tile, UsageRowViewModel row, DateTimeOffset resetsAt, bool early, int projected)
        {
            if (_unusedQuotaSent.Any(sent => sent.ProviderId == tile.ProviderId && sent.Label == row.Label && sent.Early == early
                    && (sent.ResetsAt - resetsAt).Duration() <= NotificationService.PeriodTolerance)
                || !IsAlertAllowed(tile.ProviderId))
                return;

            _unusedQuotaSent.Add((tile.ProviderId, row.Label, early, resetsAt));
            var free = StatusTextMap.UsagePercent(100 - row.UsedPercent);
            UnusedQuotaRaised?.Invoke(new UnusedQuotaNotification(
                tile.ProviderId, tile.NotificationName, row.Label, free, resetsAt, early, projected));
        }
    }
}
