using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The "Active" marker on the Claude tile whose account Claude Code is signed in with.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public sealed class ActiveAccountMarkerTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly List<DisposableTestDirectory> _directories = [];

    public void Dispose()
    {
        foreach (var directory in _directories)
            directory.Dispose();
    }

    private string TempDirectory()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-active-account");
        _directories.Add(directory);
        return directory;
    }

    private MainViewModel Build(int claudeAccounts, Func<string?> login)
    {
        var settings = new AppSettings();
        var providers = new List<IUsageProvider> { new IdleProvider("claude") };
        settings.Providers["claude"] = new ProviderSettings { Visible = true };
        for (var number = 2; number <= claudeAccounts; number++)
        {
            var key = $"claude#{number}";
            settings.Accounts[key] = "claude";
            settings.Providers[key] = new ProviderSettings { Visible = true };
            providers.Add(new IdleProvider(key));
        }

        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, providers, new HistoryStore(TempDirectory(), () => Now))
        {
            LocalClaudeLogin = login,
        };
        Assert.Equal(claudeAccounts, vm.Tiles.Count);
        return vm;
    }

    private static void Name(MainViewModel vm, string accountKey, string email) =>
        vm.Tiles.Single(t => t.ProviderId == accountKey).AccountText = email;

    [Fact]
    public void The_tile_with_the_local_login_is_marked_and_the_comparison_ignores_case()
    {
        var vm = Build(2, () => "Me@Example.com");
        Name(vm, "claude", "other@example.com");
        Name(vm, "claude#2", "me@example.com");

        vm.ApplyActiveAccountMarkers();

        Assert.False(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);
        var marked = vm.Tiles.Single(t => t.ProviderId == "claude#2");
        Assert.True(marked.IsActiveAccount);
        Assert.True(marked.ShowActiveMarker);
        Assert.Contains("Claude Code", marked.ActiveAccountToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public void A_single_Claude_tile_is_never_marked_and_the_login_is_not_even_read()
    {
        var reads = 0;
        var vm = Build(1, () => { reads++; return "me@example.com"; });
        Name(vm, "claude", "me@example.com");

        vm.ApplyActiveAccountMarkers();

        Assert.False(vm.Tiles.Single().IsActiveAccount);
        Assert.Equal(0, reads);
    }

    [Fact]
    public void Without_a_local_login_no_tile_is_marked()
    {
        var vm = Build(2, () => null);
        Name(vm, "claude", "a@example.com");
        Name(vm, "claude#2", "b@example.com");

        vm.ApplyActiveAccountMarkers();

        Assert.All(vm.Tiles, t => Assert.False(t.IsActiveAccount));
    }

    [Fact]
    public void A_switch_of_the_local_login_moves_the_marker()
    {
        var login = "a@example.com";
        var vm = Build(2, () => login);
        Name(vm, "claude", "a@example.com");
        Name(vm, "claude#2", "b@example.com");
        vm.ApplyActiveAccountMarkers();
        Assert.True(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);

        login = "b@example.com";
        vm.ApplyActiveAccountMarkers();

        Assert.False(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);
        Assert.True(vm.Tiles.Single(t => t.ProviderId == "claude#2").IsActiveAccount);
    }

    [Fact]
    public void The_mini_tile_has_no_marker()
    {
        var vm = Build(2, () => "a@example.com");
        Name(vm, "claude", "a@example.com");
        vm.ApplyActiveAccountMarkers();
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");

        tile.Density = TileDensity.Mini;

        Assert.True(tile.IsActiveAccount);
        Assert.False(tile.ShowActiveMarker);
    }

    private sealed class IdleProvider(string accountKey) : IUsageProvider
    {
        public string Id => "claude";
        public string AccountKey { get; } = accountKey;
        public string DisplayName => "Claude";
        public bool RunsOnUiThread => true;

        public Task<ProviderSnapshot> FetchAsync(CancellationToken ct) => Task.FromResult(
            new ProviderSnapshot(AccountKey, [], null, SourceKind.None, Now, null, ProviderStatus.NoLocalData, null));
    }
}
