using AiUsage.Services;
using AiUsage.Stats;

namespace AiUsage.ViewModels;

/// <summary>What the detector needs for one provider: the hours of the 14 days before today, the oldest
/// day it has records for, and the tokens of the running hour.</summary>
internal sealed record UnusualUsageReading(IReadOnlyList<HourTokens> History, DateOnly? EarliestDay, long CurrentTokens);

public sealed partial class MainViewModel
{
    /// <summary>The notice about an hour with unusually high usage, routed like <see cref="ResetRaised"/>
    /// (quiet hours, the pause and a mute drop it). Needs the tile's own switch <see
    /// cref="Models.ProviderSettings.NotifyUnusualUsage"/>.</summary>
    public event Action<UnusualUsageNotification>? UnusualUsageRaised;

    /// <summary>How often the hourly history is read at most: the figure moves with every session
    /// message, but a notice a few minutes late loses nothing.</summary>
    private static readonly TimeSpan UnusualUsageInterval = TimeSpan.FromMinutes(5);

    private DateTimeOffset? _unusualUsageCheckedAt;

    // Which (account, day, hour) already got its notice. In memory only: a restart inside the same hour
    // may repeat one notice, which is accepted.
    private readonly HashSet<(string ProviderId, DateOnly Day, int Hour)> _unusualUsageSent = [];

    /// <summary>Test seam for the history read (real provider id, now); null uses the store's own.</summary>
    internal Func<string, DateTimeOffset, UnusualUsageReading?>? UnusualUsageQuery { get; set; }

    private static UnusualUsageReading? ReadUnusualUsage(StatsStore store, string providerId, DateTimeOffset now)
    {
        var local = now.ToLocalTime();
        var today = DateOnly.FromDateTime(local.DateTime);
        var hourStart = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0, DateTimeKind.Local);
        if (store.HourlyTokenTotals(providerId, today.AddDays(-UnusualUsageDetector.BaselineDays), today.AddDays(-1)) is not { } history
            || store.SumTokensSince(providerId, hourStart) is not { } current)
            return null;

        return new UnusualUsageReading(history, store.EarliestDay(providerId), current);
    }

    /// <summary>Called by <see cref="Tick"/>, at most every five minutes: for every real provider with a
    /// local token index that has a tile with the notice on, reads the hourly history off the UI thread
    /// and raises one notice per account and hour when the running hour is unusual (see
    /// <see cref="UnusualUsageDetector"/>). Accounts of one provider share the index, so the first one
    /// with the notice on is the one announced. A notice the quiet hours, the pause or a mute would drop
    /// is not marked as sent. The returned task ends when the read and its notice are done.</summary>
    internal Task EvaluateUnusualUsage(DateTimeOffset now)
    {
        if (UnusualUsageQuery is null && _statsStore is null)
            return Task.CompletedTask;

        List<(string RealProviderId, string AccountId, string Name)>? targets = null;
        foreach (var tile in Tiles)
        {
            if (tile.IsHidden || !tile.SupportsUnusualUsage)
                continue;

            var providerSettings = GetOrCreateProviderSettings(tile.ProviderId);
            if (!providerSettings.NotifyUnusualUsage || !providerSettings.NotificationsEnabled)
                continue;

            targets ??= [];
            if (!targets.Any(target => target.RealProviderId == tile.RealProviderId))
                targets.Add((tile.RealProviderId, tile.ProviderId, tile.NotificationName));
        }

        if (targets is null || _unusualUsageCheckedAt is { } last && now - last < UnusualUsageInterval)
            return Task.CompletedTask;

        _unusualUsageCheckedAt = now;
        var local = now.ToLocalTime();
        var today = DateOnly.FromDateTime(local.DateTime);
        var hour = local.Hour;
        var store = _statsStore;
        return Task.Run(() =>
        {
            try
            {
                foreach (var (realProviderId, accountId, name) in targets)
                {
                    var reading = UnusualUsageQuery is { } query ? query(realProviderId, now) : ReadUnusualUsage(store!, realProviderId, now);
                    if (reading is null
                        || UnusualUsageDetector.Evaluate(reading.History, reading.EarliestDay, today, hour, reading.CurrentTokens) is not { } ratio)
                        continue;

                    Deliver(() => RaiseUnusualUsage(accountId, name, ratio, today, hour));
                }
            }
            catch (Exception ex)
            {
                // The next check asks again.
                (_logService ?? LogService.Shared).LogError($"Checking for unusually high usage failed ({ex.GetType().Name}).");
            }
        });

        static void Deliver(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(action);
            else
                action();
        }
    }

    private void RaiseUnusualUsage(string accountId, string name, double ratio, DateOnly day, int hour)
    {
        if (_unusualUsageSent.Contains((accountId, day, hour)) || !IsAlertAllowed(accountId))
            return;

        _unusualUsageSent.RemoveWhere(sent => sent.Day < day);
        _unusualUsageSent.Add((accountId, day, hour));
        UnusualUsageRaised?.Invoke(new UnusualUsageNotification(accountId, name, ratio));
    }
}
