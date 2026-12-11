using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;
using AiUsage.Web;

namespace AiUsage.Tests;

/// <summary>
/// Gemini reads the account's own usage page through the app's browser session and nothing else.
/// These tests drive the provider with a fake session script instead of a real browser, so the
/// mapping from each answer to a snapshot is proven without a live sign-in. Numbers are invented.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class GeminiProviderTests : IDisposable
{
    // Built by concatenation rather than as one literal - ShipCleanTests bans a real-looking email
    // address anywhere in the tracked source, fixtures included.
    private const string FakeEmail = "user" + "@" + "example.com";

    private const string NotSignedInEnvelope = """{"status":"not_signed_in"}""";

    private const string OkEnvelope = """
        {"status":"ok","path":"/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc","body":"[2,[[2181,0.25,1,[[1792246090,0]]]],false]"}
        """;

    private const string ProEnvelope = """
        {"status":"ok","path":"/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc","body":"[2,[[2181,0.25,1,[[1792246090,0]]]],false]","plan":"Google AI Pro"}
        """;

    private const string UnknownTierEnvelope = """
        {"status":"ok","path":"/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc","body":"[2,[[2181,0.25,1,[[1792246090,0]]]],false]","plan":"Google AI Premium"}
        """;

    private const string TwoWindowEnvelope = """
        {"status":"ok","path":"/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc","body":"[2,[[2181,0.0,1,[[1792246090,0]]],[45607,0.6,2,[[1792652890,0]]]],false]"}
        """;

    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-09-18T20:00:00Z");

    [Fact]
    public async Task A_held_network_makes_no_request_and_shows_no_data()
    {
        var provider = ProviderWithWebSession(_ => OkEnvelope, out var scriptRuns);

        ProviderSnapshot snapshot;
        using (FetchContext.HoldNetwork())
            snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Empty(scriptRuns);
        Assert.Equal(ProviderStatus.NoLocalData, snapshot.Status);
    }

    [Fact]
    public async Task The_primary_account_without_a_web_profile_asks_to_sign_in_and_starts_no_browser()
    {
        var provider = ProviderWithWebSession(_ => OkEnvelope, out var scriptRuns, profileFolderExists: false);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Empty(scriptRuns);
        Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
        Assert.Equal(SourceKind.None, snapshot.SourceKind);
        Assert.Empty(snapshot.Windows);
        Assert.Null(snapshot.Error);
        Assert.False(snapshot.WebSessionSignedIn);
        Assert.True(provider.SupportsInAppSignIn);
    }

    [Fact]
    public async Task The_primary_account_with_a_web_profile_reads_through_the_web_session()
    {
        var provider = ProviderWithWebSession(_ => TwoWindowEnvelope, out var scriptRuns);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.NotEmpty(scriptRuns);
        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(SourceKind.WebSession, snapshot.SourceKind);
        Assert.Equal(2, snapshot.Windows.Count);
        Assert.True(snapshot.WebSessionSignedIn);
        // A free account's page names no tier, so no plan is shown.
        Assert.Null(snapshot.PlanType);
    }

    [Theory]
    [InlineData("Google AI Pro", "Pro")]
    [InlineData("Google AI Ultra", "Ultra")]
    [InlineData("Google AI Plus", "Plus")]
    public async Task The_tier_the_page_names_becomes_the_snapshot_plan(string pageText, string expected)
    {
        var envelope = ProEnvelope.Replace("Google AI Pro", pageText);
        var provider = ProviderWithWebSession(_ => envelope, out _);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(expected, PlanTier.Normalize(snapshot.PlanType));
    }

    /// <summary>What a live Pro account's usage page gives: the bare badge word, with the source the
    /// script found it in.</summary>
    [Fact]
    public async Task The_bare_badge_of_the_usage_page_becomes_the_snapshot_plan()
    {
        var envelope = ProEnvelope.Replace("\"plan\":\"Google AI Pro\"", "\"plan\":\"PRO\",\"planSource\":\"usage-badge\"");
        var provider = ProviderWithWebSession(_ => envelope, out _);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal("Pro", PlanTier.Normalize(snapshot.PlanType));
    }

    [Fact]
    public async Task An_unknown_tier_is_shown_as_written_and_reported_once()
    {
        using var capture = ReadChangeLog.BeginCapture();
        var provider = ProviderWithWebSession(_ => UnknownTierEnvelope, out _);

        var snapshot = await provider.FetchAsync(CancellationToken.None);
        await provider.FetchAsync(CancellationToken.None);

        Assert.Equal("Premium", PlanTier.Normalize(snapshot.PlanType));
        Assert.Single(capture.Lines, line => line.Contains("Google AI Premium"));
    }

    [Fact]
    public async Task A_signed_out_web_session_shows_the_sign_in_state()
    {
        var provider = ProviderWithWebSession(_ => NotSignedInEnvelope, out _);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
        Assert.Empty(snapshot.Windows);
        Assert.False(snapshot.WebSessionSignedIn);
    }

    [Fact]
    public async Task A_provider_without_any_web_source_asks_to_sign_in_and_offers_no_sign_in_window()
    {
        var provider = new GeminiProvider(() => Start, readAccountLabel: () => null);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
        Assert.False(provider.SupportsInAppSignIn);
    }

    [Fact]
    public async Task The_account_is_named_from_the_cli_record_when_the_web_answer_names_none()
    {
        var provider = ProviderWithWebSession(_ => OkEnvelope, out _, readAccountLabel: () => FakeEmail);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(FakeEmail, snapshot.AccountLabel);
    }

    [Fact]
    public async Task The_cli_record_is_read_off_the_calling_thread()
    {
        bool? onPool = null;
        var provider = ProviderWithWebSession(_ => OkEnvelope, out _, readAccountLabel: () =>
        {
            onPool = Thread.CurrentThread.IsThreadPoolThread;
            return FakeEmail;
        });

        // A dedicated thread stands in for the UI thread the scheduler awaits on.
        await Task.Factory.StartNew(
            () => provider.FetchAsync(CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        Assert.True(onPool);
    }

    [Fact]
    public async Task A_further_account_is_a_web_session_only_with_no_local_source_and_no_cli_name()
    {
        var provider = ProviderWithWebSession(_ => OkEnvelope, out _, accountKey: "gemini#2", defaultLabelReader: true);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal("gemini#2", provider.AccountKey);
        Assert.False(provider.HasLocalSource);
        Assert.False(provider.SupportsMultipleAccounts);
        var location = Assert.Single(provider.ReadLocations);
        Assert.Equal(LocalizationService.Instance["About.ReadLocationWebSession"], location);
        Assert.Equal(SourceKind.WebSession, snapshot.SourceKind);
        Assert.Null(snapshot.AccountLabel);
        Assert.False(snapshot.IsWaitingForUser);
    }

    [Fact]
    public void The_primary_account_lists_its_conversation_folders_beside_the_web_session()
    {
        var provider = ProviderWithWebSession(_ => OkEnvelope, out _, conversationRoots: [@"C:\sample\conversations"]);

        Assert.True(provider.HasLocalSource);
        Assert.Equal(2, provider.ReadLocations.Count);
        Assert.Equal(LocalizationService.Instance["About.ReadLocationWebSession"], provider.ReadLocations[^1]);
    }

    /// <summary>One page load per five minutes, however often the tile ticks.</summary>
    [Fact]
    public async Task The_web_session_is_read_once_per_interval_not_on_every_tick()
    {
        var now = Start;
        var provider = ProviderWithWebSession(_ => OkEnvelope, out var scriptRuns, () => now);

        await provider.FetchAsync(CancellationToken.None);
        now = now.AddMinutes(1);
        await provider.FetchAsync(CancellationToken.None);
        Assert.Single(scriptRuns);

        now = now.AddMinutes(5);
        await provider.FetchAsync(CancellationToken.None);
        Assert.Equal(2, scriptRuns.Count);
    }

    /// <summary>The cached web answer is offered again under the new fetch time and flagged as a
    /// repeat, so it adds no second chart point and triggers no second notification.</summary>
    [Fact]
    public async Task A_cached_web_answer_is_marked_held_over_under_the_new_fetch_time()
    {
        var now = Start;
        var provider = ProviderWithWebSession(_ => TwoWindowEnvelope, out _, () => now);

        var first = await provider.FetchAsync(CancellationToken.None);
        now = now.AddMinutes(3);
        var cached = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(SourceKind.WebSession, cached.SourceKind);
        Assert.False(first.HeldOver);
        Assert.True(cached.HeldOver);
        Assert.Equal(now, cached.FetchedAt);
        Assert.Equal(first.DataTimestamp, cached.DataTimestamp);
    }

    [Fact]
    public async Task After_a_failed_discovery_walk_the_page_is_left_alone_for_thirty_minutes()
    {
        NetworkStatus.Probe = () => true;
        var now = Start;
        var provider = ProviderWithWebSession(_ => """{"status":"failed","attempts":["/api/usage 404"]}""", out var scriptRuns, () => now);

        var first = await provider.FetchAsync(CancellationToken.None);
        var afterFirst = scriptRuns.Count;
        Assert.True(afterFirst > 0);
        Assert.Equal(ProviderStatus.Failed, first.Status);

        now = now.AddMinutes(10);
        await provider.FetchAsync(CancellationToken.None);
        now = now.AddMinutes(19);
        await provider.FetchAsync(CancellationToken.None);
        Assert.Equal(afterFirst, scriptRuns.Count);

        now = now.AddMinutes(2);
        await provider.FetchAsync(CancellationToken.None);
        Assert.True(scriptRuns.Count > afterFirst);
    }

    [Fact]
    public async Task A_finished_sign_in_ends_the_pause_after_a_failed_walk()
    {
        NetworkStatus.Probe = () => true;
        var now = Start;
        var provider = ProviderWithWebSession(_ => """{"status":"failed"}""", out var scriptRuns, () => now);

        await provider.FetchAsync(CancellationToken.None);
        var afterFirst = scriptRuns.Count;

        provider.SignInCompleted();
        now = now.AddMinutes(1);
        await provider.FetchAsync(CancellationToken.None);

        Assert.True(scriptRuns.Count > afterFirst);
    }

    [Fact]
    public async Task A_failed_walk_while_offline_does_not_start_the_pause()
    {
        NetworkStatus.Probe = () => false;
        var now = Start;
        var provider = ProviderWithWebSession(_ => """{"status":"failed"}""", out var scriptRuns, () => now);

        await provider.FetchAsync(CancellationToken.None);
        var afterFirst = scriptRuns.Count;

        now = now.AddMinutes(6);
        await provider.FetchAsync(CancellationToken.None);

        Assert.True(scriptRuns.Count > afterFirst);
    }

    /// <summary>gemini.google.com can send the hidden session to Google's traffic check instead of
    /// loading. That page is for a person, so the read has to come back as "signed out" (the tile then
    /// offers the sign-in window, where the check can be passed) and try again on the next tick instead
    /// of going quiet for half an hour like a failed read.</summary>
    [Fact]
    public async Task A_traffic_check_on_the_start_page_reads_as_signed_out_and_is_retried_next_tick()
    {
        NetworkStatus.Probe = () => true;
        var now = Start;
        var starts = 0;
        var runner = new WebSessionScriptRunner(() => { starts++; return new TrafficCheckHost(); }, providerId: "gemini", profileExists: () => true);
        var descriptor = new WebSessionDescriptor(
            ProviderId: "gemini", BaseUrl: "https://gemini.google.com/usage",
            SignInUrl: "https://gemini.google.com/", AllowedHosts: ["google.com"], ProfileFolderName: "gemini");
        var source = new WebUsageSource(descriptor, new GeminiUsageEndpoint(), runner.ExecuteScriptAsync);
        var provider = new GeminiProvider(() => now, source, new AppSettings(), _ => { }, readAccountLabel: () => null);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
        Assert.False(snapshot.WebSessionSignedIn);
        var afterFirst = starts;
        Assert.True(afterFirst > 0);

        now = now.AddMinutes(6);
        await provider.FetchAsync(CancellationToken.None);

        Assert.True(starts > afterFirst);
        await runner.DisposeAsync();
    }

    /// <summary>A browser session is only ever read once one exists on disk, so the provider runs
    /// against a fake profile root with its own folder already in it, unless a test leaves it out.
    /// The CLI's account record is never the real one: a fixed value unless a test asks for the
    /// provider's own default.</summary>
    private GeminiProvider ProviderWithWebSession(
        Func<string, string> answerScript, out List<string> scriptRuns,
        Func<DateTimeOffset>? now = null, bool profileFolderExists = true, string accountKey = "gemini",
        Func<string?>? readAccountLabel = null, bool defaultLabelReader = false,
        IReadOnlyList<string>? conversationRoots = null)
    {
        var profileRoot = TestPaths.CreateDisposableDirectory("ai-usage-gemini-webview");
        _tempDirectories.Add(profileRoot);
        WebViewHost.SetRootOverride(profileRoot);
        if (profileFolderExists)
            Directory.CreateDirectory(Path.Combine(profileRoot, accountKey));

        var runs = new List<string>();
        scriptRuns = runs;
        var clock = now ?? (() => Start);
        var descriptor = new WebSessionDescriptor(
            ProviderId: "gemini", BaseUrl: "https://gemini.google.com/usage",
            SignInUrl: "https://gemini.google.com/", AllowedHosts: ["google.com"], ProfileFolderName: accountKey);
        var source = new WebUsageSource(descriptor, new GeminiUsageEndpoint(), (script, _) =>
        {
            if (!WebViewHost.ProfileExists(accountKey))
                return Task.FromResult(NotSignedInEnvelope);
            runs.Add(script);
            return Task.FromResult(answerScript(script));
        });

        return new GeminiProvider(
            clock, source, new AppSettings(), _ => { }, accountKey,
            defaultLabelReader ? null : readAccountLabel ?? (() => null), conversationRoots: conversationRoots);
    }

    private readonly List<DisposableTestDirectory> _tempDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
            directory.Dispose();
    }

    /// <summary>A hidden host whose start page is turned into Google's traffic check.</summary>
    private sealed class TrafficCheckHost : IHiddenBrowserHost
    {
        public int? BrowserProcessId => null;

        public event Action? ProcessFailed { add { } remove { } }

        public Task<bool> NavigateAsync(CancellationToken ct) => Task.FromException<bool>(new WebSessionCheckRequiredException());

        public Task<string> ExecuteScriptAsync(string script, CancellationToken ct) =>
            throw new InvalidOperationException("No script runs on a host that never loaded.");

        public Task SuspendAsync() => Task.CompletedTask;

        public void Resume()
        {
        }

        public Task ClearDiskCacheAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
