namespace AiUsage.Services;

/// <summary>An agent has been waiting for the user's answer long enough to be worth a notice. One per
/// wait phase: <paramref name="WaitingSince"/> names the phase, a new wait carries a new one.</summary>
public sealed record WaitingAgentNotification(string ProviderId, string ProviderName, DateTimeOffset WaitingSince)
{
    /// <summary>How long an agent must have waited before the notice comes.</summary>
    public static readonly TimeSpan MinWait = TimeSpan.FromMinutes(2);

    public string Text() => LocalizationService.Instance.Format("Notify.WaitingAgent", ProviderName);
}
