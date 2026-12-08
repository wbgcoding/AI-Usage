using System.Net;
using System.Net.Http;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>The list of addresses the app contacted today: hosts only, counted, in memory, one day long.</summary>
[Trait("Layer", "Logic")]
public class NetworkActivityLogTests
{
    private static TestClock ClockAt(string local) =>
        new(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture));

    [Theory]
    [InlineData("https://API.Example.com:8443/v1/usage?token=secret#frag", "api.example.com")]
    [InlineData("http://user:pw" + "@host.test/path", "host.test")]
    [InlineData("Example.COM", "example.com")]
    [InlineData("example.com.", "example.com")]
    public void Only_the_lower_case_host_is_kept(string input, string expected) =>
        Assert.Equal(expected, NetworkActivityLog.NormalizeHost(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_is_recorded_for_an_empty_address(string? input)
    {
        var log = new NetworkActivityLog(ClockAt("2026-12-06 10:00"));
        log.Record(input);
        Assert.Empty(log.Snapshot());
    }

    [Fact]
    public void A_contact_is_counted_and_the_last_time_kept_newest_first()
    {
        var clock = ClockAt("2026-12-06 10:00");
        var log = new NetworkActivityLog(clock);
        log.Record(new Uri("https://a.example/one?x=1"));
        clock.Advance(TimeSpan.FromMinutes(5));
        log.Record(new Uri("https://b.example/two"));
        clock.Advance(TimeSpan.FromMinutes(5));
        log.Record("A.example");

        var entries = log.Snapshot();

        Assert.Equal(["a.example", "b.example"], entries.Select(e => e.Host));
        Assert.Equal(2, entries[0].Count);
        Assert.Equal(1, entries[1].Count);
        Assert.Equal(new DateTime(2026, 12, 6, 10, 10, 0), entries[0].LastLocal);
    }

    [Fact]
    public void The_list_starts_over_after_local_midnight()
    {
        var clock = ClockAt("2026-12-06 23:50");
        var log = new NetworkActivityLog(clock);
        log.Record("a.example");
        Assert.Single(log.Snapshot());

        clock.Advance(TimeSpan.FromMinutes(20));

        Assert.Empty(log.Snapshot());
        log.Record("b.example");
        Assert.Equal(["b.example"], log.Snapshot().Select(e => e.Host));
    }

    [Fact]
    public void More_than_the_cap_of_distinct_hosts_is_not_recorded_but_known_ones_keep_counting()
    {
        var log = new NetworkActivityLog(ClockAt("2026-12-06 10:00"));
        for (var i = 0; i < NetworkActivityLog.MaxHosts + 20; i++)
            log.Record($"h{i}.example");
        log.Record("h0.example");

        var entries = log.Snapshot();

        Assert.Equal(NetworkActivityLog.MaxHosts, entries.Count);
        Assert.Equal(2, entries.Single(e => e.Host == "h0.example").Count);
    }

    [Fact]
    public async Task The_handler_records_the_host_of_each_request_and_passes_it_on()
    {
        var log = new NetworkActivityLog(ClockAt("2026-12-06 10:00"));
        using var client = new HttpClient(new ActivityHandler(new Answer(), log));

        using var response = await client.GetAsync("https://Api.Example.com/secret/path?token=abc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = Assert.Single(log.Snapshot());
        Assert.Equal("api.example.com", entry.Host);
        Assert.Equal(1, entry.Count);
    }

    [Fact]
    public void The_log_holds_no_member_that_could_carry_more_than_a_host()
    {
        var members = typeof(ContactEntry).GetProperties().Select(p => p.Name).Order().ToList();
        Assert.Equal(["Count", "Group", "Host", "LastLocal"], members.Where(m => m != "EqualityContract"));
    }

    [Theory]
    [InlineData(null, "app")]
    [InlineData("", "app")]
    [InlineData("  ", "app")]
    [InlineData("claude", "claude")]
    [InlineData("Claude#2", "claude")]
    [InlineData("claude#2~console", "claude")]
    [InlineData("claude~console", "claude")]
    [InlineData("#2", "app")]
    public void A_group_is_the_lower_case_provider_without_account_or_console_suffix(string? input, string expected) =>
        Assert.Equal(expected, NetworkActivityLog.NormalizeGroup(input));

    [Fact]
    public void The_same_host_is_counted_apart_per_group()
    {
        var clock = ClockAt("2026-12-06 10:00");
        var log = new NetworkActivityLog(clock);
        log.Record("accounts.google.com", "gemini");
        log.Record("accounts.google.com", "gemini");
        log.Record("accounts.google.com", "claude#2");
        log.Record("accounts.google.com");

        var entries = log.Snapshot();

        Assert.Equal(3, entries.Count);
        Assert.Equal(2, entries.Single(e => e.Group == "gemini").Count);
        Assert.Equal(1, entries.Single(e => e.Group == "claude").Count);
        Assert.Equal(1, entries.Single(e => e.Group == NetworkActivityLog.AppGroup).Count);
    }

    [Fact]
    public async Task The_handler_files_a_request_under_the_group_it_was_made_for()
    {
        var log = new NetworkActivityLog(ClockAt("2026-12-06 10:00"));
        using var client = new HttpClient(new ActivityHandler(new Answer(), log, "codex"));

        using var response = await client.GetAsync("https://chatgpt.com/backend-api/me");

        var entry = Assert.Single(log.Snapshot());
        Assert.Equal("codex", entry.Group);
        Assert.Equal("chatgpt.com", entry.Host);
    }

    [Theory]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Image, true)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Media, true)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Font, true)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Document, false)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Script, false)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Stylesheet, false)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Fetch, false)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.XmlHttpRequest, false)]
    [InlineData(Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext.Other, false)]
    public void Only_pictures_clips_and_fonts_count_as_decoration(
        Microsoft.Web.WebView2.Core.CoreWebView2WebResourceContext context, bool expected) =>
        Assert.Equal(expected, AiUsage.Web.WebActivityRecorder.IsDecoration(context));

    /// <summary>Only the hidden reader skips decoration: a person's sign-in page must look as it does.</summary>
    [Fact]
    public void Only_the_hidden_reader_skips_decoration()
    {
        var root = Path.Combine(RepoRoot.Find(), "src", "AiUsage");
        var hidden = File.ReadAllText(Path.Combine(root, "Web", "WebSessionScriptRunner.cs"));
        var signIn = File.ReadAllText(Path.Combine(root, "Views", "SignInWindow.xaml.cs"));

        Assert.Contains("WebActivityRecorder.Attach(webView.CoreWebView2, _providerId, skipDecoration: true)", hidden, StringComparison.Ordinal);
        Assert.DoesNotContain("skipDecoration", signIn, StringComparison.Ordinal);
    }

    [Fact]
    public void A_browser_request_is_filed_under_its_provider_and_only_web_addresses_count()
    {
        var log = new NetworkActivityLog(ClockAt("2026-12-06 10:00"));

        AiUsage.Web.WebActivityRecorder.RecordUri(log, "https://claude.ai/api/organizations", "claude#2");
        AiUsage.Web.WebActivityRecorder.RecordUri(log, "about:blank", "claude#2");

        var entry = Assert.Single(log.Snapshot());
        Assert.Equal(("claude", "claude.ai"), (entry.Group, entry.Host));
    }

    private sealed class Answer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    /// <summary>A clock whose local time zone is UTC, so the given time is the local time.</summary>
    private sealed class TestClock(DateTime local) : TimeProvider
    {
        private DateTimeOffset _now = new(DateTime.SpecifyKind(local, DateTimeKind.Utc));

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
