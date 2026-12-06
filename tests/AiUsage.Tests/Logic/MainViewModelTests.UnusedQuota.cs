using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

public partial class MainViewModelTests
{
    private static ProviderSnapshot WeeklySnapshot(double used, DateTimeOffset resetsAt, WindowKind kind = WindowKind.Weekly) =>
        new("codex", [new UsageWindow(kind == WindowKind.Weekly ? "Window_Weekly" : "Window_FiveHour", kind, used, resetsAt, 10080)],
            "Plus", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null);

    /// <summary>A view model whose codex tile shows one window of <paramref name="kind"/> that is
    /// <paramref name="used"/> percent used and resets <paramref name="untilReset"/> after <see cref="Now"/>.
    /// The hidden accounts sit there on purpose: only a shown tile may be announced.</summary>
    private (MainViewModel Vm, List<UnusedQuotaNotification> Raised, AppSettings Settings) BuildUnusedQuota(
        double used, TimeSpan untilReset, WindowKind kind = WindowKind.Weekly, bool notifyUnusedQuota = true,
        bool earlyEnabled = true, int earlyDays = 2, bool tileNotifications = true, bool quiet = false)
    {
        var settings = SettingsWithVisibility(("codex", true), ("claude", false), ("gemini", false), ("copilot", false));
        settings.NotifyUnusedQuota = notifyUnusedQuota;
        settings.Providers["codex"].NotificationsEnabled = tileNotifications;
        settings.Providers["codex"].UnusedEarlyEnabled = earlyEnabled;
        settings.Providers["codex"].UnusedEarlyDays = earlyDays;
        if (quiet)
        {
            settings.QuietHoursEnabled = true;
            settings.QuietHoursStart = "00:00";
            settings.QuietHoursEnd = "00:00";
        }

        var (vm, _, _) = Build(settings);
        var raised = new List<UnusedQuotaNotification>();
        vm.UnusedQuotaRaised += raised.Add;
        vm.Tick(Now);
        vm.Tiles.Single(t => t.ProviderId == "codex").Apply(WeeklySnapshot(used, Now + untilReset, kind), Now);
        return (vm, raised, settings);
    }

    [Fact]
    public void A_weekly_window_eleven_hours_before_its_reset_with_most_of_it_unused_is_announced_once()
    {
        var (vm, raised, _) = BuildUnusedQuota(55, TimeSpan.FromHours(11), earlyEnabled: false);

        vm.EvaluateUnusedQuota(Now);
        vm.EvaluateUnusedQuota(Now.AddSeconds(1));
        vm.EvaluateUnusedQuota(Now.AddMinutes(30));

        var notice = Assert.Single(raised);
        Assert.Equal("codex", notice.ProviderId);
        Assert.False(notice.Early);
        Assert.Equal(45, notice.FreePercent);
        Assert.Contains("45", notice.Text(Now));
    }

    [Fact]
    public void A_weekly_window_thirteen_hours_before_its_reset_is_not_announced_yet_by_the_short_notice()
    {
        var (vm, raised, _) = BuildUnusedQuota(55, TimeSpan.FromHours(13), earlyEnabled: false);

        vm.EvaluateUnusedQuota(Now);
        Assert.Empty(raised);

        vm.EvaluateUnusedQuota(Now.AddHours(1.5));
        Assert.Single(raised);
    }

    [Fact]
    public void A_weekly_window_with_less_than_forty_percent_unused_is_not_announced()
    {
        var (vm, raised, _) = BuildUnusedQuota(65, TimeSpan.FromHours(11));

        vm.EvaluateUnusedQuota(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void A_five_hour_window_is_never_announced()
    {
        var (vm, raised, _) = BuildUnusedQuota(10, TimeSpan.FromHours(5), WindowKind.FiveHour);

        vm.EvaluateUnusedQuota(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void A_reset_time_that_wobbles_by_seconds_between_reads_is_still_announced_once()
    {
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromHours(11), earlyEnabled: false);
        vm.EvaluateUnusedQuota(Now);

        vm.Tiles.Single(t => t.ProviderId == "codex").Apply(WeeklySnapshot(40, Now.AddHours(11).AddSeconds(3)), Now);
        vm.EvaluateUnusedQuota(Now.AddMinutes(1));

        Assert.Single(raised);
    }

    [Fact]
    public void The_next_reset_of_the_same_window_is_announced_again()
    {
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromHours(11), earlyEnabled: false);
        vm.EvaluateUnusedQuota(Now);

        // The provider reports the following reset a week later; the old one is long gone.
        var later = Now.AddHours(11).AddMinutes(30);
        vm.Tiles.Single(t => t.ProviderId == "codex").Apply(WeeklySnapshot(30, Now.AddDays(7).AddHours(11)), later);
        vm.EvaluateUnusedQuota(Now.AddDays(7));

        Assert.Equal(2, raised.Count);
    }

    [Fact]
    public void With_the_switch_off_the_short_notice_stays_silent_but_the_early_one_still_comes()
    {
        var (shortVm, shortRaised, _) = BuildUnusedQuota(40, TimeSpan.FromHours(11), notifyUnusedQuota: false);
        shortVm.EvaluateUnusedQuota(Now);
        Assert.Empty(shortRaised);

        var (earlyVm, earlyRaised, _) = BuildUnusedQuota(40, TimeSpan.FromDays(1.9), notifyUnusedQuota: false);
        earlyVm.EvaluateUnusedQuota(Now);
        Assert.True(Assert.Single(earlyRaised).Early);
    }

    [Fact]
    public void The_early_notice_comes_when_the_pace_projects_to_seventy_percent_or_less()
    {
        // 1.9 days left: 0.7286 of the week is gone, 40 % used projects to 54.9 %.
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromDays(1.9));

        vm.EvaluateUnusedQuota(Now);
        vm.EvaluateUnusedQuota(Now.AddMinutes(10));

        var notice = Assert.Single(raised);
        Assert.True(notice.Early);
        Assert.Equal(55, notice.ProjectedPercent);
        Assert.Contains("55", notice.Text(Now));
    }

    [Fact]
    public void The_early_notice_stays_silent_when_the_pace_projects_above_seventy_percent()
    {
        // 60 % used at 1.9 days left projects to 82.4 %.
        var (vm, raised, _) = BuildUnusedQuota(60, TimeSpan.FromDays(1.9));

        vm.EvaluateUnusedQuota(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void The_early_notice_respects_the_days_of_the_account()
    {
        var (oneDay, oneDayRaised, _) = BuildUnusedQuota(40, TimeSpan.FromDays(1.9), earlyDays: 1);
        oneDay.EvaluateUnusedQuota(Now);
        Assert.Empty(oneDayRaised);

        var (closer, closerRaised, _) = BuildUnusedQuota(40, TimeSpan.FromDays(0.9), earlyDays: 1);
        closer.EvaluateUnusedQuota(Now);
        Assert.Single(closerRaised);

        var (twoDays, twoDaysRaised, _) = BuildUnusedQuota(5, TimeSpan.FromDays(5.5));
        twoDays.EvaluateUnusedQuota(Now);
        Assert.Empty(twoDaysRaised);

        var (sixDays, sixDaysRaised, _) = BuildUnusedQuota(5, TimeSpan.FromDays(5.5), earlyDays: 6);
        sixDays.EvaluateUnusedQuota(Now);
        Assert.True(Assert.Single(sixDaysRaised).Early);
    }

    [Fact]
    public void An_account_with_the_early_notice_off_gets_no_early_notice()
    {
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromDays(1.9), earlyEnabled: false);

        vm.EvaluateUnusedQuota(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void Both_notices_of_one_reset_come_once_each()
    {
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromDays(1.9));

        vm.EvaluateUnusedQuota(Now);
        vm.Tiles.Single(t => t.ProviderId == "codex").Apply(WeeklySnapshot(45, Now.AddDays(1.9)), Now);
        vm.EvaluateUnusedQuota(Now.AddDays(1.9).AddHours(-11));
        vm.EvaluateUnusedQuota(Now.AddDays(1.9).AddHours(-10));

        Assert.Equal([true, false], raised.Select(n => n.Early));
    }

    [Fact]
    public void A_tile_with_its_notifications_off_is_not_announced()
    {
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromHours(11), tileNotifications: false);

        vm.EvaluateUnusedQuota(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void Quiet_hours_drop_the_notice_and_it_still_comes_once_they_end()
    {
        var (vm, raised, settings) = BuildUnusedQuota(40, TimeSpan.FromHours(11), quiet: true);

        vm.EvaluateUnusedQuota(Now);
        Assert.Empty(raised);

        settings.QuietHoursEnabled = false;
        vm.EvaluateUnusedQuota(Now.AddMinutes(5));
        Assert.Single(raised);
    }

    [Fact]
    public void A_muted_account_gets_no_notice()
    {
        var (vm, raised, _) = BuildUnusedQuota(40, TimeSpan.FromHours(11));

        vm.MuteAlertsForToday("codex");
        vm.EvaluateUnusedQuota(Now);

        Assert.Empty(raised);
    }
}
