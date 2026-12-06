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
    public async Task The_tile_with_the_local_login_is_marked_and_the_comparison_ignores_case()
    {
        var vm = Build(2, () => "Account-One");
        Name(vm, "claude", "Account-Other");
        Name(vm, "claude#2", "account-one");

        await vm.ApplyActiveAccountMarkersAsync();

        Assert.False(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);
        var marked = vm.Tiles.Single(t => t.ProviderId == "claude#2");
        Assert.True(marked.IsActiveAccount);
        Assert.True(marked.ShowActiveMarker);
        Assert.Contains("Claude Code", marked.ActiveAccountToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_single_Claude_tile_is_never_marked_and_the_login_is_not_even_read()
    {
        var reads = 0;
        var vm = Build(1, () => { reads++; return "account-one"; });
        Name(vm, "claude", "account-one");

        await vm.ApplyActiveAccountMarkersAsync();

        Assert.False(vm.Tiles.Single().IsActiveAccount);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Without_a_local_login_no_tile_is_marked()
    {
        var vm = Build(2, () => null);
        Name(vm, "claude", "account-a");
        Name(vm, "claude#2", "account-b");

        await vm.ApplyActiveAccountMarkersAsync();

        Assert.All(vm.Tiles, t => Assert.False(t.IsActiveAccount));
    }

    [Fact]
    public async Task A_switch_of_the_local_login_moves_the_marker()
    {
        var login = "account-a";
        var vm = Build(2, () => login);
        Name(vm, "claude", "account-a");
        Name(vm, "claude#2", "account-b");
        await vm.ApplyActiveAccountMarkersAsync();
        Assert.True(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);

        login = "account-b";
        await vm.ApplyActiveAccountMarkersAsync();

        Assert.False(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);
        Assert.True(vm.Tiles.Single(t => t.ProviderId == "claude#2").IsActiveAccount);
    }

    [Fact]
    public async Task The_mini_tile_has_no_marker()
    {
        var vm = Build(2, () => "account-a");
        Name(vm, "claude", "account-a");
        await vm.ApplyActiveAccountMarkersAsync();
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude");

        tile.Density = TileDensity.Mini;

        Assert.True(tile.IsActiveAccount);
        Assert.False(tile.ShowActiveMarker);
    }

    [Fact]
    public async Task The_file_read_runs_off_the_calling_thread()
    {
        using var readDone = new ManualResetEventSlim();
        var readOn = -1;
        var vm = Build(2, () => { readOn = Environment.CurrentManagedThreadId; readDone.Set(); return "account-a"; });
        Name(vm, "claude", "account-a");

        // A thread of its own that stays alive until the read is done, so the worker cannot be the same thread.
        var callerThread = -1;
        var readSeen = false;
        Task? run = null;
        var caller = new Thread(() =>
        {
            callerThread = Environment.CurrentManagedThreadId;
            run = vm.ApplyActiveAccountMarkersAsync();
            readSeen = readDone.Wait(TimeSpan.FromSeconds(10));
        });
        caller.Start();
        caller.Join();
        await run!;

        Assert.True(readSeen);
        Assert.NotEqual(-1, readOn);
        Assert.NotEqual(callerThread, readOn);
        Assert.True(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);
    }

    [Fact]
    public async Task A_read_that_finishes_after_a_newer_one_does_not_overwrite_it()
    {
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var calls = 0;
        var vm = Build(2, () =>
        {
            if (Interlocked.Increment(ref calls) != 1)
                return "account-b";
            started.SetResult();
            release.Task.Wait();
            return "account-a";
        });
        Name(vm, "claude", "account-a");
        Name(vm, "claude#2", "account-b");

        var slow = vm.ApplyActiveAccountMarkersAsync();
        await started.Task;
        await vm.ApplyActiveAccountMarkersAsync();
        release.SetResult();
        await slow;

        Assert.False(vm.Tiles.Single(t => t.ProviderId == "claude").IsActiveAccount);
        Assert.True(vm.Tiles.Single(t => t.ProviderId == "claude#2").IsActiveAccount);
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
