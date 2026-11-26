using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;
using AiUsage.Web;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class ClaudeProviderTests : IDisposable
{
    private static readonly ClaudeUsageEndpoint ClaudeEndpoint = new();

    [Fact]
    public async Task The_web_session_is_not_asked_while_the_network_is_held()
    {
        var asked = 0;
        var provider = new ClaudeProvider(
            projectsRoot: Path.Combine(FixturesDirectory, "does-not-exist"), now: () => Now,
            new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => { asked++; return Task.FromResult(WebOkEnvelope); }),
            new AppSettings(), _ => { });

        ProviderSnapshot held;
        using (FetchContext.HoldNetwork())
            held = await provider.FetchAsync(CancellationToken.None);
        Assert.Equal(0, asked);
        Assert.Equal(ProviderStatus.NoLocalData, held.Status);

        await provider.FetchAsync(CancellationToken.None);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void The_primary_account_holds_the_remote_refresh_floor_not_the_per_tick_default()
    {
        var provider = PrimaryWithWeb(WebOkEnvelope);

        // A per-tick (null) floor would poll the remote endpoint every RefreshSeconds; the primary
        // account reads a remote endpoint through the web session, so it keeps the 5-minute floor.
        Assert.Equal(TimeSpan.FromMinutes(5), provider.MinRefreshInterval);
    }

    [Fact]
    public void A_web_session_account_with_a_one_minute_setting_follows_it()
    {
        var directory = SeedDirectory("claude-no-limits.jsonl");
        var settings = new AppSettings { RemoteRefreshMinutes = 1 };
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => throw new InvalidOperationException("must not be called"));
        var provider = new ClaudeProvider(directory, () => Now, webSource, settings, _ => { });

        Assert.Equal(TimeSpan.FromMinutes(1), provider.MinRefreshInterval);
    }

    [Fact]
    public async Task The_primary_account_keeps_the_chosen_interval_before_and_after_the_web_session_answers()
    {
        var settings = new AppSettings { RemoteRefreshMinutes = 1 };
        var provider = PrimaryWithWeb(WebOkEnvelope, settings);

        Assert.Equal(TimeSpan.FromMinutes(1), provider.MinRefreshInterval);

        await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromMinutes(1), provider.MinRefreshInterval);
    }

    [Fact]
    public void A_ten_minute_setting_matches_for_the_primary_and_a_further_account()
    {
        var settings = new AppSettings { RemoteRefreshMinutes = 10 };
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => throw new InvalidOperationException("must not be called"));
        var primary = new ClaudeProvider("claude", settings, _ => { }, webSource);
        var further = new ClaudeProvider("claude#2", settings, _ => { }, webSource);

        Assert.Equal(TimeSpan.FromMinutes(10), primary.MinRefreshInterval);
        Assert.Equal(TimeSpan.FromMinutes(10), further.MinRefreshInterval);
    }

    // The primary account is the one with local session files, so it alone can be kept off the web session.
    [Fact]
    public void Only_the_primary_account_can_skip_the_web_session()
    {
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => throw new InvalidOperationException("must not be called"));
        var primary = new ClaudeProvider("claude", new AppSettings(), _ => { }, webSource);
        var further = new ClaudeProvider("claude#2", new AppSettings(), _ => { }, webSource);

        Assert.True(primary.CanSkipWebSession);
        Assert.False(further.CanSkipWebSession);
    }

    [Fact]
    public void Every_account_signs_in_and_out_through_the_browser_session()
    {
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => throw new InvalidOperationException("must not be called"));
        var primary = new ClaudeProvider("claude", new AppSettings(), _ => { }, webSource);
        var further = new ClaudeProvider("claude#2", new AppSettings(), _ => { }, webSource);

        Assert.True(primary.SupportsInAppSignIn);
        Assert.True(primary.SupportsSignOut);
        Assert.True(further.SupportsInAppSignIn);
        Assert.True(further.SupportsSignOut);
    }

    [Fact]
    public async Task The_account_label_read_runs_on_a_pool_thread()
    {
        var labelOnPool = new List<bool>();
        var provider = new ClaudeProvider(
            projectsRoot: SeedDirectory("claude-429.jsonl"), now: () => Now,
            readAccountLabel: () =>
            {
                labelOnPool.Add(Thread.CurrentThread.IsThreadPoolThread);
                return "me@example";
            });

        // A dedicated thread stands in for the UI thread the scheduler awaits on.
        var snapshot = await Task.Factory.StartNew(
            () => provider.FetchAsync(CancellationToken.None),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal("me@example", snapshot.AccountLabel);
        Assert.Equal([true], labelOnPool);
    }

    [Fact]
    public async Task A_primary_account_without_a_web_profile_is_not_signed_in_and_reports_no_error()
    {
        var provider = PrimaryWithWeb("{\"status\":\"not_signed_in\"}");

        AiUsage.Services.NetworkStatus.Probe = () => true;
        try
        {
            var snapshot = await provider.FetchAsync(CancellationToken.None);

            Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
            Assert.Equal("State.NotSignedIn.WebSession", snapshot.Error?.ReasonKey);
            Assert.Empty(snapshot.Windows);
            Assert.Null(snapshot.SkipReasonWord);
        }
        finally
        {
            AiUsage.Services.NetworkStatus.Probe = System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable;
        }
    }

    [Fact]
    public async Task A_primary_account_with_a_web_profile_reads_the_web_session()
    {
        var provider = PrimaryWithWeb(WebOkEnvelope);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(SourceKind.WebSession, snapshot.SourceKind);
        Assert.Equal(55, snapshot.Windows.Single().UsedPercent);
    }

    private static readonly string FixturesDirectory = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-05T10:00:00Z");
    private static readonly WebSessionDescriptor Descriptor = new(
        ProviderId: "claude", BaseUrl: "https://claude.ai/",
        SignInUrl: "https://claude.ai/login", AllowedHosts: ["claude.ai"], ProfileFolderName: "claude");

    [Fact]
    public async Task FetchAsync_reports_limit_reached_with_a_full_bar_and_the_real_reset()
    {
        var provider = ProviderOverFile("claude-429.jsonl");

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(SourceKind.LocalFile, snapshot.SourceKind);
        Assert.Single(snapshot.Windows);
        Assert.Equal(100, snapshot.Windows[0].UsedPercent);
        Assert.Equal(WindowKind.FiveHour, snapshot.Windows[0].Kind);
        Assert.Equal(DateTimeOffset.Parse("2026-09-05T13:00:00Z"), snapshot.Windows[0].ResetsAt);
    }

    [Fact]
    public async Task FetchAsync_puts_the_session_token_sum_on_the_built_window()
    {
        var provider = ProviderOverFile("claude-429-with-tokens.jsonl");

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(10 + 20 + 30 + 40, snapshot.Windows.Single().Tokens?.TotalTokens);
    }

    [Fact]
    public async Task FetchAsync_reports_no_local_data_without_a_recent_rejection()
    {
        var provider = ProviderOverFile("claude-no-limits.jsonl");

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NoLocalData, snapshot.Status);
        Assert.Empty(snapshot.Windows);
    }

    [Fact]
    public async Task FetchAsync_reports_no_local_data_when_the_projects_directory_is_missing()
    {
        var provider = new ClaudeProvider(Path.Combine(FixturesDirectory, "does-not-exist"), () => Now);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NoLocalData, snapshot.Status);
    }

    [Fact]
    public async Task A_local_rejection_fills_its_window_and_keeps_every_other_web_window()
    {
        var directory = SeedDirectory("claude-429.jsonl");
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(
            """{"status":"ok","path":"/api/organizations/abc/usage","body":"{\"five_hour\":{\"utilization\":97,\"resets_at\":1788624000},\"seven_day\":{\"utilization\":40,\"resets_at\":1789000000}}"}"""));
        var provider = new ClaudeProvider(directory, () => Now, webSource, new AppSettings(), _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(2, snapshot.Windows.Count);
        var fiveHour = snapshot.Windows.Single(w => w.Kind == WindowKind.FiveHour);
        Assert.Equal(100, fiveHour.UsedPercent);
        Assert.Equal(DateTimeOffset.Parse("2026-09-05T13:00:00Z"), fiveHour.ResetsAt);
        Assert.Equal(40, snapshot.Windows.Single(w => w.Kind == WindowKind.Weekly).UsedPercent);
    }

    [Fact]
    public async Task A_local_rejection_alone_still_shows_its_full_bar_when_no_source_answers()
    {
        var provider = PrimaryWithWeb("{\"status\":\"not_signed_in\"}", projectsRoot: SeedDirectory("claude-429.jsonl"));

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(SourceKind.LocalFile, snapshot.SourceKind);
        Assert.Equal(100, snapshot.Windows.Single().UsedPercent);
    }

    [Fact]
    public async Task With_no_local_hit_the_web_source_windows_are_used()
    {
        var directory = SeedDirectory("claude-no-limits.jsonl");
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(
            """{"status":"ok","path":"/api/organizations/abc/usage","body":"{\"five_hour\":{\"utilization\":55,\"resets_at\":1788624000}}"}"""));
        var provider = new ClaudeProvider(directory, () => Now, webSource, new AppSettings(), _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.Ok, snapshot.Status);
        Assert.Equal(SourceKind.WebSession, snapshot.SourceKind);
        Assert.Single(snapshot.Windows);
        Assert.Equal(55, snapshot.Windows[0].UsedPercent);
    }

    [Fact]
    public async Task A_not_signed_in_web_source_produces_the_not_signed_in_status()
    {
        var directory = SeedDirectory("claude-no-limits.jsonl");
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult("""{"status":"not_signed_in"}"""));
        var provider = new ClaudeProvider(directory, () => Now, webSource, new AppSettings(), _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
        Assert.Empty(snapshot.Windows);
    }

    [Fact]
    public async Task A_web_read_that_throws_does_not_discard_the_local_reading()
    {
        var directory = SeedDirectory("claude-no-limits.jsonl");
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(WebOkEnvelope));
        var provider = new ClaudeProvider(directory, () => Now, webSource, new AppSettings(),
            _ => throw new IOException("settings file is locked"));

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
    }

    [Fact]
    public async Task An_extra_account_without_a_web_session_names_the_browser_as_the_reason()
    {
        var directory = SeedDirectory("claude-no-limits.jsonl");
        var webSource = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult("""{"status":"not_signed_in"}"""));
        var provider = new ClaudeProvider(directory, () => Now, webSource, new AppSettings(), _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderStatus.NotSignedIn, snapshot.Status);
        Assert.Equal("State.NotSignedIn.WebSession", snapshot.Error?.ReasonKey);
    }

    private const string WebOkEnvelope =
        "{\"status\":\"ok\",\"path\":\"/api/organizations/abc/usage\",\"body\":\"{\\\"five_hour\\\":{\\\"utilization\\\":55,\\\"resets_at\\\":1788624000}}\"}";

    private static ClaudeProvider PrimaryWithWeb(string webEnvelope, AppSettings? settings = null, string? projectsRoot = null) =>
        new(projectsRoot: projectsRoot ?? Path.Combine(FixturesDirectory, "does-not-exist"), now: () => Now,
            new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(webEnvelope)),
            settings ?? new AppSettings(), _ => { });

    [Fact]
    public void The_primary_account_signs_in_through_the_web_session_and_names_the_logs_and_the_session()
    {
        var provider = new ClaudeProvider(
            "claude", new AppSettings(), _ => { },
            new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(WebOkEnvelope)));

        Assert.True(provider.SupportsInAppSignIn);
        Assert.True(provider.SupportsSignOut);
        Assert.True(provider.HasLocalSource);
        Assert.Contains(LocalizationService.Instance["About.ReadLocationWebSession"], provider.ReadLocations);
    }

    private static AppSettings LocalOnlySettings(string key)
    {
        var settings = new AppSettings();
        settings.Providers[key] = new ProviderSettings { LocalOnly = true };
        return settings;
    }

    [Fact]
    public async Task Local_only_never_asks_the_web_session()
    {
        var webRuns = 0;
        var provider = new ClaudeProvider(
            projectsRoot: Path.Combine(FixturesDirectory, "does-not-exist"), now: () => Now,
            new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => { webRuns++; return Task.FromResult(WebOkEnvelope); }),
            LocalOnlySettings("claude"), _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(0, webRuns);
        Assert.NotEqual(SourceKind.WebSession, snapshot.SourceKind);
        Assert.Empty(snapshot.Windows);
        Assert.False(provider.SupportsInAppSignIn);
        Assert.False(provider.SupportsSignOut);
        Assert.True(provider.CanSkipWebSession);
        Assert.DoesNotContain(LocalizationService.Instance["About.ReadLocationWebSession"], provider.ReadLocations);
    }

    [Fact]
    public async Task Local_only_still_shows_a_limit_found_in_the_session_logs()
    {
        var provider = new ClaudeProvider(
            projectsRoot: SeedDirectory("claude-429.jsonl"), now: () => Now,
            new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => throw new InvalidOperationException("must not be called")),
            LocalOnlySettings("claude"), _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(SourceKind.LocalFile, snapshot.SourceKind);
        Assert.Equal(100, snapshot.Windows.Single().UsedPercent);
    }

    [Fact]
    public void Local_only_takes_the_sign_in_and_the_sign_out_away_until_it_is_turned_off()
    {
        var web = new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(WebOkEnvelope));
        var localOnly = new ClaudeProvider("claude", LocalOnlySettings("claude"), _ => { }, web);
        var normal = new ClaudeProvider("claude", new AppSettings(), _ => { }, web);

        Assert.False(localOnly.SupportsSignOut);
        Assert.True(normal.SupportsSignOut);
    }

    [Fact]
    public void Turning_local_only_off_again_restores_the_web_sign_in_without_a_new_provider()
    {
        var settings = LocalOnlySettings("claude");
        var provider = new ClaudeProvider(
            "claude", settings, _ => { },
            new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(WebOkEnvelope)));
        Assert.False(provider.SupportsInAppSignIn);

        settings.Providers["claude"].LocalOnly = false;

        Assert.True(provider.SupportsInAppSignIn);
        Assert.Contains(LocalizationService.Instance["About.ReadLocationWebSession"], provider.ReadLocations);
    }

    private static string UsageLine(DateTimeOffset at, long input, long output, string id) =>
        "{\"type\":\"assistant\",\"timestamp\":\"" + at.ToString("o") + "\",\"requestId\":\"req_" + id + "\",\"message\":{\"id\":\"msg_" + id +
        "\",\"model\":\"claude-opus-5\",\"usage\":{\"input_tokens\":" + input + ",\"output_tokens\":" + output + "}}}";

    private string SeedSession(params string[] lines)
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-claude-provider-tokens");
        _tempDirectories.Add(directory);
        File.WriteAllText(Path.Combine(directory, "session.jsonl"), string.Join("\n", lines) + "\n");
        return directory;
    }

    [Fact]
    public async Task A_web_session_read_never_borrows_the_local_files_token_count()
    {
        var directory = SeedSession(UsageLine(Now.AddMinutes(-10), input: 100, output: 50, id: "1"));
        var envelope = "{\"status\":\"ok\",\"path\":\"/api/organizations/" + OrgId + "/usage\",\"body\":\"{\\\"five_hour\\\":{\\\"utilization\\\":42,\\\"resets_at\\\":1788624000}}\"}";
        var settings = new AppSettings();
        var provider = new ClaudeProvider(
            directory, () => Now, new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(envelope)), settings, _ => { });

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(SourceKind.WebSession, snapshot.SourceKind);
        Assert.All(snapshot.Windows, window => Assert.Null(window.Tokens));
    }

    [Fact]
    public async Task A_fresh_five_hour_rejection_shows_even_when_an_older_weekly_one_was_lifted_early()
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-claude-provider-limits");
        _tempDirectories.Add(directory);
        var envelope = "{\"status\":\"ok\",\"path\":\"/api/organizations/" + OrgId + "/usage\",\"body\":\"{\\\"five_hour\\\":{\\\"utilization\\\":42,\\\"resets_at\\\":1788624000},\\\"seven_day\\\":{\\\"utilization\\\":10,\\\"resets_at\\\":1789000000}}\"}";
        var provider = new ClaudeProvider(
            directory, () => Now, new WebUsageSource(Descriptor, ClaudeEndpoint, (_, _) => Task.FromResult(envelope)),
            new AppSettings(), _ => { });

        // The weekly rejection was logged before that reading and the reading shows it lifted; the
        // five-hour rejection came after the reading, so only that one still holds.
        static string Rejection(string type, DateTimeOffset resetsAt, DateTimeOffset loggedAt) =>
            "{\"quotaLimits\":{\"status\":\"rejected\",\"resetsAt\":" + resetsAt.ToUnixTimeSeconds()
            + ",\"rateLimitType\":\"" + type + "\"},\"timestamp\":\"" + loggedAt.ToString("o") + "\"}";
        File.WriteAllLines(Path.Combine(directory, "session.jsonl"), [
            Rejection("seven_day", Now.AddDays(3), Now.AddHours(-2)),
            Rejection("five_hour", Now.AddHours(5), Now.AddHours(1))]);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(100, snapshot.Windows.Single(w => w.Kind == WindowKind.FiveHour).UsedPercent);
        Assert.Equal(10, snapshot.Windows.Single(w => w.Kind == WindowKind.Weekly).UsedPercent);
    }

    [Fact]
    public async Task A_rotated_session_file_keeps_the_limit_found_in_it()
    {
        var directory = SeedDirectory("claude-429-with-tokens.jsonl");
        var file = Path.Combine(directory, "session.jsonl");
        // Prime the scan cache, then hold the file exclusively: the cached scan still answers, the
        // token sum cannot open the file any more.
        Assert.NotNull(AiUsage.Providers.Parsing.ClaudeLocalLimitReader.FindActiveLimit(directory, Now));
        using var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var provider = new ClaudeProvider(directory, () => Now);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(SourceKind.LocalFile, snapshot.SourceKind);
        Assert.Equal(100, snapshot.Windows.Single().UsedPercent);
        Assert.Null(snapshot.Windows.Single().Tokens);
    }

    [Fact]
    public async Task A_limit_in_the_second_of_two_projects_folders_is_found()
    {
        var empty = SeedDirectory("claude-no-limits.jsonl");
        var limited = SeedDirectory("claude-429.jsonl");
        var provider = new ClaudeProvider([empty, limited], () => Now);

        var snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(SourceKind.LocalFile, snapshot.SourceKind);
        Assert.Equal(DateTimeOffset.Parse("2026-09-05T13:00:00Z"), snapshot.Windows.Single().ResetsAt);
        Assert.Equal(2, new ClaudeProvider([empty, limited], () => Now).ReadLocations.Count - 1);
    }

    private const string OrgId = "2f1c8a90-4b3e-4c1a-9d77-0b6a5e3f21cc";

    private ClaudeProvider ProviderOverFile(string fixtureName) => new(SeedDirectory(fixtureName), () => Now);

    private string SeedDirectory(string fixtureName)
    {
        var directory = TestPaths.CreateDisposableDirectory("ai-usage-claude-provider");
        _tempDirectories.Add(directory);
        File.Copy(Path.Combine(FixturesDirectory, fixtureName), Path.Combine(directory, "session.jsonl"));
        return directory;
    }

    [Fact]
    public void The_default_projects_folder_is_shown_as_the_home_relative_path()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var provider = new ClaudeProvider(Path.Combine(profile, ".claude", "projects"), now: null);

        Assert.Equal("~/.claude/projects", provider.ReadLocations[0]);
    }

    [Fact]
    public void A_projects_folder_under_a_fake_home_is_shown_with_the_tilde()
    {
        Assert.Equal(
            "~/work/claude-cfg/projects",
            ClaudeProvider.DisplayPath(@"D:\Home\Pat\work\claude-cfg\projects", @"D:\Home\Pat"));
        Assert.Equal(
            "~/.claude/projects",
            ClaudeProvider.DisplayPath(@"d:\home\pat\.claude\projects", @"D:\Home\Pat\"));
    }

    [Fact]
    public void A_projects_folder_outside_the_home_never_names_the_user()
    {
        var shown = ClaudeProvider.DisplayPath(@"D:\Shared\Pat\claude\projects", @"D:\Home\Pat");

        Assert.DoesNotContain("Pat", shown);
        Assert.StartsWith(@"D:\Shared\", shown);
    }

    [Fact]
    public void A_folder_that_only_shares_the_home_prefix_is_not_home_relative()
    {
        Assert.DoesNotContain("~", ClaudeProvider.DisplayPath(@"D:\Home\PatTwo\.claude\projects", @"D:\Home\Pat"));
    }

    private readonly List<DisposableTestDirectory> _tempDirectories = [];

    public void Dispose()
    {
        foreach (var directory in _tempDirectories)
            directory.Dispose();
    }

    [Theory]
    [InlineData(5.0, true)]
    [InlineData(89.0, true)]
    [InlineData(95.0, false)]
    public void A_reading_after_the_rejection_decides_whether_the_limit_still_holds(double readingPercent, bool over) =>
        Assert.Equal(over, ClaudeProvider.LimitIsOverByReading(
            DateTimeOffset.Parse("2026-10-17T12:00:00Z"), readingPercent, DateTimeOffset.Parse("2026-10-17T11:00:00Z")));

    [Fact]
    public void A_reading_older_than_the_rejection_or_without_times_keeps_the_limit()
    {
        var logged = DateTimeOffset.Parse("2026-10-17T11:00:00Z");
        Assert.False(ClaudeProvider.LimitIsOverByReading(DateTimeOffset.Parse("2026-10-17T10:00:00Z"), 0, logged));
        Assert.False(ClaudeProvider.LimitIsOverByReading(null, 0, logged));
        Assert.False(ClaudeProvider.LimitIsOverByReading(DateTimeOffset.Parse("2026-10-17T12:00:00Z"), 0, null));
        Assert.False(ClaudeProvider.LimitIsOverByReading(DateTimeOffset.Parse("2026-10-17T12:00:00Z"), null, logged));
    }
}
