namespace AiUsage.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>How long the tray's "for 1 hour" notification pause lasts.</summary>
    internal static readonly TimeSpan AlertPauseDuration = TimeSpan.FromHours(1);

    /// <summary>Until when every usage alert stays silent (tray "pause notifications"), or null when no
    /// pause runs. Reads keep going and the alert state keeps advancing while it runs, so an alert that
    /// fell into the pause never arrives afterwards. Survives a restart; clears itself once the time
    /// passes (see <see cref="Tick"/>).</summary>
    public DateTimeOffset? AlertsMutedUntil =>
        _settings.AlertsMutedUntil is { } until && until > DateTimeOffset.Now ? until : null;

    /// <summary>The tray's "for 1 hour" entry.</summary>
    public void PauseAlertsForAnHour() => PauseAlertsUntil(DateTimeOffset.Now + AlertPauseDuration);

    /// <summary>The tray's "until tomorrow" entry: silent until the next local midnight.</summary>
    public void PauseAlertsUntilTomorrow() => PauseAlertsUntil(NextLocalMidnight(DateTimeOffset.Now));

    /// <summary>The tray's "resume notifications" entry; does nothing when no pause runs.</summary>
    public void ResumeAlerts()
    {
        if (_settings.AlertsMutedUntil is null)
            return;
        _settings.AlertsMutedUntil = null;
        _settingsStore.RequestSave(_settings);
        OnPropertyChanged(nameof(AlertsMutedUntil));
    }

    internal void PauseAlertsUntil(DateTimeOffset until)
    {
        _settings.AlertsMutedUntil = until;
        _settingsStore.RequestSave(_settings);
        OnPropertyChanged(nameof(AlertsMutedUntil));
    }

    /// <summary>The start of the next local day after <paramref name="now"/>, with the offset that
    /// applies at that moment (a daylight saving switch in between is taken into account).</summary>
    internal static DateTimeOffset NextLocalMidnight(DateTimeOffset now)
    {
        var midnight = now.LocalDateTime.Date.AddDays(1);
        return new DateTimeOffset(midnight, TimeZoneInfo.Local.GetUtcOffset(midnight));
    }

    private bool AreAlertsPaused(DateTimeOffset now) => _settings.AlertsMutedUntil is { } until && now < until;

    // Called from Tick: a pause whose time is up is dropped from the settings, and the tray entry
    // switches back from "resume" to the plain choices.
    private void ClearEndedAlertPause(DateTimeOffset now)
    {
        if (_settings.AlertsMutedUntil is { } until && now >= until)
            ResumeAlerts();
    }
}
