using System.Text.Json;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Web;
using Xunit;

namespace AiUsage.Tests;

public partial class MainViewModelTests
{
    [Fact]
    public void ANewAccountSkipsAKeyWhoseOnlyLeftoverIsTheFreeCreditHistory()
    {
        var history = new HistoryStore(TempDirectory(), () => Now);
        history.Append(MainViewModel.ApiGrantHistoryId("claude#3"), WindowKind.Other, 40, Now.AddDays(5), label: "Tile.ApiGrant.Label");
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings,
            [new FakeAccountProvider("claude"), new FakeAccountProvider("claude#2")], history);
        vm.CreateWebAccount = key => (new FakeAccountProvider(key), new GatedRunner());
        vm.ConsoleProfileExists = _ => false;

        vm.AddAccountCommand.Execute("claude");

        Assert.True(settings.Accounts.ContainsKey("claude#4"));
        Assert.False(settings.Accounts.ContainsKey("claude#3"));
    }

    // A Claude provider whose balance comes through the claude.ai route, on a view model that writes its
    // status file to the returned path.
    private (MainViewModel Vm, ClaudeProvider Claude, ProviderTileViewModel Tile, string StatusPath) BuildClaudeWithBalance(
        AppSettings settings, IAsyncDisposable? runner = null)
    {
        var source = new ClaudeConsoleCreditSource(
            (script, _) => Task.FromResult(script.Contains("'/api/organizations'", StringComparison.Ordinal)
                ? CreditOrgsEnvelope
                : "{\"status\":\"ok\",\"body\":\"{\\\"amount\\\":1840}\"}"),
            () => throw new InvalidOperationException("no console runner needed"));
        var webSource = new WebUsageSource(
            new WebSessionDescriptor("claude", "https://claude.ai/", "https://claude.ai/login", ["claude.ai"], "claude"),
            new ClaudeUsageEndpoint(), (_, _) => Task.FromResult("{\"status\":\"not_signed_in\"}"));
        var claude = new ClaudeProvider(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "does-not-exist"), now: null, webSource, settings, _ => { }) { CreditSource = source };
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, [claude], new HistoryStore(TempDirectory(), () => Now), runner,
            notifications: new NotificationService(TempDirectory()));
        var path = Path.Combine(TempDirectory(), StatusFileWriter.FileName);
        vm.StatusFile = new StatusFileWriter(() => path, TimeSpan.FromHours(1));
        return (vm, claude, vm.Tiles.Single(), path);
    }

    private static JsonElement StatusEntry(MainViewModel vm, string path)
    {
        vm.StatusFile!.Flush();
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("providers").EnumerateArray().Single().Clone();
    }

    private static bool HasStatusCredit(JsonElement entry) =>
        entry.TryGetProperty("apiCredit", out var credit) && credit.ValueKind != JsonValueKind.Null;

    private static UsageWindow FiveHour42 => new("Window_FiveHour", WindowKind.FiveHour, 42, Now.AddHours(2), 300);

    [Fact]
    public async Task ASwitchedOffAccountNeverPublishesItsBalanceToTheStatusFile()
    {
        var settings = SettingsWithVisibility(("claude", true));
        var (vm, claude, tile, path) = BuildClaudeWithBalance(settings);
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [FiveHour42], null, SourceKind.WebSession, Now, Now, ProviderStatus.Ok, null));
        await claude.ReadApiCreditNowAsync();
        Assert.NotEqual("", tile.ApiCreditText);

        tile.ReadingOff = true;
        // What the scheduler hands over on every interval for a skipped account.
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [], null, SourceKind.None, Now, null, ProviderStatus.NotSignedIn, null));

        Assert.False(HasStatusCredit(StatusEntry(vm, path)));
    }

    [Fact]
    public async Task ABalanceThatLandsAfterTheSwitchOffDoesNotComeBackOnTheTile()
    {
        var settings = SettingsWithVisibility(("claude", true));
        var (vm, claude, tile, _) = BuildClaudeWithBalance(settings);
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [FiveHour42], null, SourceKind.WebSession, Now, Now, ProviderStatus.Ok, null));
        tile.ReadingOff = true;
        Assert.Equal("", tile.ApiCreditText);

        await claude.ReadApiCreditNowAsync();

        Assert.Equal("", tile.ApiCreditText);
        Assert.False(tile.ShowApiCredit);
    }

    [Fact]
    public async Task ALateConsoleSignOutDoesNotPutTheOldBalanceBackAfterAFullSignOut()
    {
        var settings = SettingsWithVisibility(("claude", true));
        var (vm, claude, tile, path) = BuildClaudeWithBalance(settings, new NoDispose());
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [FiveHour42], null, SourceKind.WebSession, Now, Now, ProviderStatus.Ok, null));
        await claude.ReadApiCreditNowAsync();
        Assert.NotEqual("", tile.ApiCreditText);
        using var consoleDeleteStarted = new ManualResetEventSlim();
        using var releaseConsoleDelete = new ManualResetEventSlim();
        vm.SignOutConsoleWebView = _ =>
        {
            consoleDeleteStarted.Set();
            releaseConsoleDelete.Wait(TimeSpan.FromSeconds(10));
            return SignOutResult.Removed;
        };
        vm.ConsoleProfileExists = _ => false;
        vm.SignOutWebView = _ => SignOutResult.Removed;
        vm.CreateWebAccount = key => (new FakeAccountProvider(key), new NoDispose());
        var consoleSignOut = vm.SignOutConsoleAsync("claude");
        Assert.True(consoleDeleteStarted.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(await vm.SignOutAsync("claude"));
        releaseConsoleDelete.Set();
        Assert.True(await consoleSignOut);

        Assert.Equal("", tile.ApiCreditText);
        Assert.False(tile.ShowApiCredit);
        Assert.False(HasStatusCredit(StatusEntry(vm, path)));
    }

    [Fact]
    public async Task AFullSignOutClearsTheConsoleRowOfAnAccountWhoseConsoleFolderWentWithIt()
    {
        var (vm, _) = BuildTwoAccounts();
        var consoleFolderExists = true;
        vm.ConsoleProfileExists = _ => consoleFolderExists;
        vm.SignOutWebView = _ => { consoleFolderExists = false; return SignOutResult.Removed; };
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude#2");
        tile.HasConsoleSession = true;
        tile.SetConsoleSignInExpired(true);

        Assert.True(await vm.SignOutAsync("claude#2"));

        Assert.False(tile.HasConsoleSession);
        Assert.False(tile.ShowConsoleExpiredNotice);
    }

    [Fact]
    public async Task AKeptAccountWhoseConsoleFolderIsAlreadyGoneNoLongerOffersAConsoleSignOut()
    {
        var (vm, _) = BuildTwoAccounts();
        var consoleFolderExists = true;
        vm.ConsoleProfileExists = _ => consoleFolderExists;
        vm.SignOutRetryDelay = TimeSpan.Zero;
        // The Console folder goes first; the main profile is still locked, so the account stays.
        vm.SignOutWebView = _ => { consoleFolderExists = false; return SignOutResult.StillOpen; };
        vm.CreateWebAccount = key => (new FakeAccountProvider(key), new GatedRunner());
        var tile = vm.Tiles.Single(t => t.ProviderId == "claude#2");
        tile.HasConsoleSession = true;

        Assert.Equal(RemoveAccountResult.SignInFilesLocked, await vm.RemoveAccountAsync("claude#2"));

        Assert.False(tile.HasConsoleSession);
    }

    [Fact]
    public void AnAccountAddedWhileEverythingIsHiddenEndsTheEverythingHiddenState()
    {
        var settings = SettingsWithVisibility(("claude", false));
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, [new FakeAccountProvider("claude")],
            new HistoryStore(TempDirectory(), () => Now));
        vm.CreateWebAccount = key => (new FakeAccountProvider(key), new GatedRunner());
        Assert.True(vm.IsEmpty);

        vm.AddAccountCommand.Execute("claude");

        Assert.False(vm.IsEmpty);
        Assert.Equal(1, vm.HiddenCount);
    }

    [Fact]
    public void ACopilotAccountAddedWhileEverythingIsHiddenEndsTheEverythingHiddenState()
    {
        var settings = SettingsWithVisibility(("copilot", false));
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, [new FakeAccountProvider("copilot", "copilot")],
            new HistoryStore(TempDirectory(), () => Now));
        Assert.True(vm.IsEmpty);

        vm.FinishAddingCopilotAccount("second-user");

        Assert.False(vm.IsEmpty);
        Assert.Equal(1, vm.HiddenCount);
    }

    [Fact]
    public async Task ASignedOutNoteIsLoggedAgainForAnAccountKeyThatCameBackAfterARemoval()
    {
        var settings = new AppSettings();
        settings.Accounts["gemini#2"] = "gemini";
        var logService = new LogService(TempDirectory(), now: () => Now);
        var providers = new List<IUsageProvider> { new FakeAccountProvider("gemini", "gemini"), new FakeAccountProvider("gemini#2", "gemini") };
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, providers,
            new HistoryStore(TempDirectory(), () => Now), claudeRunner: null, logService: logService);
        vm.SignOutWebView = _ => SignOutResult.Removed;
        vm.CreateWebAccount = key => (new FakeAccountProvider(key, "gemini"), new GatedRunner());
        var signedOut = new ProviderSnapshot("gemini#2", [], null, SourceKind.None, Now, null, ProviderStatus.NotSignedIn, null);
        vm.OnSnapshotReady(signedOut);

        Assert.Equal(RemoveAccountResult.Removed, await vm.RemoveAccountAsync("gemini#2", alsoHistory: true));
        vm.AddAccountCommand.Execute("gemini");
        Assert.True(settings.Accounts.ContainsKey("gemini#2"));
        vm.OnSnapshotReady(signedOut);

        var lines = File.ReadAllLines(logService.CurrentFile).Count(line => line.Contains("Provider 'gemini#2' NotSignedIn", StringComparison.Ordinal));
        Assert.Equal(2, lines);
    }

    // A fetch that winds down slowly after its cancel: the first call parks until cancelled, then holds
    // the end back until released; later calls answer at once.
    private sealed class SlowToStopProvider(string id, Task releaseStop) : IUsageProvider
    {
        private int _calls;

        public string Id { get; } = id;
        public string DisplayName => Id;
        public bool RunsOnUiThread => true;
        public int Calls => Volatile.Read(ref _calls);

        public async Task<ProviderSnapshot> FetchAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    await releaseStop;
                    throw;
                }
            }

            return new ProviderSnapshot(Id, [FiveHour42], "Plus", SourceKind.LocalFile, Now, Now, ProviderStatus.Ok, null);
        }
    }

    [Fact]
    public async Task SwitchingReadingBackOnWhileTheCancelledReadWindsDownStillRefreshesTheAccount()
    {
        var settings = SettingsWithVisibility(("claude", true));
        var release = new TaskCompletionSource();
        var provider = new SlowToStopProvider("claude", release.Task);
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, [provider], new HistoryStore(TempDirectory(), () => Now));
        var tile = vm.Tiles.Single();
        vm.Tick(Now);
        Assert.Equal(1, provider.Calls);

        tile.ReadingOff = true;
        tile.ReadingOff = false;
        release.SetResult();

        await TestWait.UntilAsync(() => provider.Calls == 2);
        await TestWait.UntilAsync(() => tile.Rows.Count == 1);
    }

    private static JsonElement StatusEntryOf(MainViewModel vm, string path, string id)
    {
        vm.StatusFile!.Flush();
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("providers").EnumerateArray()
            .Single(entry => entry.GetProperty("id").GetString() == id).Clone();
    }

    [Fact]
    public void AFailedReadAfterAWindowResetPublishesTheWindowAsResetInTheStatusFile()
    {
        var settings = SettingsWithVisibility(("claude", true));
        var (vm, _, _, path) = BuildClaudeWithBalance(settings);
        var resetAt = DateTimeOffset.Now.AddMinutes(-5);
        vm.OnSnapshotReady(new ProviderSnapshot("claude", [new UsageWindow("Window_FiveHour", WindowKind.FiveHour, 88, resetAt, 300)],
            null, SourceKind.WebSession, Now, Now, ProviderStatus.Ok, null));

        vm.OnSnapshotReady(new ProviderSnapshot("claude", [], null, SourceKind.None, Now, null, ProviderStatus.Failed,
            new ProviderError("Status_Failed_Reason")));

        var window = StatusEntry(vm, path).GetProperty("windows").EnumerateArray().Single();
        Assert.Equal(0, window.GetProperty("usedPercent").GetDouble());
    }

    [Fact]
    public async Task AFailedFirstReadAfterARestartKeepsTheRestoredWindowsInTheStatusFile()
    {
        var gate = new TaskCompletionSource();
        var vm = BuildWithRecordedReadings(deferLastReadings: true, gate.Task);
        var path = Path.Combine(TempDirectory(), StatusFileWriter.FileName);
        vm.StatusFile = new StatusFileWriter(() => path, TimeSpan.FromHours(1));
        gate.SetResult();
        await vm.LastReadingsLoaded.WaitAsync(TimeSpan.FromSeconds(60));

        vm.OnSnapshotReady(new ProviderSnapshot("claude", [], null, SourceKind.None, Now, null, ProviderStatus.Failed,
            new ProviderError("Status_Failed_Reason")));

        var entry = StatusEntryOf(vm, path, "claude");
        Assert.Equal("failed", entry.GetProperty("status").GetString(), ignoreCase: true);
        Assert.Equal(74, entry.GetProperty("windows").EnumerateArray().Single().GetProperty("usedPercent").GetDouble());
    }

    [Fact]
    public void ASkippedAccountThatNeverStartedAFetchLeavesNothingPendingForTheTick()
    {
        var settings = SettingsWithVisibility(("claude", true));
        var vm = new MainViewModel(new SettingsStore(TempDirectory()), settings, [new FakeAccountProvider("claude")],
            new HistoryStore(TempDirectory(), () => Now));

        vm.OnSnapshotReady(new ProviderSnapshot("claude", [], null, SourceKind.None, Now, null, ProviderStatus.NotSignedIn, null));

        Assert.Equal(0, vm.PendingFetchClearCount);
    }

    [Fact]
    public async Task ARemovalWhoseSettingsCouldNotBeSavedIsSavedByTheQueuedRetryOnceTheDiskAllows()
    {
        var settings = new AppSettings();
        settings.Accounts["claude#2"] = "claude";
        var dataPath = Path.Combine(TempDirectory(), "data");
        File.WriteAllText(dataPath, "x");
        var providers = new List<IUsageProvider> { new FakeAccountProvider("claude"), new FakeAccountProvider("claude#2") };
        var vm = new MainViewModel(new SettingsStore(dataPath, TimeSpan.FromMilliseconds(500)), settings, providers,
            new HistoryStore(TempDirectory(), () => Now));
        vm.SignOutWebView = _ => SignOutResult.Removed;

        Assert.Equal(RemoveAccountResult.Removed, await vm.RemoveAccountAsync("claude#2"));
        File.Delete(dataPath);

        var saved = Path.Combine(dataPath, AppPaths.SettingsFileName);
        await TestWait.UntilAsync(() => File.Exists(saved));
        Assert.DoesNotContain("claude#2", File.ReadAllText(saved));
    }
}
