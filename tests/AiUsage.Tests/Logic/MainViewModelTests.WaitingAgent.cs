using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

public partial class MainViewModelTests
{
    private static ProviderSnapshot WaitingSnapshot(DateTimeOffset? since) =>
        new("codex", [], "Plus", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null,
            IsWaitingForUser: since is not null, WaitingSince: since);

    /// <summary>A view model whose codex tile shows an agent that has been waiting since
    /// <paramref name="since"/> (null: nobody waits).</summary>
    private (MainViewModel Vm, List<WaitingAgentNotification> Raised, AppSettings Settings) BuildWaitingAgent(
        DateTimeOffset? since, bool notifyWaiting = true, bool tileNotifications = true, bool attentionDisabled = false,
        bool quiet = false)
    {
        var settings = SettingsWithVisibility(("codex", true), ("claude", false), ("gemini", false), ("copilot", false));
        settings.Providers["codex"].NotifyWaitingEnabled = notifyWaiting;
        settings.Providers["codex"].NotificationsEnabled = tileNotifications;
        settings.Providers["codex"].AttentionDisabled = attentionDisabled;
        if (quiet)
        {
            settings.QuietHoursEnabled = true;
            settings.QuietHoursStart = "00:00";
            settings.QuietHoursEnd = "00:00";
        }

        var (vm, _, _) = Build(settings);
        var raised = new List<WaitingAgentNotification>();
        vm.WaitingAgentRaised += raised.Add;
        vm.Tick(Now);
        vm.Tiles.Single(t => t.ProviderId == "codex").Apply(WaitingSnapshot(since), Now);
        return (vm, raised, settings);
    }

    [Fact]
    public void An_agent_that_waits_less_than_two_minutes_is_not_announced()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddSeconds(-90));

        vm.EvaluateWaitingAgents(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void An_agent_that_waits_two_minutes_is_announced_once()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddSeconds(-90));

        vm.EvaluateWaitingAgents(Now.AddSeconds(30));
        vm.EvaluateWaitingAgents(Now.AddSeconds(31));
        vm.EvaluateWaitingAgents(Now.AddMinutes(10));

        var notice = Assert.Single(raised);
        Assert.Equal("codex", notice.ProviderId);
        Assert.StartsWith(notice.ProviderName, notice.Text());
    }

    [Fact]
    public void A_new_wait_phase_is_announced_again()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddMinutes(-3));
        vm.EvaluateWaitingAgents(Now);

        var tile = vm.Tiles.Single(t => t.ProviderId == "codex");
        tile.Apply(WaitingSnapshot(null), Now.AddMinutes(1));
        tile.Apply(WaitingSnapshot(Now.AddMinutes(5)), Now.AddMinutes(8));
        vm.EvaluateWaitingAgents(Now.AddMinutes(8));

        Assert.Equal(2, raised.Count);
        Assert.NotEqual(raised[0].WaitingSince, raised[1].WaitingSince);
    }

    [Fact]
    public void An_account_with_the_waiting_notice_off_is_never_announced_and_off_is_the_default()
    {
        Assert.False(new ProviderSettings().NotifyWaitingEnabled);
        var (vm, raised, _) = BuildWaitingAgent(Now.AddMinutes(-5), notifyWaiting: false);

        vm.EvaluateWaitingAgents(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void A_wait_the_user_dismissed_is_not_announced()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddMinutes(-5));

        vm.Tiles.Single(t => t.ProviderId == "codex").DismissWaitingCommand.Execute(null);
        vm.EvaluateWaitingAgents(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void A_tile_with_its_notifications_off_gets_no_waiting_notice()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddMinutes(-5), tileNotifications: false);

        vm.EvaluateWaitingAgents(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void The_notice_works_with_the_waiting_mark_switched_off()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddMinutes(-5), attentionDisabled: true);

        Assert.False(vm.Tiles.Single(t => t.ProviderId == "codex").IsWaitingForUser);
        vm.EvaluateWaitingAgents(Now);

        Assert.Single(raised);
    }

    [Fact]
    public void Quiet_hours_drop_the_waiting_notice_and_it_still_comes_once_they_end()
    {
        var (vm, raised, settings) = BuildWaitingAgent(Now.AddMinutes(-5), quiet: true);

        vm.EvaluateWaitingAgents(Now);
        Assert.Empty(raised);

        settings.QuietHoursEnabled = false;
        vm.EvaluateWaitingAgents(Now.AddMinutes(5));
        Assert.Single(raised);
    }

    [Fact]
    public void A_muted_account_gets_no_waiting_notice()
    {
        var (vm, raised, _) = BuildWaitingAgent(Now.AddMinutes(-5));

        vm.MuteAlertsForToday("codex");
        vm.EvaluateWaitingAgents(Now);

        Assert.Empty(raised);
    }

    [Fact]
    public void Nobody_waiting_raises_nothing()
    {
        var (vm, raised, _) = BuildWaitingAgent(null);

        vm.EvaluateWaitingAgents(Now.AddHours(1));

        Assert.Empty(raised);
    }
}
