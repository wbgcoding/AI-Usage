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
/// The Claude Console credit read while the usage read holds the claude.ai cookies with its browser
/// released: the credit is asked with the same cookies and never through the browser, so a due read does
/// not start it again. Without a held session the browser route stays as it was.
/// </summary>
[Trait("Layer", "Logic")]
public class ClaudeConsoleCreditDirectTests
{
    private const string ChatOrg = "2f1c8a90-4b3e-4c1a-9d77-0b6a5e3f21cc";
    private const string ConsoleOrg = "9c0b7d12-1a2b-4c3d-8e4f-5a6b7c8d9e0f";
    private const string UsagePath = $"/api/organizations/{ChatOrg}/usage";
    private const string CreditPath = $"/api/organizations/{ConsoleOrg}/prepaid/credits";
    private const string UsageBody = """{"five_hour":{"utilization":42,"resets_at":1788624000}}""";

    // A value no real cookie has; the open organisation rides along as the console page sets it.
    private const string CookieSentinel = "sessionKey=SENTINEL-cookie-value-7f3a; lastActiveOrg=" + ConsoleOrg;
    private const string AgentSentinel = "Mozilla/5.0 SentinelAgent/1.0";

    private static readonly CapturedSession Session = new(CookieSentinel, AgentSentinel);

    private static readonly string OrganizationsAnswer = JsonSerializer.Serialize(new object[]
    {
        new { uuid = ConsoleOrg, capabilities = new[] { "api" } },
        new { uuid = ChatOrg, capabilities = new[] { "chat", "claude_max" } },
    });

    private sealed class FakeNetwork(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Cookie, string? Platform)> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = answer;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests)
            {
                Requests.Add((
                    request.Method,
                    request.RequestUri!.AbsolutePath,
                    request.Headers.TryGetValues("Cookie", out var cookie) ? string.Join(";", cookie) : null,
                    request.Headers.TryGetValues("anthropic-client-platform", out var platform) ? string.Join(" ", platform) : null));
            }
            return Task.FromResult(Answer(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status) { Content = new StringContent("") };

    private static HttpResponseMessage SiteAnswer(HttpRequestMessage request) => request.RequestUri!.AbsolutePath switch
    {
        "/api/organizations" => Json(OrganizationsAnswer),
        UsagePath => Json(UsageBody),
        CreditPath => Json("""{"amount":1840}"""),
        _ => Status(HttpStatusCode.NotFound),
    };

    /// <summary>The account's browser: counts every script it runs (each one would start it again).</summary>
    private sealed class FakeBrowser
    {
        public int Scripts;
        public int Releases;

        public Task<string> Run(string script, CancellationToken ct)
        {
            Interlocked.Increment(ref Scripts);
            var answer = script == ClaudeConsoleCreditScript.ListOrganizations()
                ? new Dictionary<string, object?> { ["status"] = "ok", ["body"] = OrganizationsAnswer, ["lastActiveOrg"] = ConsoleOrg }
                : script == ClaudeConsoleCreditScript.FetchCredits(CreditPath)
                    ? new Dictionary<string, object?> { ["status"] = "ok", ["body"] = """{"amount":1840}""" }
                    : new Dictionary<string, object?> { ["status"] = "ok", ["path"] = UsagePath, ["body"] = UsageBody };
            return Task.FromResult(JsonSerializer.Serialize(answer));
        }

        public Task<CapturedSession?> Capture(CancellationToken ct) => Task.FromResult<CapturedSession?>(Session);

        public Task Release()
        {
            Releases++;
            return Task.CompletedTask;
        }
    }

    private sealed record Rig(WebUsageSource Usage, ClaudeConsoleCreditSource Credit, FakeBrowser Browser, FakeNetwork Network);

    private static Rig Build()
    {
        var browser = new FakeBrowser();
        var network = new FakeNetwork(SiteAnswer);
        var descriptor = new WebSessionDescriptor(
            ProviderId: "claude", BaseUrl: "https://claude.ai/", SignInUrl: "https://claude.ai/login",
            AllowedHosts: ["claude.ai"], ProfileFolderName: "claude");
        var usage = new WebUsageSource(descriptor, new ClaudeUsageEndpoint(), browser.Run)
            .WithDirectRead(new WebUsageSource.DirectReadOptions(new ClaudeDirectReader(), browser.Capture, browser.Release, () => false, network));
        var credit = new ClaudeConsoleCreditSource(browser.Run, null, siteDirect: usage.HeldSessionHttp);
        return new Rig(usage, credit, browser, network);
    }

    private static AppSettings SettingsWithPath() => new() { WebUsagePaths = { ["claude"] = UsagePath } };

    [Fact]
    public async Task A_due_credit_read_starts_no_browser_while_the_cookies_are_held()
    {
        var rig = Build();
        await rig.Usage.FetchAsync(SettingsWithPath(), _ => { }, CancellationToken.None);
        Assert.Equal((1, 1), (rig.Browser.Scripts, rig.Browser.Releases));

        await rig.Credit.RefreshIfDueAsync();

        Assert.Equal(1, rig.Browser.Scripts);
        Assert.Equal(new ClaudeApiCredit(18.40m, "USD"), rig.Credit.Current);
        Assert.Equal(ClaudeCreditRoute.ClaudeSignIn, rig.Credit.CurrentRoute);
        Assert.Equal(["/api/organizations", CreditPath], rig.Network.Requests.Select(r => r.Path));
        Assert.All(rig.Network.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
        Assert.All(rig.Network.Requests, r => Assert.Equal(CookieSentinel, r.Cookie));
        Assert.All(rig.Network.Requests, r => Assert.Equal("web_claude_ai", r.Platform));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_refused_direct_credit_read_still_starts_no_browser(HttpStatusCode status)
    {
        var rig = Build();
        await rig.Usage.FetchAsync(SettingsWithPath(), _ => { }, CancellationToken.None);
        rig.Network.Answer = _ => Status(status);

        await rig.Credit.RefreshIfDueAsync();

        Assert.Equal(1, rig.Browser.Scripts);
        Assert.Null(rig.Credit.Current);
    }

    [Fact]
    public async Task Without_a_held_session_the_credit_is_read_in_the_browser_as_before()
    {
        var rig = Build();
        Assert.Null(rig.Usage.HeldSessionHttp());

        await rig.Credit.RefreshIfDueAsync();

        Assert.Equal(2, rig.Browser.Scripts); // organisation list and credit address, both as scripts
        Assert.Equal(new ClaudeApiCredit(18.40m, "USD"), rig.Credit.Current);
        Assert.Empty(rig.Network.Requests);
    }

    [Fact]
    public async Task A_closed_runner_lends_no_session()
    {
        var closed = false;
        var browser = new FakeBrowser();
        var network = new FakeNetwork(SiteAnswer);
        var usage = new WebUsageSource(
                new WebSessionDescriptor("claude", "https://claude.ai/", "https://claude.ai/login", ["claude.ai"], "claude"),
                new ClaudeUsageEndpoint(), browser.Run)
            .WithDirectRead(new WebUsageSource.DirectReadOptions(new ClaudeDirectReader(), browser.Capture, browser.Release, () => closed, network));
        await usage.FetchAsync(SettingsWithPath(), _ => { }, CancellationToken.None);
        Assert.NotNull(usage.HeldSessionHttp());

        closed = true;

        Assert.Null(usage.HeldSessionHttp());
    }

    [Fact]
    public async Task The_direct_credit_request_refuses_any_address_outside_the_credit_route()
    {
        var http = new DirectWebHttp(new Uri("https://claude.ai"), Session, new FakeNetwork(SiteAnswer));

        await Assert.ThrowsAsync<ArgumentException>(() => ClaudeConsoleCreditDirect.FetchCreditsAsync(http, UsagePath, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => ClaudeConsoleCreditDirect.FetchCreditsAsync(http, CreditPath + "/../messages", CancellationToken.None));
    }

    [Fact]
    public async Task The_direct_envelopes_match_the_scripts_for_sign_out_limit_and_html()
    {
        var network = new FakeNetwork(_ => Status(HttpStatusCode.Forbidden));
        var http = new DirectWebHttp(new Uri("https://claude.ai"), Session, network);

        // A refusal without a JSON body may come from a challenge page: not a clear answer.
        Assert.Equal("""{"status":"not_signed_in","code":"403","clear":false}""", await ClaudeConsoleCreditDirect.ListOrganizationsAsync(http, CancellationToken.None));

        network.Answer = _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":"forbidden"}""", Encoding.UTF8, "application/json") };
        Assert.Equal("""{"status":"not_signed_in","code":"403","clear":true}""", await ClaudeConsoleCreditDirect.ListOrganizationsAsync(http, CancellationToken.None));
        Assert.Equal("""{"status":"failed","code":"403","clear":true}""", await ClaudeConsoleCreditDirect.FetchCreditsAsync(http, CreditPath, CancellationToken.None));

        network.Answer = _ => Status(HttpStatusCode.TooManyRequests);
        Assert.Equal("""{"status":"blocked","code":"429"}""", await ClaudeConsoleCreditDirect.FetchCreditsAsync(http, CreditPath, CancellationToken.None));

        network.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };
        Assert.Equal("""{"status":"blocked","code":"html"}""", await ClaudeConsoleCreditDirect.FetchCreditsAsync(http, CreditPath, CancellationToken.None));

        network.Answer = SiteAnswer;
        using var listed = JsonDocument.Parse(await ClaudeConsoleCreditDirect.ListOrganizationsAsync(http, CancellationToken.None));
        Assert.Equal("ok", listed.RootElement.GetProperty("status").GetString());
        Assert.Equal(ConsoleOrg, listed.RootElement.GetProperty("lastActiveOrg").GetString());
    }
}
