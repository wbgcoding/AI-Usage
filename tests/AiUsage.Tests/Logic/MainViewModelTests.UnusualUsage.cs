using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Stats;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

public partial class MainViewModelTests
{
    /// <summary>The start of the local hour <see cref="Now"/> falls in, so a few minutes added to it stay in that hour.</summary>
    private static DateTimeOffset UnusualHourStart()
    {
        var local = Now.ToLocalTime();
        return new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset);
    }

    /// <summary>A reading whose usual for the hour of <paramref name="at"/> is 1 M tokens on each of the 14 days
    /// before, with <paramref name="current"/> tokens used in the running hour.</summary>
    private static UnusualUsageReading UnusualReading(DateTimeOffset at, long current, int historyDays = 30)
    {
        var local = at.ToLocalTime();
        var today = DateOnly.FromDateTime(local.DateTime);
        var history = Enumerable.Range(1, UnusualUsageDetector.BaselineDays)
            .Select(d => new HourTokens(today.AddDays(-d), local.Hour, 1_000_000)).ToList();
        return new UnusualUsageReading(history, today.AddDays(-historyDays), current);
    }

    private (MainViewModel Vm, List<UnusualUsageNotification> Raised, AppSettings Settings, int[] Calls) BuildUnusualUsage(
        long current = 5_000_000, bool notifyUnusual = true, bool tileNotifications = true, bool quiet = false, int historyDays = 30)
    {
        var settings = SettingsWithVisibility(("codex", true), ("claude", false), ("gemini", false), ("copilot", false));
        settings.Providers["codex"].NotifyUnusualUsage = notifyUnusual;
        settings.Providers["codex"].NotificationsEnabled = tileNotifications;
        if (quiet)
        {
            settings.QuietHoursEnabled = true;
            settings.QuietHoursStart = "00:00";
            settings.QuietHoursEnd = "00:00";
        }

        var (vm, _, _) = Build(settings);
        vm.Tick(Now);
        var raised = new List<UnusualUsageNotification>();
        vm.UnusualUsageRaised += raised.Add;
        var calls = new int[1];
        vm.UnusualUsageQuery = (_, at) =>
        {
            calls[0]++;
            return UnusualReading(at, current, historyDays);
        };
        return (vm, raised, settings, calls);
    }

    [Fact]
    public async Task The_unusual_usage_notice_is_off_by_default_and_reads_nothing_then()
    {
        Assert.False(new ProviderSettings().NotifyUnusualUsage);
        var (vm, raised, _, calls) = BuildUnusualUsage(notifyUnusual: false);

        await vm.EvaluateUnusualUsage(UnusualHourStart().AddMinutes(1));

        Assert.Empty(raised);
        Assert.Equal(0, calls[0]);
    }

    [Fact]
    public async Task An_unusually_high_hour_is_announced_once_per_hour()
    {
        var (vm, raised, _, _) = BuildUnusualUsage();
        var start = UnusualHourStart();

        await vm.EvaluateUnusualUsage(start.AddMinutes(1));
        await vm.EvaluateUnusualUsage(start.AddMinutes(7));
        await vm.EvaluateUnusualUsage(start.AddMinutes(13));

        var notice = Assert.Single(raised);
        Assert.Equal("codex", notice.ProviderId);
        Assert.Equal(5.0, notice.Ratio);

        await vm.EvaluateUnusualUsage(start.AddHours(1).AddMinutes(1));
        Assert.Equal(2, raised.Count);
    }

    [Fact]
    public async Task The_ratio_in_the_text_is_rounded_down()
    {
        var (vm, raised, _, _) = BuildUnusualUsage(current: 5_900_000);

        await vm.EvaluateUnusualUsage(UnusualHourStart().AddMinutes(1));

        var text = Assert.Single(raised).Text();
        Assert.Contains("5", text);
        Assert.DoesNotContain("6", text);
    }

    [Fact]
    public async Task The_history_is_read_at_most_every_five_minutes()
    {
        var (vm, _, _, calls) = BuildUnusualUsage();
        var start = UnusualHourStart();

        await vm.EvaluateUnusualUsage(start.AddMinutes(1));
        await vm.EvaluateUnusualUsage(start.AddMinutes(2));
        await vm.EvaluateUnusualUsage(start.AddMinutes(5));
        Assert.Equal(1, calls[0]);

        await vm.EvaluateUnusualUsage(start.AddMinutes(6).AddSeconds(1));
        Assert.Equal(2, calls[0]);
    }

    [Fact]
    public async Task A_normal_hour_and_a_short_history_are_not_announced()
    {
        var (normal, normalRaised, _, _) = BuildUnusualUsage(current: 1_500_000);
        await normal.EvaluateUnusualUsage(UnusualHourStart().AddMinutes(1));
        Assert.Empty(normalRaised);

        var (young, youngRaised, _, _) = BuildUnusualUsage(historyDays: 10);
        await young.EvaluateUnusualUsage(UnusualHourStart().AddMinutes(1));
        Assert.Empty(youngRaised);
    }

    [Fact]
    public async Task A_tile_with_its_notifications_off_gets_no_unusual_usage_notice()
    {
        var (vm, raised, _, calls) = BuildUnusualUsage(tileNotifications: false);

        await vm.EvaluateUnusualUsage(UnusualHourStart().AddMinutes(1));

        Assert.Empty(raised);
        Assert.Equal(0, calls[0]);
    }

    [Fact]
    public async Task Quiet_hours_drop_the_unusual_usage_notice_and_it_still_comes_once_they_end()
    {
        var (vm, raised, settings, _) = BuildUnusualUsage(quiet: true);
        var start = UnusualHourStart();

        await vm.EvaluateUnusualUsage(start.AddMinutes(1));
        Assert.Empty(raised);

        settings.QuietHoursEnabled = false;
        await vm.EvaluateUnusualUsage(start.AddMinutes(7));
        Assert.Single(raised);
    }

    [Fact]
    public async Task A_muted_account_gets_no_unusual_usage_notice()
    {
        var (vm, raised, _, _) = BuildUnusualUsage();

        vm.MuteAlertsForToday("codex");
        await vm.EvaluateUnusualUsage(UnusualHourStart().AddMinutes(1));

        Assert.Empty(raised);
    }
}
