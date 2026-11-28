using AiUsage.Models;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The own-threshold list: its rows, the accounts and windows each row offers, and how the
/// rows are written into the settings.</summary>
public partial class SettingsViewModelTests
{
    [Fact]
    public void ThresholdBelow50ClampsTo50AndWritesTheOwnThresholdIntoTheSettings()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.FiveHour);

        row.Percent = 40;

        Assert.Equal(50, row.Percent);
        var own = Assert.Single(settings.Providers["claude"].ThresholdOverrides);
        Assert.Equal((WindowKind.FiveHour, 50.0), (own.KindValue, own.Percent));
    }

    [Fact]
    public void TwoClaudeAccountsGetTwoDifferentAgentNames()
    {
        var providers = new List<FakeProvider> { new("claude"), new("claude", accountKey: "claude#2") };
        var (vm, _) = Build(providers: providers);

        var first = vm.AgentChoices.Single(c => c.Value == "claude");
        var second = vm.AgentChoices.Single(c => c.Value == "claude#2");

        Assert.NotEqual(first.Label, second.Label);
    }

    [Fact]
    public void ANewWindowHasNoOwnThresholdsAndBothNotificationSwitchesOn()
    {
        var (vm, settings) = Build();

        Assert.Empty(vm.OverrideRows);
        Assert.True(vm.HasNoOverrides);
        Assert.True(settings.Providers["claude"].NotificationsEnabled);
        Assert.True(settings.Providers["claude"].NotifyOnResetEnabled);
    }

    [Fact]
    public void TheAddButtonAddsARowAtThatWindowsCurrentDefaultForTheFirstAccountsFirstFreeWindow()
    {
        var (vm, settings) = Build();
        vm.DefaultThreshold = 72;
        vm.DefaultThresholdWeekly = 64;
        var first = vm.Main.Tiles.First(t => !t.IsHidden).ProviderId;

        vm.AddThresholdOverrideCommand.Execute(null);
        vm.AddThresholdOverrideCommand.Execute(null);

        Assert.False(vm.HasNoOverrides);
        Assert.Equal(
            [(first, OverrideWindow.FiveHour), (first, OverrideWindow.Weekly)],
            vm.OverrideRows.Select(r => (r.AgentId, r.Window)).ToList());
        Assert.Equal([(72.0, true), (64.0, true)], vm.OverrideRows.Select(r => (r.Percent, r.Enabled)).ToList());
        Assert.Equal(
            [(WindowKind.FiveHour, 72.0), (WindowKind.Weekly, 64.0)],
            settings.Providers[first].ThresholdOverrides.Select(own => (own.KindValue, own.Percent)).ToList());
    }

    [Fact]
    public void RemovingARowDropsItsOwnThresholdFromTheSettings()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.Weekly);
        Assert.Single(settings.Providers["claude"].ThresholdOverrides);

        row.RemoveCommand.Execute(null);

        Assert.Empty(vm.OverrideRows);
        Assert.True(vm.HasNoOverrides);
        Assert.Empty(settings.Providers["claude"].ThresholdOverrides);
    }

    // Two accounts the person gave the same own name still read apart: the login comes first.
    [Fact]
    public void AnAgentChoiceNamesTheAccountsLoginRatherThanItsOwnName()
    {
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";
        var (vm, _) = Build(settings, providers: [new("codex"), new("claude"), new("claude", "claude#2"), new("gemini"), new("copilot")]);
        var tile = vm.Main.Tiles.Single(t => t.ProviderId == "claude#2");
        tile.AccountName = "Work";

        tile.Apply(
            new ProviderSnapshot("claude#2", [], null, SourceKind.None, Now, null, ProviderStatus.NoLocalData, null) with { AccountLabel = "user@example" }, Now);

        Assert.Equal(tile.AccountChoiceText, vm.AgentChoices.Single(c => c.Value == "claude#2").Label);
        Assert.Contains("user@example", tile.AccountChoiceText, StringComparison.Ordinal);
    }

    // Each account and window pair has at most one row: a pair another row holds is not offered.
    [Fact]
    public void ARowsWindowListLeavesOutTheWindowsItsAccountHasAnotherRowFor()
    {
        var (vm, settings) = Build();
        var first = AddOwnRow(vm, "claude", OverrideWindow.Weekly);
        first.Percent = 60;
        var second = AddOwnRow(vm, "claude", OverrideWindow.FiveHour);

        Assert.DoesNotContain(second.Windows, w => w.Value == OverrideWindow.Weekly);
        Assert.DoesNotContain(first.Windows, w => w.Value == OverrideWindow.FiveHour);
        Assert.Contains(first.Windows, w => w.Value == OverrideWindow.Weekly);
        Assert.Equal(2, settings.Providers["claude"].ThresholdOverrides.Count);

        second.RemoveCommand.Execute(null);

        Assert.Contains(first.Windows, w => w.Value == OverrideWindow.FiveHour);
    }

    [Fact]
    public void AnAccountWithARowForEveryWindowIsNotOfferedToAnotherRow()
    {
        var (vm, _) = Build();
        foreach (var window in Enum.GetValues<OverrideWindow>())
            AddOwnRow(vm, "claude", window);
        var other = AddOwnRow(vm, "codex", OverrideWindow.FiveHour);

        Assert.DoesNotContain(other.Agents, a => a.Value == "claude");
        Assert.All(vm.OverrideRows.Where(r => r.AgentId == "claude"), r => Assert.Contains(r.Agents, a => a.Value == "claude"));
    }

    // Picking another account for a row whose window that account already uses moves the row to the
    // account's first free window instead of making a second row for the same pair.
    [Fact]
    public void PickingAnAccountThatUsesTheRowsWindowMovesTheRowToAFreeWindow()
    {
        var (vm, settings) = Build();
        AddOwnRow(vm, "claude", OverrideWindow.FiveHour).Percent = 60;
        var row = AddOwnRow(vm, "codex", OverrideWindow.FiveHour);
        row.Percent = 70;

        row.SelectedAgent = vm.AgentChoices.Single(c => c.Value == "claude");

        Assert.Equal(OverrideWindow.Weekly, row.Window);
        Assert.Contains(row.Windows, w => w.Value == OverrideWindow.Weekly);
        Assert.Equal(
            [(WindowKind.FiveHour, 60.0), (WindowKind.Weekly, 70.0)],
            settings.Providers["claude"].ThresholdOverrides.Select(o => (o.KindValue, o.Percent)).ToList());
    }

    [Fact]
    public void EachWindowChoiceStoresItsOwnWindowKind()
    {
        var (vm, settings) = Build();
        AddOwnRow(vm, "claude", OverrideWindow.FiveHour).Percent = 61;
        AddOwnRow(vm, "claude", OverrideWindow.Weekly).Percent = 62;
        AddOwnRow(vm, "claude", OverrideWindow.Other).Percent = 63;

        var stored = settings.Providers["claude"].ThresholdOverrides.ToDictionary(o => o.KindValue!.Value, o => o.Percent);

        Assert.Equal(
            new Dictionary<WindowKind, double> { [WindowKind.FiveHour] = 61, [WindowKind.Weekly] = 62, [WindowKind.Other] = 63 }, stored);
    }

    [Fact]
    public void ChangingARowsWindowAwayFromAllWindowsTurnsTheNotificationSwitchesBackOn()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.AllWindows);
        row.NotificationsEnabled = false;
        row.NotifyOnResetEnabled = false;
        Assert.False(settings.Providers["claude"].NotificationsEnabled);

        row.SelectedWindow = row.Windows.Single(w => w.Value == OverrideWindow.Weekly);

        Assert.True(settings.Providers["claude"].NotificationsEnabled);
        Assert.True(settings.Providers["claude"].NotifyOnResetEnabled);
        Assert.Single(settings.Providers["claude"].ThresholdOverrides);
    }

    [Fact]
    public void AnAccountWhoseNotificationsAreOffInTheSettingsShowsAnAllWindowsRow()
    {
        var settings = new AppSettings();
        settings.Providers["claude"].NotificationsEnabled = false;
        settings.Providers["codex"].NotifyOnResetEnabled = false;
        settings.Providers["codex"].ThresholdOverrides = [new ThresholdOverride { Kind = nameof(WindowKind.Weekly), Percent = 55 }];

        var (vm, _) = Build(settings);

        Assert.Equal(3, vm.OverrideRows.Count);
        var claude = vm.OverrideRows.Single(r => r.AgentId == "claude");
        Assert.Equal((OverrideWindow.AllWindows, false, true), (claude.Window, claude.NotificationsEnabled, claude.NotifyOnResetEnabled));
        var codexAll = vm.OverrideRows.Single(r => r.AgentId == "codex" && r.IsAllWindows);
        Assert.Equal((true, false), (codexAll.NotificationsEnabled, codexAll.NotifyOnResetEnabled));
        Assert.Equal(55, vm.OverrideRows.Single(r => r.AgentId == "codex" && r.Window == OverrideWindow.Weekly).Percent);
    }

    [Fact]
    public void TurningARowsNotificationSwitchOffWritesTheSharedProviderSettings()
    {
        var (vm, settings) = Build();
        var row = AddOwnRow(vm, "claude", OverrideWindow.AllWindows);

        row.NotificationsEnabled = false;
        row.NotifyOnResetEnabled = false;

        Assert.False(settings.Providers["claude"].NotificationsEnabled);
        Assert.False(settings.Providers["claude"].NotifyOnResetEnabled);

        row.RemoveCommand.Execute(null);

        Assert.True(settings.Providers["claude"].NotificationsEnabled);
        Assert.True(settings.Providers["claude"].NotifyOnResetEnabled);
    }
}
