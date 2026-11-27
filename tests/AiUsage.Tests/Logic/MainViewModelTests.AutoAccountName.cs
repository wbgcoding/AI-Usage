using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>An account added in Settings is named after the plan of its first read; a second one on
/// the same plan gets a number, and a name the person gave is never replaced.</summary>
public partial class MainViewModelTests
{
    private static readonly string MaxPlan = PlanTier.Normalize("Max")!;

    private MainViewModel WithAddedAccounts(AppSettings settings, int count)
    {
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings,
            [new FakeAccountProvider("claude")], new HistoryStore(TempDirectory(), () => Now));
        vm.CreateWebAccount = key => (new FakeAccountProvider(key), new GatedRunner());
        for (var i = 0; i < count; i++)
            vm.AddAccountCommand.Execute("claude");
        return vm;
    }

    private static ProviderSnapshot PlanRead(string accountKey, string? plan) => new(
        accountKey, [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 10, Now.AddHours(2), 300)],
        plan, SourceKind.WebSession, Now, Now, ProviderStatus.Ok, null);

    private static List<string> AddedKeys(AppSettings settings) =>
        settings.Accounts.Keys.Where(key => key != "claude").Order(StringComparer.Ordinal).ToList();

    private static ProviderTileViewModel TileOf(MainViewModel vm, string accountKey) =>
        vm.Tiles.Single(tile => tile.ProviderId == accountKey);

    [Fact]
    public void A_new_account_is_named_after_the_plan_of_its_first_read()
    {
        var settings = new AppSettings();
        var vm = WithAddedAccounts(settings, 1);
        var key = AddedKeys(settings).Single();
        Assert.True(settings.Providers[key].AccountNameIsAuto);

        vm.OnSnapshotReady(PlanRead(key, null));
        Assert.Equal("", TileOf(vm, key).AccountName);
        vm.OnSnapshotReady(PlanRead(key, "Max"));

        Assert.Equal(MaxPlan, TileOf(vm, key).AccountName);
        Assert.Equal(MaxPlan, settings.Providers[key].AccountName);
        Assert.True(settings.Providers[key].AccountNameIsAuto);
        // The first account is no new one: it keeps showing the provider name alone.
        vm.OnSnapshotReady(PlanRead("claude", "Max"));
        Assert.Equal("", TileOf(vm, "claude").AccountName);
    }

    [Fact]
    public void A_second_new_account_on_the_same_plan_gets_a_number()
    {
        var settings = new AppSettings();
        var vm = WithAddedAccounts(settings, 2);
        var keys = AddedKeys(settings);

        foreach (var key in keys)
            vm.OnSnapshotReady(PlanRead(key, "Max"));

        Assert.Equal([MaxPlan, $"{MaxPlan} 2"], keys.Select(key => TileOf(vm, key).AccountName));
        // A later read names nothing again.
        vm.OnSnapshotReady(PlanRead(keys[1], "Pro"));
        Assert.Equal($"{MaxPlan} 2", TileOf(vm, keys[1]).AccountName);
    }

    [Fact]
    public void A_name_the_person_gave_is_never_replaced()
    {
        var settings = new AppSettings();
        var vm = WithAddedAccounts(settings, 2);
        var keys = AddedKeys(settings);
        TileOf(vm, keys[0]).AccountName = "Work";
        vm.OnSnapshotReady(PlanRead(keys[1], "Max"));
        // Cleared again: still the person's choice.
        TileOf(vm, keys[1]).AccountName = "";

        vm.OnSnapshotReady(PlanRead(keys[0], "Max"));
        vm.OnSnapshotReady(PlanRead(keys[1], "Max"));

        Assert.Equal("Work", TileOf(vm, keys[0]).AccountName);
        Assert.Equal("", TileOf(vm, keys[1]).AccountName);
        Assert.False(settings.Providers[keys[0]].AccountNameIsAuto);
        Assert.False(settings.Providers[keys[1]].AccountNameIsAuto);
    }

    [Theory]
    [InlineData("Max", new string[0], "Max")]
    [InlineData("Max", new[] { "max" }, "Max 2")]
    [InlineData("Max", new[] { "Max", "Max 2", "" }, "Max 3")]
    [InlineData("Enterprise Team Plan Extra", new[] { "Enterprise Team Plan Ext" }, "Enterprise Team Plan E 2")]
    public void The_auto_name_avoids_the_names_already_taken(string plan, string[] taken, string expected) =>
        Assert.Equal(expected, MainViewModel.AutoAccountName(plan, taken));
}
