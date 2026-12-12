using AiUsage.Models;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The freshness picker: the levels, custom values with their own interval pickers, and the
/// hint naming the real intervals.</summary>
public partial class SettingsViewModelTests
{
    [Theory]
    [InlineData(30, 2, "30 Sek.", "2 Min.")]
    [InlineData(60, 5, "1 Min.", "5 Min.")]
    [InlineData(300, 15, "5 Min.", "15 Min.")]
    [InlineData(90, 7, "1 Min. 30 Sek.", "7 Min.")]
    public void The_freshness_hint_names_the_real_intervals(int seconds, int minutes, string local, string online)
    {
        var (vm, _) = Build();

        vm.RefreshSeconds = seconds;
        vm.RemoteRefreshMinutes = minutes;

        // The abbreviated unit at the end carries the full stop: no "Min..".
        Assert.Equal($"Liest die Dateien auf diesem PC alle {local} und Onlinequellen höchstens alle {online}", vm.FreshnessHint);
    }

    [Theory]
    [InlineData(0, 30, 2)]
    [InlineData(1, 60, 5)]
    [InlineData(2, 300, 15)]
    public void Picking_a_freshness_level_sets_both_intervals(int level, int seconds, int minutes)
    {
        var (vm, settings) = Build(new AppSettings { RefreshSeconds = 45, RemoteRefreshMinutes = 9 });
        Assert.Equal(["Hoch", "Normal", "Sparsam", "Eigene Werte"], vm.FreshnessChoices.Select(c => c.Label));

        vm.SelectedFreshnessChoice = vm.FreshnessChoices[level];

        Assert.Equal(seconds, vm.RefreshSeconds);
        Assert.Equal(minutes, vm.RemoteRefreshMinutes);
        Assert.Equal(seconds, settings.RefreshSeconds);
        Assert.Equal(minutes, settings.RemoteRefreshMinutes);
        Assert.Equal(4, vm.FreshnessChoices.Count);
        Assert.Equal(level, vm.SelectedFreshnessChoice!.Value);
        Assert.False(vm.IsCustomFreshness);
    }

    [Fact]
    public void A_reset_onto_a_level_closes_the_custom_pickers()
    {
        var (vm, _) = Build(new AppSettings { RefreshSeconds = 45, RemoteRefreshMinutes = 9 });
        Assert.True(vm.IsCustomFreshness);

        vm.ResetToDefaults();

        Assert.False(vm.IsCustomFreshness);
        Assert.NotEqual(-1, vm.SelectedFreshnessChoice!.Value);
    }

    [Fact]
    public void Stored_values_of_no_level_show_custom_values_with_their_own_pickers()
    {
        var (vm, settings) = Build(new AppSettings { RefreshSeconds = 45, RemoteRefreshMinutes = 9 });

        Assert.Equal(4, vm.FreshnessChoices.Count);
        Assert.Equal(-1, vm.SelectedFreshnessChoice!.Value);
        Assert.True(vm.IsCustomFreshness);
        // A stored value the list does not offer gets its own row, selected.
        Assert.Equal(9, vm.SelectedOnlineRefreshChoice!.Value);
        Assert.Contains(vm.OnlineRefreshChoices, c => c.Value == 9);
        Assert.Equal(45, vm.SelectedLocalRefreshChoice!.Value);

        // A custom pick writes the interval through.
        vm.SelectedLocalRefreshChoice = vm.LocalRefreshChoices.Single(c => c.Value == 120);
        vm.SelectedOnlineRefreshChoice = vm.OnlineRefreshChoices.Single(c => c.Value == 30);
        Assert.Equal(120, settings.RefreshSeconds);
        Assert.Equal(30, settings.RemoteRefreshMinutes);
        Assert.DoesNotContain(vm.OnlineRefreshChoices, c => c.Value == 9);

        // Landing on a level's pair keeps the custom pickers open while custom is chosen.
        vm.SelectedLocalRefreshChoice = vm.LocalRefreshChoices.Single(c => c.Value == 60);
        vm.SelectedOnlineRefreshChoice = vm.OnlineRefreshChoices.Single(c => c.Value == 5);
        Assert.True(vm.IsCustomFreshness);
        Assert.Equal(-1, vm.SelectedFreshnessChoice!.Value);

        // Picking a level closes them.
        vm.SelectedFreshnessChoice = vm.FreshnessChoices[2];
        Assert.False(vm.IsCustomFreshness);
        Assert.Equal(300, settings.RefreshSeconds);
    }

    [Fact]
    public void Picking_custom_values_on_a_level_opens_the_pickers_and_keeps_the_intervals()
    {
        var (vm, settings) = Build(new AppSettings { RefreshSeconds = 60, RemoteRefreshMinutes = 5 });
        Assert.False(vm.IsCustomFreshness);
        Assert.Equal(1, vm.SelectedFreshnessChoice!.Value);

        vm.SelectedFreshnessChoice = vm.FreshnessChoices[3];

        Assert.True(vm.IsCustomFreshness);
        Assert.Equal(-1, vm.SelectedFreshnessChoice!.Value);
        Assert.Equal(60, settings.RefreshSeconds);
        Assert.Equal(5, settings.RemoteRefreshMinutes);
        Assert.Equal(60, vm.SelectedLocalRefreshChoice!.Value);
        Assert.Equal(5, vm.SelectedOnlineRefreshChoice!.Value);
    }
}

public partial class SettingsViewModelTests
{
    [Fact]
    public void The_hidden_refresh_defaults_to_ten_minutes_with_the_offered_steps()
    {
        var (vm, settings) = Build();

        Assert.Equal(10, vm.HiddenRefreshMinutes);
        Assert.Equal(10, settings.HiddenRefreshMinutes);
        Assert.Equal(["Wie wenn sichtbar", "5 Min.", "10 Min.", "15 Min.", "30 Min."], vm.HiddenRefreshChoices.Select(c => c.Label));
        Assert.Equal(10, vm.SelectedHiddenRefreshChoice!.Value);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(30)]
    public void Picking_a_hidden_refresh_choice_is_saved(int minutes)
    {
        var (vm, settings) = Build();

        vm.SelectedHiddenRefreshChoice = vm.HiddenRefreshChoices.Single(c => c.Value == minutes);

        Assert.Equal(minutes, vm.HiddenRefreshMinutes);
        Assert.Equal(minutes, settings.HiddenRefreshMinutes);
        Assert.Equal(minutes, vm.SelectedHiddenRefreshChoice!.Value);
    }

    [Fact]
    public void A_hidden_refresh_value_that_is_not_offered_falls_back_to_the_default()
    {
        var (vm, settings) = Build();

        vm.HiddenRefreshMinutes = 7;

        Assert.Equal(10, vm.HiddenRefreshMinutes);
        Assert.Equal(10, settings.HiddenRefreshMinutes);
    }

    [Fact]
    public void A_stored_hidden_refresh_value_is_shown_selected()
    {
        var (vm, _) = Build(new AppSettings { HiddenRefreshMinutes = 30 });

        Assert.Equal(30, vm.SelectedHiddenRefreshChoice!.Value);
    }
}
