using System.Text.RegularExpressions;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>
/// The widget must never spend a provider's own quota: every network call it makes has to be a
/// read. These guards scan the shipped source as text, the same way the ship-clean guards do, so a
/// later change that adds an HTTP client, an unlabelled fetch, a write verb or a fourth Claude
/// endpoint fails here instead of shipping unnoticed. Each check is a pure function over text, so
/// it is proven against a planted violation here, not just eyeballed once by hand.
///
/// One narrow, named exception: <c>Services/UpdateCheck.cs</c> uses <see cref="System.Net.Http.HttpClient"/>
/// for a GET against this app's own public release metadata - it never touches a provider, never
/// anything but GET, and is proven safe on its own terms below rather than simply let through.
///
/// Two named exceptions to "every request is a GET", both plain reads that only answer on POST: Cursor's
/// Grok Bot usage bar and the Gemini app's usage RPC (fixed rpc id <c>jSf9Qc</c>, fixed request literal,
/// only the page's own token in the body). Each is recognised by its exact endpoint appearing next to the
/// verb; any other POST, including another Gemini rpc id, still fails.
/// </summary>
[Trait("Layer", "Integration")]
public class TokenSafetyTests
{
    private const string UpdateCheckRelativePath = "src/AiUsage/Services/UpdateCheck.cs";

    // The second and last: the one file downloader behind the update download and the one-time download
    // of Microsoft's WebView2 bootstrapper. It follows its redirects by hand and refuses every address
    // its caller's host list does not name (proven below).
    private const string DownloaderRelativePath = "src/AiUsage/Services/AllowListedDownloader.cs";

    // Callers of the downloader: they hold the host lists but make no request themselves.
    private const string WebViewInstallerRelativePath = "src/AiUsage/Web/WebViewRuntimeInstaller.cs";
    private const string UpdateHostRelativePath = "src/AiUsage/Services/UpdateHost.cs";

    // The third and last: the direct read of a provider's usage after one browser read (see DirectReadRoutes).
    // The only provider-facing HTTP client; it sends GET only, to one fixed site per route, follows no redirect
    // and keeps no cookie beyond the in-memory session (proven below).
    private const string DirectReadRelativePath = "src/AiUsage/Providers/DirectWebHttp.cs";
    private const string ClaudeDirectReaderRelativePath = "src/AiUsage/Providers/ClaudeDirectReader.cs";
    private const string CodexDirectReaderRelativePath = "src/AiUsage/Providers/CodexDirectReader.cs";
    private const string ClaudeCreditDirectRelativePath = "src/AiUsage/Providers/ClaudeConsoleCreditDirect.cs";

    private static readonly string[] HttpClientAllowedFiles =
        [UpdateCheckRelativePath, DownloaderRelativePath, DirectReadRelativePath];

    private static readonly Regex HttpClientType = new(
        @"\b(?:HttpClient|WebRequest|WebClient|TcpClient|SocketsHttpHandler)\b", RegexOptions.Compiled);

    private static readonly Regex FetchCall = new(@"fetch\(", RegexOptions.Compiled);

    private static readonly Regex ForbiddenRequest = new(
        // One alternative per chat surface the app must never address: the first group is Claude's,
        // the second ChatGPT's own conversation endpoints, which the Codex read route would otherwise
        // be able to name without this guard noticing. The POST verb is checked separately, below -
        // see HasForbiddenPostVerb - because one endpoint (Cursor's Grok Bot usage read) only ever
        // answers on POST.
        @"/completion|/completions|/messages|/chat_conversations|/append_message"
        + @"|/conversation|/backend-api/f/conversation",
        RegexOptions.Compiled);

    private static readonly Regex PostVerb = new(@"method:\s*'POST'", RegexOptions.Compiled);

    // The one deliberate exception to "every request is a GET": Cursor's own Grok Bot usage bar
    // only answers on POST (see CursorDiscoveryScript's own doc comment) - still a plain read, body
    // always the literal '{}', never a candidate path and never built from anything the discovered
    // account carries. Every other POST anywhere under src still fails this guard; this one is
    // recognised only by its exact endpoint appearing near the verb, not merely by being POST.
    // The second is the Gemini app's usage RPC: it answers only on POST too, with a fixed rpc id and a
    // fixed request literal (see GeminiDiscoveryScript), a read of the account's own usage figures.
    private static readonly string[] AllowedPostEndpoints =
    [
        "/api/dashboard/get-sand-usage-status",
        "/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc",
    ];

    private static bool NamesAllowedPostEndpoint(string window) =>
        AllowedPostEndpoints.Any(endpoint => window.Contains(endpoint, StringComparison.Ordinal));

    internal static bool HasForbiddenHttpClientType(string text) => HttpClientType.IsMatch(text);

    internal static bool HasFetchWithoutGetNearby(string text)
    {
        foreach (Match match in FetchCall.Matches(text))
        {
            var window = text.Substring(match.Index, Math.Min(200, text.Length - match.Index));
            if (window.Contains("method: 'GET'", StringComparison.Ordinal))
                continue;
            // The one exception (see HasForbiddenPostVerb): a POST is only ever tolerated for the
            // allow-listed endpoints, never for any other fetch.
            if (window.Contains("method: 'POST'", StringComparison.Ordinal) && NamesAllowedPostEndpoint(window))
                continue;
            return true;
        }
        return false;
    }

    /// <summary>True for a POST verb anywhere in <paramref name="text"/> that is not immediately
    /// explained by one of <see cref="AllowedPostEndpoints"/> appearing nearby - the same windowed-proximity
    /// idea as <see cref="HasFetchWithoutGetNearby"/>, just inverted (forbidden unless nearby, rather
    /// than required nearby).</summary>
    internal static bool HasForbiddenPostVerb(string text)
    {
        foreach (Match match in PostVerb.Matches(text))
        {
            var start = Math.Max(0, match.Index - 200);
            var window = text.Substring(start, Math.Min(400, text.Length - start));
            if (!NamesAllowedPostEndpoint(window))
                return true;
        }
        return false;
    }

    internal static bool HasForbiddenRequestShape(string text) => ForbiddenRequest.IsMatch(text) || HasForbiddenPostVerb(text);

    [Fact]
    public void No_own_http_client_exists_anywhere_under_src_outside_the_named_update_check_exception()
    {
        var offenders = SourceFiles()
            .Where(f => !HttpClientAllowedFiles.Contains(RelativePath(f)))
            .Where(f => HasForbiddenHttpClientType(File.ReadAllText(f)))
            .Select(RelativePath)
            .ToList();

        Assert.True(offenders.Count == 0, "HTTP client type(s) found:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void UpdateCheck_never_names_a_provider_endpoint_or_a_write_verb()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), UpdateCheckRelativePath));

        Assert.False(HasForbiddenRequestShape(text));
        Assert.Contains("GetAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PostAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PutAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SendAsync", text, StringComparison.Ordinal);
    }

    [Fact]
    public void UpdateHost_only_reads_and_checks_every_address_against_the_host_list()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), UpdateHostRelativePath));

        Assert.False(HasForbiddenRequestShape(text));
        Assert.Contains("AllowListedDownloader.DownloadAsync", text, StringComparison.Ordinal);
        Assert.Contains("UpdateInstaller.IsAllowedUrl", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PostAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PutAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SendAsync", text, StringComparison.Ordinal);
        Assert.False(ReferencesAProviderOrigin(text));
    }

    // Checked as full origins, not bare hostnames: a bare "github.com" would also match this app's
    // own "api.github.com" release feed, which is exactly the address this file is supposed to use.
    private static readonly string[] ProviderOrigins =
    [
        "https://claude.ai",
        "https://chatgpt.com",
        "https://cursor.com",
        "https://gemini.google.com",
        "https://github.com",
    ];

    internal static bool ReferencesAProviderOrigin(string text) =>
        ProviderOrigins.Any(origin => text.Contains(origin, StringComparison.Ordinal));

    [Fact]
    public void UpdateCheck_points_only_at_this_project_own_release_feed()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), UpdateCheckRelativePath));

        Assert.Contains(
            "https://api.github.com/repos/wbgcoding/AI-Usage/releases/latest",
            text,
            StringComparison.Ordinal);
        Assert.False(ReferencesAProviderOrigin(text));
    }

    [Fact]
    public void ReferencesAProviderOrigin_check_fires_on_a_planted_provider_host_in_place_of_the_release_feed()
    {
        Assert.True(ReferencesAProviderOrigin(
            "private const string ReleasesUrl = \"https://claude.ai/repos/x/y/releases/latest\";"));
        Assert.False(ReferencesAProviderOrigin(
            "private const string ReleasesUrl = \"https://api.github.com/repos/x/y/releases/latest\";"));
    }

    [Fact]
    public void The_downloader_only_reads_follows_redirects_by_hand_and_names_no_address()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), DownloaderRelativePath));

        Assert.False(HasForbiddenRequestShape(text));
        Assert.False(ReferencesAProviderOrigin(text));
        Assert.Contains("GetAsync", text, StringComparison.Ordinal);
        Assert.Contains("AllowAutoRedirect = false", text, StringComparison.Ordinal);
        Assert.Contains("Uri.UriSchemeHttps", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpMethod.Post", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PostAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PutAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SendAsync", text, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"https://[A-Za-z0-9.\-]+", text);
    }

    [Fact]
    public void The_direct_read_client_only_gets_from_one_fixed_site_follows_no_redirect_and_stores_no_cookie()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), DirectReadRelativePath));

        Assert.False(HasForbiddenRequestShape(text));
        Assert.Contains("HttpMethod.Get", text, StringComparison.Ordinal);
        Assert.Contains("AllowAutoRedirect = false", text, StringComparison.Ordinal);
        Assert.Contains("UseCookies = false", text, StringComparison.Ordinal);
        Assert.Contains("Uri.UriSchemeHttps", text, StringComparison.Ordinal);
        Assert.Contains("_baseUri.Host", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpMethod.Post", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpMethod.Put", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpMethod.Delete", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PostAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PutAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("request.Content", text, StringComparison.Ordinal);
        Assert.DoesNotContain("File.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("LogService", text, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"https://[A-Za-z0-9.\-]+", text); // no address of its own: the site comes from the reader
    }

    [Fact]
    public void The_direct_readers_ask_only_their_providers_usage_session_and_account_routes_and_no_chat_surface()
    {
        string[] allowedFixed = ["/api/organizations", "/api/auth/session", "/backend-api/me"];
        foreach (var relative in new[] { ClaudeDirectReaderRelativePath, CodexDirectReaderRelativePath })
        {
            var text = File.ReadAllText(Path.Combine(FindRepoRoot(), relative));
            Assert.False(HasForbiddenRequestShape(text), relative);
            Assert.DoesNotContain("Post", text.Replace("PostFix", ""), StringComparison.Ordinal);

            // Every path literal is one of the fixed routes: the usage addresses come from the endpoint
            // scripts' own candidate lists, never from a literal here.
            foreach (Match literal in Regex.Matches(text, "(?<![\\w=])\"(/[^\"\\r\\n]*)\""))
                Assert.Contains(literal.Groups[1].Value, allowedFixed);
        }

        // The site each reader hands its cookies to: the provider's own, nothing else.
        var claude = File.ReadAllText(Path.Combine(FindRepoRoot(), ClaudeDirectReaderRelativePath));
        var codex = File.ReadAllText(Path.Combine(FindRepoRoot(), CodexDirectReaderRelativePath));
        Assert.Equal(["https://claude.ai"], Regex.Matches(claude, @"https://[A-Za-z0-9.\-]+").Select(m => m.Value).Distinct());
        Assert.Equal(["https://chatgpt.com"], Regex.Matches(codex, @"https://[A-Za-z0-9.\-]+").Select(m => m.Value).Distinct());
    }

    [Fact]
    public void The_direct_credit_read_asks_only_the_organisation_list_and_the_allow_listed_credit_address()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), ClaudeCreditDirectRelativePath));

        Assert.False(HasForbiddenRequestShape(text));
        Assert.DoesNotContain("Post", text, StringComparison.Ordinal);
        // No path and no host of its own: both requests name the script's fixed list address or a
        // credit path that passed the script's allow-list gate, on the session's own site.
        Assert.Empty(Regex.Matches(text, "(?<![\\w=])\"(/[^\"\\r\\n]*)\""));
        Assert.DoesNotMatch(@"https://[A-Za-z0-9.\-]+", text);
        Assert.Contains("ClaudeConsoleCreditScript.OrganizationsPath", text, StringComparison.Ordinal);
        Assert.Contains("ClaudeConsoleCreditScript.IsAllowedCreditPath(path)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("LogService", text, StringComparison.Ordinal);
        Assert.DoesNotContain("File.", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_webview_installer_names_only_the_two_microsoft_download_hosts_and_only_ever_reads()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), WebViewInstallerRelativePath));

        Assert.False(HasForbiddenRequestShape(text));
        Assert.False(ReferencesAProviderOrigin(text));
        Assert.Contains("AllowListedDownloader.DownloadAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("HttpMethod.Post", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PostAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PutAsync", text, StringComparison.Ordinal);
        Assert.DoesNotContain("DeleteAsync", text, StringComparison.Ordinal);

        // Every https address written in the file belongs to Microsoft's go. or delivery hosts.
        foreach (Match url in Regex.Matches(text, @"https://[A-Za-z0-9.\-]+"))
        {
            Assert.True(
                url.Value is "https://go.microsoft.com" or "https://msedge.sf.dl.delivery.mp.microsoft.com",
                $"unexpected address in the installer: {url.Value}");
        }
    }

    /// <summary>No provider is read through another tool's sign-in or a token any more: Claude and
    /// Gemini answer through the app's own browser session only. The removed routes (Google's token
    /// endpoint, the Antigravity quota host, the stored-credential reader) must not come back.</summary>
    [Fact]
    public void No_source_file_names_a_token_endpoint_a_cli_quota_host_or_the_credential_reader()
    {
        string[] banned =
        [
            "cloudcode" + "-pa",
            "oauth2.google" + "apis.com",
            "AntigravityLocal" + "Login",
            "AntigravityOAuth" + "Client",
            "Windows" + "Credential",
            "Cred" + "ReadW",
        ];
        var offenders = SourceFiles()
            .SelectMany(f =>
            {
                var text = File.ReadAllText(f);
                return banned.Where(b => text.Contains(b, StringComparison.OrdinalIgnoreCase)).Select(b => RelativePath(f) + " -> " + b);
            })
            .ToList();

        Assert.True(offenders.Count == 0, "removed token route(s) named in the source:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void HttpClientType_check_fires_on_a_planted_HttpClient_field()
    {
        Assert.True(HasForbiddenHttpClientType("private readonly HttpClient _client = new();"));
        Assert.False(HasForbiddenHttpClientType("private readonly int _retries = 3;"));
    }

    [Fact]
    public void Every_fetch_call_names_the_GET_method_within_200_characters()
    {
        var offenders = SourceFiles()
            .Where(f => HasFetchWithoutGetNearby(File.ReadAllText(f)))
            .Select(RelativePath)
            .ToList();

        Assert.True(offenders.Count == 0, "fetch( call(s) missing an explicit GET:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void Settings_ini_never_holds_a_sign_in_binding_a_web_path_the_machine_id_or_credit()
    {
        var settings = new AppSettings { MachineId = "5d0c3c49-8f1e-4c69-9d1a-3f2b9e4a7c11" };
        settings.CopilotAccountLogins["copilot#2"] = "someone" + "@" + "example.com";
        settings.WebUsagePaths["claude"] = "/api/organizations/secret-org-id/usage";
        settings.Providers["claude"].ApiCredit = new StoredApiCredit { Amount = 1234.56m, Currency = "XTS" };

        var text = Storage.SettingsIni.Write(settings);

        Assert.DoesNotContain("someone", text);
        Assert.DoesNotContain("secret-org-id", text);
        Assert.DoesNotContain("5d0c3c49", text);
        Assert.DoesNotContain("1234", text);
        Assert.DoesNotContain("XTS", text);
        Assert.DoesNotMatch(new Regex(@"[\w.+-]+@[\w-]+\.[\w.]+"), text);
    }

    [Fact]
    public void FetchWithoutGet_check_fires_on_a_planted_unlabelled_fetch()
    {
        Assert.True(HasFetchWithoutGetNearby("const res = await fetch(path, {credentials: 'include'});"));
        Assert.False(HasFetchWithoutGetNearby("const res = await fetch(path, {method: 'GET', credentials: 'include'});"));
    }

    [Fact]
    public void HasForbiddenPostVerb_allows_only_the_fixed_grok_bot_and_gemini_usage_endpoints()
    {
        Assert.False(HasForbiddenPostVerb(
            "await fetch('/api/dashboard/get-sand-usage-status', {method: 'POST', credentials: 'include', body: '{}'})"));
        Assert.False(HasForbiddenPostVerb(
            "await fetch('/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc', {method: 'POST', credentials: 'include'})"));
        Assert.True(HasForbiddenPostVerb("await fetch('/api/chat', {method: 'POST', credentials: 'include'})"));
    }

    [Fact]
    public void A_POST_to_another_batchexecute_rpc_is_still_forbidden()
    {
        const string planted = "await fetch('/_/BardChatUi/data/batchexecute?rpcids=OTHER', {method: 'POST', credentials: 'include'})";

        Assert.True(HasForbiddenPostVerb(planted));
        Assert.True(HasFetchWithoutGetNearby(planted));
        Assert.True(HasForbiddenRequestShape(planted));
    }

    [Fact]
    public void No_write_verb_or_chat_endpoint_appears_anywhere_under_src()
    {
        // body: is deliberately not checked for: the correct script already returns its answer as
        // "body: text", so forbidding it would fail on untouched, correct code.
        var offenders = SourceFiles()
            .Where(f => HasForbiddenRequestShape(File.ReadAllText(f)))
            .Select(RelativePath)
            .ToList();

        Assert.True(offenders.Count == 0, "Forbidden request shape(s) found:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void ForbiddenRequestShape_check_fires_on_a_planted_POST_or_chat_endpoint()
    {
        Assert.True(HasForbiddenRequestShape("fetch(path, {method: 'POST', credentials: 'include'})"));
        Assert.True(HasForbiddenRequestShape("await fetch('/api/organizations/x/messages')"));
        Assert.False(HasForbiddenRequestShape("if (ct.includes('json')) return {status: 'ok', path: path, body: text};"));
    }

    // Every provider must own up to where it actually looks (IUsageProvider.ReadLocations), for the
    // About window's "what this program reads" section - the default interface member returns an
    // empty list, which is exactly what a provider added later without filling this in would show,
    // so this is proven red against a planted empty one rather than only eyeballed once by hand.
    private sealed class EmptyReadLocationsProvider : IUsageProvider
    {
        public string Id => "empty";
        public string DisplayName => "Empty";
        public Task<ProviderSnapshot> FetchAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void Every_shipped_provider_names_at_least_one_read_location()
    {
        IReadOnlyList<IUsageProvider> providers = [new ClaudeProvider(), new CodexProvider(), new CursorProvider(), new GeminiProvider(), new CopilotProvider()];

        Assert.All(providers, provider => Assert.NotEmpty(provider.ReadLocations));
    }

    [Fact]
    public void ReadLocations_check_fires_on_a_provider_that_never_filled_it_in()
    {
        Assert.Empty(((IUsageProvider)new EmptyReadLocationsProvider()).ReadLocations);
    }

    // A local read location that is not a quota endpoint: the index walks every Claude and Codex
    // session transcript on this machine, not just the three quota endpoints above. It is a plain
    // file read (Directory.EnumerateFiles/FileStream), already covered by the HTTP-client and
    // fetch-shape guards above like every other file under src - this fact only pins the two roots
    // down by name, so a future rename of either root is caught here rather than silently drifting
    // from what was measured here.
    [Fact]
    public void StatsIndexer_walks_only_the_two_measured_local_session_log_roots()
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), "src/AiUsage/Stats/StatsIndexer.cs"));
        var claudeRoot = File.ReadAllText(Path.Combine(FindRepoRoot(), "src/AiUsage/Providers/ClaudeConfigRoot.cs"));

        Assert.Contains("ClaudeConfigRoot.", text, StringComparison.Ordinal);
        Assert.Contains("\".claude\"", claudeRoot, StringComparison.Ordinal);
        Assert.Contains("\"projects\"", claudeRoot, StringComparison.Ordinal);
        var codexPaths = File.ReadAllText(Path.Combine(FindRepoRoot(), "src/AiUsage/Providers/CodexPaths.cs"));
        Assert.Contains("CodexPaths.Sessions", text, StringComparison.Ordinal);
        Assert.Contains("CodexPaths.ArchivedSessions", text, StringComparison.Ordinal);
        Assert.Contains("\".codex\"", codexPaths, StringComparison.Ordinal);
        Assert.Contains("\"sessions\"", codexPaths, StringComparison.Ordinal);
        Assert.Contains("\"archived_sessions\"", codexPaths, StringComparison.Ordinal);
    }

    // Settings.SignOut disconnects only this app - it must never sign the user out of
    // another tool. "gh auth logout" is the one command that would do exactly that for the GitHub
    // CLI (Copilot's own read route); this guard fails the moment any shipped source file names it,
    // the same static-scan style every other guard in this file already uses.
    [Fact]
    public void No_source_file_ever_runs_gh_auth_logout()
    {
        var offenders = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains("auth logout", StringComparison.OrdinalIgnoreCase))
            .Select(RelativePath)
            .ToList();

        Assert.True(offenders.Count == 0, "'auth logout' found in:\n" + string.Join('\n', offenders));
    }

    // A further Copilot account's token is asked from the GitHub CLI for one request and lives only in
    // a local of that call. The class that holds it never logs and never writes a file, so the token
    // cannot reach a log line or the disk.
    [Theory]
    [InlineData("LogService")]
    [InlineData("File.Write")]
    [InlineData("File.Append")]
    [InlineData("FileStream")]
    [InlineData("StreamWriter")]
    [InlineData("Console.")]
    [InlineData("Debug.Write")]
    [InlineData("Trace.")]
    public void The_github_cli_token_route_never_logs_or_writes(string forbidden)
    {
        var text = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "AiUsage", "Providers", "LocalLogin", "GitHubCliUsage.cs"));

        Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
    }

    // Claude is read through the app's own browser session and the session logs only: no source file
    // may name Claude Code's credentials file, its token-bearing usage address or its client name.
    [Theory]
    [InlineData(".credentials.json")]
    [InlineData("api/oauth/usage")]
    [InlineData("claude-code/1.0.0")]
    [InlineData("ClaudeCodeLogin")]
    public void No_source_file_reads_claude_codes_credentials_or_its_token_usage_address(string forbidden)
    {
        var offenders = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains(forbidden, StringComparison.OrdinalIgnoreCase))
            .Select(RelativePath)
            .ToList();

        Assert.True(offenders.Count == 0, $"'{forbidden}' found in:\n" + string.Join('\n', offenders));
    }

    [Fact]
    public void CandidatePaths_has_exactly_the_three_read_only_usage_endpoints()
    {
        // The three names are written out literally here, not read back out of CandidatePaths -
        // this test exists precisely to catch a fourth path being added, and a check derived from
        // the same constant could never see one.
        Assert.Equal(3, ClaudeDiscoveryScript.CandidatePaths.Length);
        Assert.Contains(ClaudeDiscoveryScript.CandidatePaths, p => p.EndsWith("/usage", StringComparison.Ordinal));
        Assert.Contains(ClaudeDiscoveryScript.CandidatePaths, p => p.EndsWith("/usage_limits", StringComparison.Ordinal));
        Assert.Contains(ClaudeDiscoveryScript.CandidatePaths, p => p.EndsWith("/rate_limits", StringComparison.Ordinal));
    }

    [Fact]
    public void Gemini_CandidatePaths_is_exactly_the_one_batchexecute_usage_endpoint()
    {
        // Written out literally, not derived: the script POSTs to whatever this list holds, and a second
        // entry (for example a chat route) must fail here rather than slip through the comment-based POST guard.
        Assert.Equal(["/_/BardChatUi/data/batchexecute?rpcids=jSf9Qc"], GeminiDiscoveryScript.CandidatePaths);
    }

    private static IEnumerable<string> SourceFiles()
    {
        var srcRoot = Path.Combine(FindRepoRoot(), "src");
        return Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsUnderBinOrObj(f));
    }

    private static bool IsUnderBinOrObj(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.Ordinal) || normalized.Contains("/obj/", StringComparison.Ordinal);
    }

    private static string RelativePath(string fullPath) =>
        Path.GetRelativePath(FindRepoRoot(), fullPath).Replace('\\', '/');

    // A worktree's own root has a ".git" FILE (pointing at the real repo's .git/worktrees/<name>),
    // not a ".git" directory - checking only Directory.Exists (as elsewhere in this test project)
    // walks straight past a worktree root and finds the main checkout's .git directory instead,
    // silently scanning the wrong copy of the source. Checking either keeps this correct in both.
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var gitPath = Path.Combine(dir.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find the repository root (.git) above " + AppContext.BaseDirectory);
    }
}
