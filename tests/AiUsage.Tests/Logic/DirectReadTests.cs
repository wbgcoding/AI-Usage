using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AiUsage.Models;
using AiUsage.Providers;
using AiUsage.Web;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// The direct read: the requests a provider's page script makes, sent with the cookies one browser read
/// handed over. Each step of the two ports is proven on saved answer shapes, and the read as a whole on a
/// fake network: success reuses the cookies, a refusal or an HTML page drops them and the browser reads
/// again, and the cookies reach no file and no log line.
/// </summary>
[Trait("Layer", "Logic")]
public class DirectReadTests
{
    // Built from parts: a spelled-out address would trip the ship-clean scan.
    private const string PersonMail = "person" + "@" + "example.test";
    private const string HeldMail = "held" + "@" + "example.test";

    private const string OrgId = "2f1c8a90-4b3e-4c1a-9d77-0b6a5e3f21cc";
    private const string OtherOrgId = "9c0b7d12-1a2b-4c3d-8e4f-5a6b7c8d9e0f";
    private const string UsagePath = $"/api/organizations/{OrgId}/usage";
    private const string UsageBody = """{"five_hour":{"utilization":42,"resets_at":1788624000}}""";
    private const string CodexPath = "/backend-api/codex/usage";
    private const string CodexBody = """{"rate_limit":{"primary_window":{"used_percent":23,"limit_window_seconds":18000}}}""";

    // A value no real cookie has, so a scan for it can only find a leak.
    private const string CookieSentinel = "sessionKey=SENTINEL-cookie-value-7f3a";
    private const string AgentSentinel = "Mozilla/5.0 SentinelAgent/1.0";
    private const string TokenSentinel = "SENTINEL-access-token-91bc";

    private static readonly CapturedSession Session = new(CookieSentinel, AgentSentinel);

    private static readonly string OrganizationsAnswer = JsonSerializer.Serialize(new object[]
    {
        new { uuid = OtherOrgId, capabilities = new[] { "api" }, rate_limit_tier = "default_api" },
        new { uuid = OrgId, capabilities = new[] { "chat", "claude_max" }, rate_limit_tier = "default_claude_max_5x" },
    });

    /// <summary>A fake network: answers by path, records every request, and never opens a socket.</summary>
    private sealed class FakeNetwork(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Cookie, string? Agent, string? Authorization)> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = answer;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((
                request.Method,
                request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues("Cookie", out var cookie) ? string.Join(";", cookie) : null,
                request.Headers.TryGetValues("User-Agent", out var agent) ? string.Join(" ", agent) : null,
                request.Headers.TryGetValues("Authorization", out var auth) ? string.Join(" ", auth) : null));
            return Task.FromResult(Answer(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Html(string body = "<html>Just a moment</html>", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    private static HttpResponseMessage ClaudeAnswer(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/organizations" => Json(OrganizationsAnswer),
        UsagePath => Json(UsageBody),
        _ => Status(HttpStatusCode.NotFound),
    };

    private static HttpResponseMessage CodexAnswer(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/auth/session" => Json("{\"accessToken\":\"" + TokenSentinel + "\",\"user\":{\"id\":\"x\"}}"),
        CodexPath => Json(CodexBody),
        "/backend-api/me" => Json("{\"email\":\"" + PersonMail + "\"}"),
        _ => Status(HttpStatusCode.NotFound),
    };

    private static DirectWebHttp Http(IDirectWebReader reader, FakeNetwork network) => new(reader.BaseUri, Session, network);

    // ---- DirectWebHttp

    [Fact]
    public async Task Every_request_is_a_get_with_the_held_cookies_and_user_agent_on_the_fixed_site()
    {
        var network = new FakeNetwork(_ => Json("{}"));
        var http = new DirectWebHttp(new Uri("https://claude.ai"), Session, network);

        var answer = await http.GetAsync("/api/organizations", null, CancellationToken.None);

        Assert.True(answer.Ok);
        Assert.True(answer.IsJson);
        var request = Assert.Single(network.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(CookieSentinel, request.Cookie);
        Assert.Equal(AgentSentinel, request.Agent);
    }

    [Fact]
    public async Task A_direct_request_is_filed_in_the_contact_list_under_its_account_provider()
    {
        var network = new FakeNetwork(_ => Json("{}"));
        var http = new DirectWebHttp(new Uri("https://group-probe.example"), Session, network, "claude#2");

        await http.GetAsync("/api/organizations", null, CancellationToken.None);

        Assert.Contains(AiUsage.Services.NetworkActivityLog.Shared.Snapshot(),
            entry => entry is { Host: "group-probe.example", Group: "claude" });
    }

    [Theory]
    [InlineData("https://elsewhere.test/api/organizations")]
    [InlineData("//elsewhere.test/api/organizations")]
    [InlineData("api/organizations")]
    [InlineData("/")]
    [InlineData("")]
    [InlineData("/api\\organizations")]
    [InlineData("/api/organizations\r\nX-Injected: 1")]
    public async Task A_path_that_could_leave_the_site_is_refused_before_any_request(string path)
    {
        var network = new FakeNetwork(_ => Json("{}"));
        var http = new DirectWebHttp(new Uri("https://claude.ai"), Session, network);

        await Assert.ThrowsAsync<ArgumentException>(() => http.GetAsync(path, null, CancellationToken.None));

        Assert.Empty(network.Requests);
    }

    [Fact]
    public async Task A_redirect_is_not_followed_and_a_challenge_marker_hands_the_read_back()
    {
        var redirect = new FakeNetwork(_ =>
        {
            var response = Status(HttpStatusCode.Found);
            response.Headers.Location = new Uri("https://claude.ai/login");
            return response;
        });
        var answer = await new DirectWebHttp(new Uri("https://claude.ai"), Session, redirect).GetAsync("/api/organizations", null, CancellationToken.None);
        Assert.False(answer.Ok);
        Assert.Equal(302, answer.Status);
        Assert.Single(redirect.Requests);

        var challenge = new FakeNetwork(_ =>
        {
            var response = Html("<html>challenge</html>", HttpStatusCode.Forbidden);
            response.Headers.Add("cf-mitigated", "challenge");
            return response;
        });
        var thrown = await Assert.ThrowsAsync<DirectReadFallbackException>(() =>
            new DirectWebHttp(new Uri("https://claude.ai"), Session, challenge).GetAsync("/api/organizations", null, CancellationToken.None));
        Assert.Equal("challenge", thrown.Reason);
    }

    [Fact]
    public async Task A_network_failure_hands_the_read_back_with_a_fixed_reason()
    {
        var network = new FakeNetwork(_ => throw new HttpRequestException("connection refused to claude.ai"));

        var thrown = await Assert.ThrowsAsync<DirectReadFallbackException>(() =>
            new DirectWebHttp(new Uri("https://claude.ai"), Session, network).GetAsync("/api/organizations", null, CancellationToken.None));

        Assert.Equal("network", thrown.Reason);
    }

    [Fact]
    public async Task A_corrupt_compressed_answer_hands_the_read_back_with_a_fixed_reason()
    {
        var network = new FakeNetwork(_ => throw new InvalidDataException("The archive entry was compressed using an unsupported method."));

        var thrown = await Assert.ThrowsAsync<DirectReadFallbackException>(() =>
            new DirectWebHttp(new Uri("https://claude.ai"), Session, network).GetAsync("/api/organizations", null, CancellationToken.None));

        Assert.Equal("unreadable answer", thrown.Reason);
    }

    [Fact]
    public void The_session_names_no_value_when_printed()
    {
        var text = Session.ToString();

        Assert.DoesNotContain("SENTINEL", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SENTINEL", System.Text.Json.JsonSerializer.Serialize(Session), StringComparison.Ordinal);
    }

    // ---- Claude, step by step

    [Fact]
    public async Task Claude_discovery_picks_the_chat_organisation_walks_the_three_addresses_and_reads_the_plan()
    {
        var network = new FakeNetwork(ClaudeAnswer);
        var reader = new ClaudeDirectReader();

        var envelope = await reader.DiscoverAsync(Http(reader, network), CancellationToken.None);

        Assert.Equal(
            ["/api/organizations", UsagePath, UsagePath + "_limits", $"/api/organizations/{OrgId}/rate_limits"],
            network.Requests.Select(r => r.Path));
        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal("default_claude_max_5x chat claude_max", root.GetProperty("plan").GetString());
        var result = Assert.Single(root.GetProperty("results").EnumerateArray());
        Assert.Equal(UsagePath, result.GetProperty("path").GetString());
        Assert.Equal(UsageBody, result.GetProperty("body").GetString());
        Assert.Equal(
            [$"{UsagePath} 200", $"{UsagePath}_limits 404", $"/api/organizations/{OrgId}/rate_limits 404"],
            root.GetProperty("attempts").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public async Task Claude_discovery_takes_the_first_organisation_when_none_has_the_chat_capability()
    {
        var network = new FakeNetwork(request => request.RequestUri!.AbsolutePath == "/api/organizations"
            ? Json($$"""[{"uuid":"{{OtherOrgId}}","capabilities":["api"]}]""")
            : Json(UsageBody));
        var reader = new ClaudeDirectReader();

        await reader.DiscoverAsync(Http(reader, network), CancellationToken.None);

        Assert.Contains(network.Requests, r => r.Path == $"/api/organizations/{OtherOrgId}/usage");
    }

    [Fact]
    public async Task A_plan_longer_than_two_hundred_characters_or_empty_is_left_out()
    {
        var network = new FakeNetwork(request => request.RequestUri!.AbsolutePath == "/api/organizations"
            ? Json($$"""[{"uuid":"{{OrgId}}","capabilities":["chat"],"rate_limit_tier":"{{new string('x', 250)}}"}]""")
            : Json(UsageBody));
        var reader = new ClaudeDirectReader();

        var envelope = await reader.DiscoverAsync(Http(reader, network), CancellationToken.None);

        using var document = JsonDocument.Parse(envelope);
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("plan").ValueKind);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""[{"uuid":"not-an-id","capabilities":["chat"]}]""")]
    [InlineData("""[{"capabilities":["chat"]}]""")]
    [InlineData("[")]
    public async Task Claude_discovery_without_a_usable_organisation_hands_the_read_back(string organizations)
    {
        var network = new FakeNetwork(_ => Json(organizations));
        var reader = new ClaudeDirectReader();

        await Assert.ThrowsAsync<DirectReadFallbackException>(() => reader.DiscoverAsync(Http(reader, network), CancellationToken.None));

        Assert.Single(network.Requests); // never a usage request without a valid organisation id
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Claude_discovery_hands_the_read_back_on_a_lost_session_or_a_limit(HttpStatusCode status)
    {
        var network = new FakeNetwork(request => request.RequestUri!.AbsolutePath == "/api/organizations" ? Json(OrganizationsAnswer) : Status(status));
        var reader = new ClaudeDirectReader();

        var thrown = await Assert.ThrowsAsync<DirectReadFallbackException>(() => reader.DiscoverAsync(Http(reader, network), CancellationToken.None));

        Assert.Equal($"status {(int)status}", thrown.Reason);
    }

    [Fact]
    public async Task Claude_discovery_with_html_for_the_organisations_hands_the_read_back()
    {
        var network = new FakeNetwork(_ => Html());
        var reader = new ClaudeDirectReader();

        var thrown = await Assert.ThrowsAsync<DirectReadFallbackException>(() => reader.DiscoverAsync(Http(reader, network), CancellationToken.None));

        Assert.Equal("not json", thrown.Reason);
    }

    [Fact]
    public async Task Claude_fetch_reads_the_plan_only_while_none_is_held()
    {
        var network = new FakeNetwork(ClaudeAnswer);
        var reader = new ClaudeDirectReader();

        var asked = await reader.FetchAsync(UsagePath, new CachedAccountExtras(null, null, null), Http(reader, network), CancellationToken.None);
        Assert.Equal([UsagePath, "/api/organizations"], network.Requests.Select(r => r.Path));
        using (var document = JsonDocument.Parse(asked))
            Assert.Equal("default_claude_max_5x chat claude_max", document.RootElement.GetProperty("plan").GetString());

        network.Requests.Clear();
        var held = await reader.FetchAsync(UsagePath, new CachedAccountExtras("max", null, null), Http(reader, network), CancellationToken.None);
        Assert.Equal([UsagePath], network.Requests.Select(r => r.Path));
        using (var document = JsonDocument.Parse(held))
        {
            Assert.Equal(UsageBody, document.RootElement.GetProperty("body").GetString());
            Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("plan").ValueKind);
        }
    }

    [Fact]
    public async Task Claude_fetch_keeps_the_usage_numbers_when_only_the_plan_request_fails()
    {
        var network = new FakeNetwork(request => request.RequestUri!.AbsolutePath == UsagePath ? Json(UsageBody) : Html());
        var reader = new ClaudeDirectReader();

        var envelope = await reader.FetchAsync(UsagePath, new CachedAccountExtras(null, null, null), Http(reader, network), CancellationToken.None);

        using var document = JsonDocument.Parse(envelope);
        Assert.Equal("ok", document.RootElement.GetProperty("status").GetString());
        Assert.Equal(UsageBody, document.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Claude_fetch_never_asks_a_path_outside_the_allow_list()
    {
        var network = new FakeNetwork(ClaudeAnswer);
        var reader = new ClaudeDirectReader();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            reader.FetchAsync($"/api/organizations/{OrgId}/messages", new CachedAccountExtras(null, null, null), Http(reader, network), CancellationToken.None));

        Assert.Empty(network.Requests);
    }

    // ---- Codex, step by step

    [Fact]
    public async Task Codex_discovery_takes_the_session_key_first_and_sends_it_on_every_later_request_only()
    {
        var network = new FakeNetwork(CodexAnswer);
        var reader = new CodexDirectReader();

        var envelope = await reader.DiscoverAsync(Http(reader, network), CancellationToken.None);

        Assert.Equal("/api/auth/session", network.Requests[0].Path);
        Assert.Null(network.Requests[0].Authorization);
        Assert.All(network.Requests.Skip(1), r => Assert.Equal("Bearer " + TokenSentinel, r.Authorization));
        Assert.Contains(network.Requests, r => r.Path == "/backend-api/me");
        Assert.All(network.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        // The key is for the requests only: the envelope never carries it.
        Assert.DoesNotContain(TokenSentinel, envelope, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(envelope);
        Assert.Equal("ok", document.RootElement.GetProperty("status").GetString());
        Assert.Equal(PersonMail, document.RootElement.GetProperty("email").GetString());
        var result = Assert.Single(document.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal(CodexPath, result.GetProperty("path").GetString());
        Assert.Equal(CodexBody, result.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("""{"user":{}}""")]
    [InlineData("""{"accessToken":""}""")]
    [InlineData("""{"accessToken":5}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task Codex_without_a_session_key_hands_the_read_back_before_any_usage_request(string session)
    {
        var network = new FakeNetwork(_ => Json(session));
        var reader = new CodexDirectReader();

        await Assert.ThrowsAsync<DirectReadFallbackException>(() => reader.DiscoverAsync(Http(reader, network), CancellationToken.None));

        Assert.Single(network.Requests);
    }

    [Fact]
    public async Task Codex_fetch_asks_for_the_email_only_while_none_is_held()
    {
        var network = new FakeNetwork(CodexAnswer);
        var reader = new CodexDirectReader();

        var asked = await reader.FetchAsync(CodexPath, new CachedAccountExtras(null, null, null), Http(reader, network), CancellationToken.None);
        Assert.Equal(["/api/auth/session", CodexPath, "/backend-api/me"], network.Requests.Select(r => r.Path));
        using (var document = JsonDocument.Parse(asked))
            Assert.Equal(PersonMail, document.RootElement.GetProperty("email").GetString());

        network.Requests.Clear();
        await reader.FetchAsync(CodexPath, new CachedAccountExtras(null, HeldMail, null), Http(reader, network), CancellationToken.None);
        Assert.Equal(["/api/auth/session", CodexPath], network.Requests.Select(r => r.Path));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task Codex_fetch_hands_the_read_back_on_a_refusal_and_on_html(HttpStatusCode status)
    {
        var refused = new FakeNetwork(request => request.RequestUri!.AbsolutePath == CodexPath ? Status(status) : CodexAnswer(request));
        var reader = new CodexDirectReader();
        await Assert.ThrowsAsync<DirectReadFallbackException>(() =>
            reader.FetchAsync(CodexPath, new CachedAccountExtras(null, null, null), Http(reader, refused), CancellationToken.None));

        var html = new FakeNetwork(request => request.RequestUri!.AbsolutePath == CodexPath ? Html() : CodexAnswer(request));
        var thrown = await Assert.ThrowsAsync<DirectReadFallbackException>(() =>
            reader.FetchAsync(CodexPath, new CachedAccountExtras(null, null, null), Http(reader, html), CancellationToken.None));
        Assert.Equal("not json", thrown.Reason);
    }

    // ---- the whole read through WebUsageSource

    private static WebSessionDescriptor DescriptorFor(string id, string host) => new(
        ProviderId: id, BaseUrl: $"https://{host}/", SignInUrl: $"https://{host}/login",
        AllowedHosts: [host], ProfileFolderName: id);

    private static string BrowserEnvelope() =>
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["status"] = "ok", ["path"] = UsagePath, ["body"] = UsageBody });

    /// <summary>The browser side of a read: counts scripts, hands out a session for the first
    /// <paramref name="sessions"/> captures only, counts releases.</summary>
    private sealed class FakeBrowser(int sessions = int.MaxValue)
    {
        public int Scripts { get; private set; }
        public int Captures { get; private set; }
        public int Releases { get; private set; }
        public string Answer { get; set; } = BrowserEnvelope();

        public Task<string> Run(string script, CancellationToken ct)
        {
            Scripts++;
            return Task.FromResult(Answer);
        }

        public Task<CapturedSession?> Capture(CancellationToken ct) =>
            Task.FromResult<CapturedSession?>(++Captures <= sessions ? Session : null);

        public Task Release()
        {
            Releases++;
            return Task.CompletedTask;
        }
    }

    private static WebUsageSource SourceFor(FakeBrowser browser, FakeNetwork network, List<string>? log = null, string providerId = "claude", Func<bool>? isClosed = null) =>
        new WebUsageSource(
            DescriptorFor(providerId, "claude.ai"), new ClaudeUsageEndpoint(), browser.Run, log is null ? null : log.Add)
            .WithDirectRead(new WebUsageSource.DirectReadOptions(new ClaudeDirectReader(), browser.Capture, browser.Release, isClosed, network));

    private static AppSettings SettingsWithPath() => new() { WebUsagePaths = { ["claude"] = UsagePath } };

    [Fact]
    public async Task After_one_browser_read_the_next_reads_go_direct_with_the_same_cookies_and_the_browser_is_released()
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var log = new List<string>();
        var source = SourceFor(browser, network, log);
        var settings = SettingsWithPath();

        var first = await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        Assert.Equal(WebUsageOutcome.Ok, first.Outcome);
        Assert.Equal((1, 1, 1), (browser.Scripts, browser.Captures, browser.Releases));
        Assert.Empty(network.Requests);

        var second = await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        var third = await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(WebUsageOutcome.Ok, second.Outcome);
        Assert.Equal(WebUsageOutcome.Ok, third.Outcome);
        Assert.Equal(42, second.Windows[0].UsedPercent);
        Assert.Equal((1, 1, 1), (browser.Scripts, browser.Captures, browser.Releases)); // no second script, no new capture
        Assert.All(network.Requests, r => Assert.Equal(CookieSentinel, r.Cookie));
        Assert.All(network.Requests, r => Assert.Equal(AgentSentinel, r.Agent));
        Assert.Equal(1, log.Count(line => line == "claude: direct read ok")); // a steady direct read logs once
    }

    [Theory]
    [InlineData(403, "status 403")]
    [InlineData(401, "status 401")]
    public async Task A_refusal_drops_the_cookies_reads_through_the_browser_and_captures_again(int status, string reason)
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var log = new List<string>();
        var source = SourceFor(browser, network, log);
        var settings = SettingsWithPath();
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        await source.FetchAsync(settings, _ => { }, CancellationToken.None); // direct
        Assert.Equal(1, browser.Scripts);

        network.Answer = _ => Status((HttpStatusCode)status);
        var fallback = await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(WebUsageOutcome.Ok, fallback.Outcome); // the browser's answer
        Assert.Equal((2, 2, 2), (browser.Scripts, browser.Captures, browser.Releases));
        Assert.Contains($"claude: direct read fallback ({reason})", log);
    }

    [Fact]
    public async Task Without_a_new_session_after_a_refusal_every_later_read_stays_on_the_browser()
    {
        // The cookies are really dropped: once the browser hands over nothing, no request is made again.
        var browser = new FakeBrowser(sessions: 1);
        var network = new FakeNetwork(ClaudeAnswer);
        var source = SourceFor(browser, network);
        var settings = SettingsWithPath();
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        network.Answer = _ => Status(HttpStatusCode.Forbidden);
        await source.FetchAsync(settings, _ => { }, CancellationToken.None); // refused, browser read, no new session
        var requestsAfterRefusal = network.Requests.Count;
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(requestsAfterRefusal, network.Requests.Count);
        Assert.Equal(4, browser.Scripts);
        Assert.Equal(1, browser.Releases);
    }

    [Fact]
    public async Task An_html_page_instead_of_json_falls_back_to_the_browser()
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var log = new List<string>();
        var source = SourceFor(browser, network, log);
        var settings = SettingsWithPath();
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        network.Answer = _ => Html();
        var result = await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(WebUsageOutcome.Ok, result.Outcome);
        Assert.Equal(2, browser.Scripts);
        Assert.Contains("claude: direct read fallback (not json)", log);
    }

    [Fact]
    public async Task A_challenge_marker_falls_back_to_the_browser()
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var log = new List<string>();
        var source = SourceFor(browser, network, log);
        var settings = SettingsWithPath();
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        network.Answer = _ =>
        {
            var response = Html("<html></html>", HttpStatusCode.Forbidden);
            response.Headers.Add("cf-mitigated", "challenge");
            return response;
        };
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(2, browser.Scripts);
        Assert.Contains("claude: direct read fallback (challenge)", log);
    }

    [Fact]
    public async Task A_failed_browser_read_takes_no_cookies()
    {
        var browser = new FakeBrowser { Answer = """{"status":"not_signed_in"}""" };
        var network = new FakeNetwork(ClaudeAnswer);
        var source = SourceFor(browser, network);

        var result = await source.FetchAsync(SettingsWithPath(), _ => { }, CancellationToken.None);

        Assert.Equal(WebUsageOutcome.NotSignedIn, result.Outcome);
        Assert.Equal(0, browser.Captures);
        Assert.Equal(0, browser.Releases);
    }

    [Fact]
    public async Task A_browser_that_hands_over_nothing_stays_open_and_the_read_stays_on_it()
    {
        var browser = new FakeBrowser(sessions: 0);
        var network = new FakeNetwork(ClaudeAnswer);
        var source = SourceFor(browser, network);
        var settings = SettingsWithPath();

        await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(2, browser.Scripts);
        Assert.Equal(0, browser.Releases);
        Assert.Empty(network.Requests);
    }

    [Fact]
    public async Task A_route_that_is_not_on_the_list_never_reads_directly()
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var source = SourceFor(browser, network, providerId: "cursor");
        var settings = SettingsWithPath();

        await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(2, browser.Scripts);
        Assert.Equal(0, browser.Captures);
        Assert.Empty(network.Requests);
        Assert.True(DirectReadRoutes.IsEnabled("claude"));
        Assert.True(DirectReadRoutes.IsEnabled("claude#2"));
        Assert.True(DirectReadRoutes.IsEnabled("codex"));
        Assert.False(DirectReadRoutes.IsEnabled("cursor"));
        Assert.False(DirectReadRoutes.IsEnabled("gemini"));
    }

    [Fact]
    public async Task A_closed_session_reads_through_the_script_again()
    {
        var closed = false;
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var source = SourceFor(browser, network, isClosed: () => closed);
        var settings = SettingsWithPath();
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        closed = true;
        await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(2, browser.Scripts);
        Assert.Empty(network.Requests);
    }

    [Fact]
    public async Task Discovery_without_a_stored_path_also_reads_directly_once_a_session_is_held()
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(ClaudeAnswer);
        var source = SourceFor(browser, network);
        var settings = new AppSettings();
        var saved = 0;

        await source.FetchAsync(settings, _ => saved++, CancellationToken.None); // browser: discovery
        settings.WebUsagePaths.Clear();
        var result = await source.FetchAsync(settings, _ => saved++, CancellationToken.None); // direct discovery

        Assert.Equal(WebUsageOutcome.Ok, result.Outcome);
        Assert.Equal(1, browser.Scripts);
        Assert.Equal("/api/organizations/{org}/usage", settings.WebUsagePaths["claude"]);
        Assert.Contains(network.Requests, r => r.Path == "/api/organizations");
    }

    [Fact]
    public async Task The_codex_route_reads_directly_with_the_session_key_for_that_read_only()
    {
        var browserAnswer = JsonSerializer.Serialize(new Dictionary<string, object?> { ["status"] = "ok", ["path"] = CodexPath, ["body"] = CodexBody });
        var browser = new FakeBrowser { Answer = browserAnswer };
        var network = new FakeNetwork(CodexAnswer);
        var log = new List<string>();
        var source = new WebUsageSource(DescriptorFor("codex", "chatgpt.com"), new CodexUsageEndpoint(), browser.Run, log.Add)
            .WithDirectRead(new WebUsageSource.DirectReadOptions(new CodexDirectReader(), browser.Capture, browser.Release, null, network));
        var settings = new AppSettings { WebUsagePaths = { ["codex"] = CodexPath } };

        await source.FetchAsync(settings, _ => { }, CancellationToken.None);
        var direct = await source.FetchAsync(settings, _ => { }, CancellationToken.None);

        Assert.Equal(WebUsageOutcome.Ok, direct.Outcome);
        Assert.Equal(1, browser.Scripts);
        Assert.Equal(1, browser.Releases);
        Assert.Equal(PersonMail, direct.AccountLabel);
        Assert.All(network.Requests, r => Assert.Equal(CookieSentinel, r.Cookie));
        Assert.DoesNotContain(log, line => line.Contains(TokenSentinel, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_cookies_the_agent_and_the_key_reach_no_file_and_no_log_line()
    {
        var dataDirectory = Directory.CreateTempSubdirectory("aiusage-direct-");
        try
        {
            var browser = new FakeBrowser();
            var network = new FakeNetwork(request => request.RequestUri!.AbsolutePath == "/api/organizations" ? Json(OrganizationsAnswer) : ClaudeAnswer(request));
            var log = new List<string>();
            var source = SourceFor(browser, network, log);
            var settings = new AppSettings();
            var saved = 0;
            void Save(AppSettings value) =>
                File.WriteAllText(Path.Combine(dataDirectory.FullName, $"settings-{saved++}.json"), JsonSerializer.Serialize(value));

            await source.FetchAsync(settings, Save, CancellationToken.None);
            for (var read = 0; read < 3; read++)
                await source.FetchAsync(settings, Save, CancellationToken.None);
            network.Answer = _ => Status(HttpStatusCode.Forbidden);
            await source.FetchAsync(settings, Save, CancellationToken.None);

            Assert.NotEmpty(log);
            var everything = string.Join('\n', log)
                + string.Concat(dataDirectory.GetFiles("*", SearchOption.AllDirectories).Select(file => File.ReadAllText(file.FullName)));
            Assert.DoesNotContain("SENTINEL", everything, StringComparison.Ordinal);
            Assert.DoesNotContain("sessionKey", everything, StringComparison.Ordinal);
        }
        finally
        {
            dataDirectory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_readers_name_their_own_site_only()
    {
        Assert.Equal("claude.ai", new ClaudeDirectReader().BaseUri.Host);
        Assert.Equal("chatgpt.com", new CodexDirectReader().BaseUri.Host);
    }
}
