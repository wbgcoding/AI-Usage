using AiUsage.Services;

namespace AiUsage.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>The notice about an agent that waits for the user, routed like <see cref="ResetRaised"/>
    /// (quiet hours, the pause and a mute drop it). Needs the tile's own switch <see
    /// cref="Models.ProviderSettings.NotifyWaitingEnabled"/>; works without the waiting mark.</summary>
    public event Action<WaitingAgentNotification>? WaitingAgentRaised;

    // Which (account, wait phase) already got its notice. In memory only: a restart inside one wait may
    // repeat one notice, which is accepted.
    private readonly HashSet<(string ProviderId, DateTimeOffset WaitingSince)> _waitingAgentSent = [];

    /// <summary>Called by <see cref="Tick"/>: a tile whose agent has waited <see
    /// cref="WaitingAgentNotification.MinWait"/> gets one notice for that wait. A notice the quiet hours,
    /// the pause or a mute would drop is not marked as sent, so it still comes once they end while the
    /// agent keeps waiting.</summary>
    internal void EvaluateWaitingAgents(DateTimeOffset now)
    {
        _waitingAgentSent.RemoveWhere(sent => now - sent.WaitingSince > TimeSpan.FromHours(24));
        foreach (var tile in Tiles)
        {
            if (tile.IsHidden || !tile.SupportsAttention || tile.ActiveWaitSince is not { } since || now - since < WaitingAgentNotification.MinWait)
                continue;

            var providerSettings = GetOrCreateProviderSettings(tile.ProviderId);
            if (!providerSettings.NotifyWaitingEnabled || !providerSettings.NotificationsEnabled
                || _waitingAgentSent.Contains((tile.ProviderId, since)) || !IsAlertAllowed(tile.ProviderId))
                continue;

            _waitingAgentSent.Add((tile.ProviderId, since));
            WaitingAgentRaised?.Invoke(new WaitingAgentNotification(tile.ProviderId, tile.NotificationName, since));
        }
    }
}
