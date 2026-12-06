using AiUsage.Models;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class NotificationPresetsTests
{
    private static AppSettings WithAccounts() => new()
    {
        Providers =
        {
            ["claude"] = new ProviderSettings(),
            ["claude#2"] = new ProviderSettings(),
            ["codex"] = new ProviderSettings(),
            ["copilot"] = new ProviderSettings(),
        },
    };

    [Theory]
    [InlineData(NotificationPreset.Essentials)]
    [InlineData(NotificationPreset.Normal)]
    [InlineData(NotificationPreset.All)]
    public void Applying_a_preset_is_detected_as_that_preset(NotificationPreset preset)
    {
        var settings = WithAccounts();

        NotificationPresets.Apply(preset, settings);

        Assert.Equal(preset, NotificationPresets.Detect(settings));
    }

    [Fact]
    public void Fresh_settings_are_the_normal_preset()
    {
        Assert.Equal(NotificationPreset.Normal, NotificationPresets.Detect(new AppSettings()));
        Assert.Equal(NotificationPreset.Normal, NotificationPresets.Detect(WithAccounts()));
    }

    [Fact]
    public void Essentials_keeps_only_the_limit_and_the_early_warning()
    {
        var settings = WithAccounts();

        NotificationPresets.Apply(NotificationPreset.Essentials, settings);

        Assert.True(settings.LimitReachedAlertEnabled);
        Assert.True(settings.ForecastAlertEnabled);
        Assert.False(settings.NotifyOnReset);
        Assert.False(settings.NotifyUnusedQuota);
        Assert.All(settings.Providers.Values, p => Assert.False(p.UnusedEarlyEnabled));
    }

    [Fact]
    public void Everything_turns_on_the_waiting_and_unusual_usage_notices_only_where_supported()
    {
        var settings = WithAccounts();

        NotificationPresets.Apply(NotificationPreset.All, settings);

        Assert.True(settings.Providers["claude"].NotifyWaitingEnabled);
        Assert.True(settings.Providers["claude#2"].NotifyWaitingEnabled);
        Assert.True(settings.Providers["claude#2"].NotifyUnusualUsage);
        Assert.True(settings.Providers["codex"].NotifyWaitingEnabled);
        Assert.True(settings.Providers["codex"].NotifyUnusualUsage);
        Assert.False(settings.Providers["copilot"].NotifyWaitingEnabled);
        Assert.False(settings.Providers["copilot"].NotifyUnusualUsage);
    }

    [Fact]
    public void Normal_switches_the_waiting_and_unusual_usage_notices_off_again()
    {
        var settings = WithAccounts();
        NotificationPresets.Apply(NotificationPreset.All, settings);

        NotificationPresets.Apply(NotificationPreset.Normal, settings);

        Assert.All(settings.Providers.Values, p => Assert.False(p.NotifyWaitingEnabled || p.NotifyUnusualUsage));
        Assert.Equal(NotificationPreset.Normal, NotificationPresets.Detect(settings));
    }

    [Fact]
    public void One_flipped_switch_is_custom()
    {
        var global = WithAccounts();
        global.NotifyOnReset = false;
        Assert.Equal(NotificationPreset.Custom, NotificationPresets.Detect(global));

        var perAccount = WithAccounts();
        NotificationPresets.Apply(NotificationPreset.All, perAccount);
        perAccount.Providers["claude#2"].NotifyUnusualUsage = false;
        Assert.Equal(NotificationPreset.Custom, NotificationPresets.Detect(perAccount));

        var early = WithAccounts();
        early.Providers["copilot"].UnusedEarlyEnabled = false;
        Assert.Equal(NotificationPreset.Custom, NotificationPresets.Detect(early));
    }

    [Fact]
    public void A_switch_the_provider_does_not_support_is_ignored_when_detecting()
    {
        var settings = WithAccounts();
        NotificationPresets.Apply(NotificationPreset.Normal, settings);

        settings.Providers["copilot"].NotifyWaitingEnabled = true;
        settings.Providers["copilot"].NotifyUnusualUsage = true;

        Assert.Equal(NotificationPreset.Normal, NotificationPresets.Detect(settings));
    }

    [Fact]
    public void Custom_changes_nothing_and_the_covered_rest_stays_as_it_was()
    {
        var settings = WithAccounts();
        settings.NotifyOnReset = false;
        settings.ForecastLeadMinutes = 60;
        settings.Providers["claude"].NotificationsEnabled = false;
        settings.Providers["claude"].UnusedEarlyDays = 5;

        NotificationPresets.Apply(NotificationPreset.Custom, settings);
        Assert.False(settings.NotifyOnReset);

        NotificationPresets.Apply(NotificationPreset.All, settings);
        Assert.Equal(60, settings.ForecastLeadMinutes);
        Assert.False(settings.Providers["claude"].NotificationsEnabled);
        Assert.Equal(5, settings.Providers["claude"].UnusedEarlyDays);
    }
}
