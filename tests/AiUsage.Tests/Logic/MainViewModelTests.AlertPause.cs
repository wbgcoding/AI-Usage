using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The tray's "pause notifications" submenu: no alert while it runs, reads and alert state
/// carry on, nothing arrives in a burst afterwards.</summary>
public partial class MainViewModelTests
{
    private static AppSettings AlertPauseSettings()
    {
        var settings = SettingsWithVisibility(("codex", true), ("claude", true), ("gemini", true), ("copilot", true));
        settings.DefaultThreshold = 10; // well under the fake providers' 42 %, so every read crosses it
        return settings;
    }

    [Fact]
    public void WhileNotificationsArePausedNoUsageAlertOfAnyKindIsForwarded()
    {
        var (vm, _, providers) = Build(AlertPauseSettings());
        var notifications = (NotificationService)ReadPrivateField(vm, "_notifications");
        var raised = new List<string>();
        vm.NotificationRaised += n => raised.Add($"{n.ProviderId}/threshold");
        vm.ResetRaised += n => raised.Add($"{n.ProviderId}/reset");
        vm.ForecastRaised += n => raised.Add($"{n.ProviderId}/forecast");
        vm.LimitReachedRaised += n => raised.Add($"{n.ProviderId}/limit");

        vm.PauseAlertsForAnHour();
        vm.Tick(Now);
        foreach (var (eventName, make) in AllAlertKinds())
            RaiseOn(notifications, eventName, make("codex"));

        Assert.True(providers.Single(provider => provider.Id == "codex").WasFetched); // reads keep going
        Assert.Empty(raised);
    }

    [Fact]
    public void AThresholdCrossedDuringThePauseIsNotShownAfterResume()
    {
        var (vm, _, _) = Build(AlertPauseSettings());
        var notifications = (NotificationService)ReadPrivateField(vm, "_notifications");
        var raised = new List<ThresholdNotification>();
        vm.NotificationRaised += raised.Add;

        vm.PauseAlertsForAnHour();
        vm.Tick(Now);
        vm.ResumeAlerts();
        // The next read with the same numbers, as the scheduler would deliver it after the pause.
        var window = new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300);
        notifications.Evaluate("codex", "codex", window, threshold: 10, enabled: true, notifyOnReset: false, DateTimeOffset.Now);
        vm.Tick(Now.AddSeconds(1));

        Assert.Null(vm.AlertsMutedUntil);
        Assert.Empty(raised);
    }

    [Fact]
    public void WithoutAPauseTheSameReadShowsTheThresholdAlert()
    {
        var (vm, _, _) = Build(AlertPauseSettings());
        var raised = new List<ThresholdNotification>();
        vm.NotificationRaised += raised.Add;

        vm.Tick(Now);

        Assert.Contains(raised, n => n.ProviderId == "codex");
    }

    [Fact]
    public void TheHourEntryPausesForAnHourSavesItAndRaisesTheChange()
    {
        var settings = AlertPauseSettings();
        var (vm, _, _) = Build(settings);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var before = DateTimeOffset.Now;

        vm.PauseAlertsForAnHour();

        Assert.NotNull(vm.AlertsMutedUntil);
        Assert.InRange(vm.AlertsMutedUntil!.Value - before, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));
        Assert.Equal(vm.AlertsMutedUntil, settings.AlertsMutedUntil);
        Assert.Contains(nameof(MainViewModel.AlertsMutedUntil), changed);

        vm.ResumeAlerts();

        Assert.Null(vm.AlertsMutedUntil);
        Assert.Null(settings.AlertsMutedUntil);
    }

    [Fact]
    public void TheTomorrowEntryPausesUntilTheNextLocalMidnight()
    {
        var (vm, _, _) = Build(AlertPauseSettings());

        vm.PauseAlertsUntilTomorrow();

        var until = vm.AlertsMutedUntil!.Value.ToLocalTime();
        Assert.Equal(TimeSpan.Zero, until.TimeOfDay);
        Assert.Equal(DateTime.Today.AddDays(1), until.Date);
    }

    [Fact]
    public void NextLocalMidnightIsTheStartOfTheFollowingLocalDay()
    {
        var evening = new DateTimeOffset(DateTime.Today.AddHours(23).AddMinutes(59));
        var justAfterMidnight = new DateTimeOffset(DateTime.Today.AddMinutes(1));

        Assert.Equal(DateTime.Today.AddDays(1), MainViewModel.NextLocalMidnight(evening).LocalDateTime);
        Assert.Equal(DateTime.Today.AddDays(1), MainViewModel.NextLocalMidnight(justAfterMidnight).LocalDateTime);
    }

    [Fact]
    public void APauseStoredBeforeARestartStillSilencesAlerts()
    {
        var settings = AlertPauseSettings();
        settings.AlertsMutedUntil = DateTimeOffset.Now.AddMinutes(30);
        var (vm, _, _) = Build(settings);
        var raised = new List<ThresholdNotification>();
        vm.NotificationRaised += raised.Add;

        vm.Tick(Now);

        Assert.NotNull(vm.AlertsMutedUntil);
        Assert.Empty(raised);
    }

    [Fact]
    public void AnEndedPauseClearsItselfOnTheNextTickAndAlertsComeBack()
    {
        var settings = AlertPauseSettings();
        settings.AlertsMutedUntil = DateTimeOffset.Now.AddMinutes(-1);
        var (vm, _, _) = Build(settings);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        var raised = new List<ThresholdNotification>();
        vm.NotificationRaised += raised.Add;

        vm.Tick(Now);

        Assert.Null(settings.AlertsMutedUntil);
        Assert.Contains(nameof(MainViewModel.AlertsMutedUntil), changed);
        Assert.Contains(raised, n => n.ProviderId == "codex");
    }

    [Fact]
    public void ResumingWithoutAPauseChangesNothing()
    {
        var (vm, _, _) = Build(AlertPauseSettings());
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.ResumeAlerts();

        Assert.DoesNotContain(nameof(MainViewModel.AlertsMutedUntil), changed);
    }
}
