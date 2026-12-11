using System.Diagnostics;
using System.Text.Json;
using AiUsage.Providers;

namespace AiUsage.Tests;

/// <summary>
/// Runs the discovery scripts against a canned site (a stubbed fetch) in Node, when Node is on the
/// path, and reads the envelope the way the app does. Without Node the behavioural checks have
/// nothing to run on and pass vacuously; the structural script tests next to them still apply.
/// </summary>
[Trait("Layer", "Integration")]
public class DiscoveryScriptBehaviourTests
{
    private const string Runner = """
        const fs = require('fs');
        const routes = JSON.parse(fs.readFileSync(process.argv[3], 'utf8'));
        globalThis.location = {origin: 'https://site.test', hostname: 'site.test', pathname: process.argv[7] || '/'};
        globalThis.navigator = {onLine: true};
        // The Gemini script reads its anti-forgery token, build label and language from the page itself.
        globalThis.window = {WIZ_global_data: JSON.parse(process.argv[4])};
        // The page the Gemini script reads its subscription tier from: its visible text leaves (a plain
        // string, or {label} for an element that only carries an aria-label), and optionally a usage
        // page heading whose row holds the given badge leaves (argv 6).
        const leaf = (t) => typeof t === 'string'
            ? {childElementCount: 0, textContent: t, getAttribute: () => null}
            : {childElementCount: 0, textContent: '', getAttribute: (n) => n === 'aria-label' ? t.label : null};
        const leaves = JSON.parse(process.argv[5] || '[]').map(leaf);
        const heading = process.argv[6] ? JSON.parse(process.argv[6]) : null;
        const h1 = leaf('Usage limits');
        const badges = (heading || []).map(leaf);
        const row = {querySelectorAll: () => [h1, ...badges]};
        h1.parentElement = row;
        h1.contains = (el) => el === h1;
        globalThis.document = {
            documentElement: {lang: 'de'},
            querySelectorAll: (sel) => sel === 'header h1' && heading ? [h1] : [],
            body: {querySelectorAll: () => [...leaves, ...(heading ? [h1, ...badges] : [])]},
        };
        globalThis.fetch = async (path, init) => {
            // A path with extra query parameters (the Gemini RPC adds the build label and language)
            // matches the route that names its fixed start.
            const key = routes[path] ? path : Object.keys(routes).find(k => path.startsWith(k + '&'));
            const r = routes[key] || {status: 404, body: ''};
            if (r.throws) throw new Error('network');
            // The Gemini usage RPC only answers a POST that carries the request literal and the token.
            if (key && key.includes('batchexecute')) {
                const body = String((init || {}).body || '');
                if ((init || {}).method !== 'POST' || !body.includes('f.req=') || !body.includes('at=tok')) return {status: 405, ok: false, text: async () => ''};
            }
            return {
                status: r.status,
                ok: r.status >= 200 && r.status < 300,
                headers: {get: (h) => h.toLowerCase() === 'content-type' ? (r.ct == null ? 'application/json' : r.ct) : null},
                json: async () => JSON.parse(r.body),
                text: async () => r.body,
            };
        };
        const script = fs.readFileSync(process.argv[2], 'utf8');
        Promise.resolve((0, eval)(script)).then(v => console.log(JSON.stringify(v)));
        """;

    private const string CodexOk =
        """{"rate_limits":{"primary":{"used_percent":12.5,"window_minutes":300},"secondary":{"used_percent":64,"window_minutes":10080}}}""";

    private const string ClaudeOk = """{"five_hour":{"utilization":30,"resets_at":1788624000}}""";

    private const string Uuid = "01234567-89ab-cdef-0123-456789abcdef";

    private static Route Json(string body) => new(200, body);

    private static Route Status(int status) => new(status, "");

    private sealed record Route(int Status, string Body, string? Ct = null);

    private const string SignedInPage = """{"SNlM0e":"tok","cfb2h":"boq_build"}""";

    private static string RunInNode(string script, Dictionary<string, Route> routes, string pageData = SignedInPage, object[]? pageLeaves = null, string[]? pageHeader = null, string pathname = "/")
    {
        var node = NodeLocator.Find() ?? throw new InvalidOperationException("node.exe not on PATH");

        using var directory = TestPaths.CreateDisposableDirectory("ai-usage-discovery-script");
        var runnerPath = Path.Combine(directory.Path, "runner.js");
        var scriptPath = Path.Combine(directory.Path, "script.js");
        var routesPath = Path.Combine(directory.Path, "routes.json");
        File.WriteAllText(runnerPath, Runner);
        File.WriteAllText(scriptPath, script);
        File.WriteAllText(routesPath, JsonSerializer.Serialize(routes.ToDictionary(
            pair => pair.Key,
            pair => new { status = pair.Value.Status, body = pair.Value.Body, ct = pair.Value.Ct })));

        var info = new ProcessStartInfo(node)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add(runnerPath);
        info.ArgumentList.Add(scriptPath);
        info.ArgumentList.Add(routesPath);
        info.ArgumentList.Add(pageData);
        info.ArgumentList.Add(JsonSerializer.Serialize(pageLeaves ?? []));
        info.ArgumentList.Add(pageHeader is null ? "" : JsonSerializer.Serialize(pageHeader));
        info.ArgumentList.Add(pathname);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(20_000));
        return output.Trim();
    }

    private static string Status_(string? envelope)
    {
        using var document = JsonDocument.Parse(envelope!);
        return document.RootElement.GetProperty("status").GetString()!;
    }

    [NodeFact]
    public void Codex_session_route_answering_500_reads_as_failed_not_signed_out()
    {
        var envelope = RunInNode(CodexDiscoveryScript.Discover(), new() { ["/api/auth/session"] = Status(500) });
        Assert.Equal("failed", Status_(envelope));
    }

    [NodeFact]
    public void Codex_session_route_answering_429_reads_as_blocked()
    {
        var envelope = RunInNode(CodexDiscoveryScript.Discover(), new() { ["/api/auth/session"] = Status(429) });
        Assert.Equal("blocked", Status_(envelope));
    }

    [NodeFact]
    public void Codex_session_route_answering_401_still_reads_as_signed_out()
    {
        var envelope = RunInNode(CodexDiscoveryScript.Discover(), new() { ["/api/auth/session"] = Status(401) });
        Assert.Equal("not_signed_in", Status_(envelope));
    }

    [NodeFact]
    public void Codex_session_route_answering_500_fails_the_direct_read_too()
    {
        var envelope = RunInNode(CodexDiscoveryScript.Fetch("/backend-api/codex/usage"), new() { ["/api/auth/session"] = Status(500) });
        Assert.Equal("failed", Status_(envelope));
    }

    [NodeFact]
    public void Codex_discovery_returns_every_json_candidate_and_the_reader_takes_the_first_that_parses()
    {
        var routes = new Dictionary<string, Route>
        {
            ["/api/auth/session"] = Json("""{"accessToken":"t","user":{}}"""),
            ["/backend-api/codex/usage"] = Json("""{"error":"new schema"}"""),
            ["/backend-api/codex/rate_limits"] = Json(CodexOk),
        };
        var envelope = RunInNode(CodexDiscoveryScript.Discover(), routes);
        using (var document = JsonDocument.Parse(envelope))
            Assert.Equal(2, document.RootElement.GetProperty("results").GetArrayLength());

        var source = NewSource(new CodexUsageEndpoint(() => DateTimeOffset.Parse("2026-09-18T20:00:00Z")), "codex", "chatgpt.com");
        var (result, path) = source.Interpret(envelope);
        Assert.Equal(WebUsageOutcome.Ok, result.Outcome);
        Assert.Equal("/backend-api/codex/rate_limits", path);
    }

    [NodeFact]
    public void Claude_discovery_returns_every_json_candidate_and_the_reader_takes_the_first_that_parses()
    {
        var routes = new Dictionary<string, Route>
        {
            ["/api/organizations"] = Json($$"""[{"uuid":"{{Uuid}}","capabilities":["chat"]}]"""),
            [$"/api/organizations/{Uuid}/usage"] = Json("""{"unknown":true}"""),
            [$"/api/organizations/{Uuid}/usage_limits"] = Json(ClaudeOk),
        };
        var envelope = RunInNode(ClaudeDiscoveryScript.Discover(), routes);
        var source = NewSource(new ClaudeUsageEndpoint(), "claude", "claude.ai");
        var (result, path) = source.Interpret(envelope);
        Assert.Equal(WebUsageOutcome.Ok, result.Outcome);
        Assert.Equal($"/api/organizations/{Uuid}/usage_limits", path);
    }

    [NodeFact]
    public void Claude_discovery_with_every_candidate_rate_limited_reads_as_blocked()
    {
        var routes = new Dictionary<string, Route>
        {
            ["/api/organizations"] = Json($$"""[{"uuid":"{{Uuid}}","capabilities":["chat"]}]"""),
            [$"/api/organizations/{Uuid}/usage"] = Status(429),
            [$"/api/organizations/{Uuid}/usage_limits"] = Status(429),
        };
        Assert.Equal("blocked", Status_(RunInNode(ClaudeDiscoveryScript.Discover(), routes)));
    }

    /// <summary>The answer of the usage RPC as the app's batch envelope: a length-prefixed JSON line whose
    /// <c>jSf9Qc</c> entry carries the usage payload as a JSON string.</summary>
    private static string GeminiEnvelope(string payload)
    {
        var line = "[[\"wrb.fr\",\"jSf9Qc\"," + JsonSerializer.Serialize(payload) + ",null,null,null,\"generic\"],[\"di\",117]]";
        return ")]}'\n\n" + line.Length + "\n" + line + "\n25\n[[\"e\",4,null,null,237]]";
    }

    [NodeFact]
    public void Gemini_discovery_posts_the_usage_rpc_and_the_reader_takes_the_payload()
    {
        var routes = new Dictionary<string, Route>
        {
            [GeminiDiscoveryScript.CandidatePaths[0]] = new(200, GeminiEnvelope("[2,[[2181,0.09,1,[[1792246090,287070000]]],[45607,0.05737659,2,[[1792652890,287184000]]]],false]"), "text/plain"),
        };
        var envelope = RunInNode(GeminiDiscoveryScript.Discover(), routes);
        var source = NewSource(new GeminiUsageEndpoint(), "gemini", "gemini.google.com");
        var (result, path) = source.Interpret(envelope);
        Assert.Equal(WebUsageOutcome.Ok, result.Outcome);
        Assert.Equal(GeminiDiscoveryScript.CandidatePaths[0], path);
    }

    [NodeFact]
    public void Gemini_direct_read_answers_the_same_payload()
    {
        var routes = new Dictionary<string, Route>
        {
            [GeminiDiscoveryScript.CandidatePaths[0]] = new(200, GeminiEnvelope("[2,[],false]"), "text/plain"),
        };
        using var document = JsonDocument.Parse(RunInNode(GeminiDiscoveryScript.Fetch(GeminiDiscoveryScript.CandidatePaths[0]), routes));
        Assert.Equal("ok", document.RootElement.GetProperty("status").GetString());
        Assert.Equal("[2,[],false]", document.RootElement.GetProperty("body").GetString());
    }

    [NodeFact]
    public void Gemini_page_without_an_anti_forgery_token_reads_as_signed_out_without_a_request()
    {
        var routes = new Dictionary<string, Route>
        {
            [GeminiDiscoveryScript.CandidatePaths[0]] = new(200, GeminiEnvelope("[2,[],false]"), "text/plain"),
        };
        Assert.Equal("not_signed_in", Status_(RunInNode(GeminiDiscoveryScript.Discover(), routes, pageData: "{}")));
        Assert.Equal("not_signed_in", Status_(RunInNode(GeminiDiscoveryScript.Fetch(GeminiDiscoveryScript.CandidatePaths[0]), routes, pageData: """{"SNlM0e":""}""")));
    }

    [NodeFact]
    public void Gemini_page_that_cannot_be_read_for_its_token_is_not_taken_for_a_signed_out_session()
    {
        var routes = new Dictionary<string, Route> { ["https://site.test/"] = Status(503) };
        Assert.Equal("failed", Status_(RunInNode(GeminiDiscoveryScript.Discover(), routes, pageData: "{}")));
        routes["https://site.test/"] = Status(429);
        Assert.Equal("blocked", Status_(RunInNode(GeminiDiscoveryScript.Discover(), routes, pageData: "{}")));
    }

    [NodeFact]
    public void Gemini_answer_without_the_usage_entry_reads_as_failed()
    {
        var routes = new Dictionary<string, Route>
        {
            [GeminiDiscoveryScript.CandidatePaths[0]] = new(200, ")]}'\n\n25\n[[\"e\",4,null,null,237]]", "text/plain"),
        };
        Assert.Equal("failed", Status_(RunInNode(GeminiDiscoveryScript.Discover(), routes)));
    }

    [NodeFact]
    public void Gemini_rpc_answering_401_reads_as_signed_out_and_429_as_blocked()
    {
        Assert.Equal("not_signed_in", Status_(RunInNode(GeminiDiscoveryScript.Discover(), new() { [GeminiDiscoveryScript.CandidatePaths[0]] = Status(401) })));
        Assert.Equal("blocked", Status_(RunInNode(GeminiDiscoveryScript.Discover(), new() { [GeminiDiscoveryScript.CandidatePaths[0]] = Status(429) })));
    }

    private static string? GeminiPlanOf(object[] pageLeaves, bool direct = false) => GeminiPlanRead(pageLeaves, direct: direct).Plan;

    private static (string? Plan, string? Source) GeminiPlanRead(
        object[] pageLeaves, string[]? pageHeader = null, string pathname = "/", bool direct = false)
    {
        var routes = new Dictionary<string, Route>
        {
            [GeminiDiscoveryScript.CandidatePaths[0]] = new(200, GeminiEnvelope("[2,[],false]"), "text/plain"),
        };
        var script = direct ? GeminiDiscoveryScript.Fetch(GeminiDiscoveryScript.CandidatePaths[0]) : GeminiDiscoveryScript.Discover();
        using var document = JsonDocument.Parse(RunInNode(script, routes, pageLeaves: pageLeaves, pageHeader: pageHeader, pathname: pathname));
        var root = document.RootElement;
        return (
            root.TryGetProperty("plan", out var plan) && plan.ValueKind == JsonValueKind.String ? plan.GetString() : null,
            root.TryGetProperty("planSource", out var source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null);
    }

    /// <summary>The live usage page (measured on a Pro account): the tier is a bare "PRO" badge in the row
    /// of the page heading, and "Google AI Pro" is written nowhere on it.</summary>
    [NodeFact]
    public void Gemini_reads_the_badge_next_to_the_usage_page_heading()
    {
        var read = GeminiPlanRead(["Gemini", "Usage limits", "1 % used", "Upgrade to AI Ultra"], pageHeader: ["PRO"], pathname: "/usage");

        Assert.Equal(("PRO", "usage-badge"), read);
        Assert.Equal(("ULTRA", "usage-badge"), GeminiPlanRead([], pageHeader: ["ULTRA"], pathname: "/usage", direct: true));
    }

    [NodeFact]
    public void Gemini_heading_badge_that_is_no_known_tier_is_passed_on_to_be_reported()
    {
        Assert.Equal(("MAX", "usage-badge"), GeminiPlanRead([], pageHeader: ["MAX"], pathname: "/usage"));
        // Mixed-case words and sentences next to a heading are no badge.
        Assert.Equal((null, "none"), GeminiPlanRead([], pageHeader: ["Beta feature info"], pathname: "/usage"));
    }

    [NodeFact]
    public void Gemini_heading_row_with_two_different_tiers_is_ambiguous_and_falls_back_to_other_sources()
    {
        Assert.Equal(("Google AI Pro", "dom-leaf"), GeminiPlanRead(["Google AI Pro"], pageHeader: ["PRO", "ULTRA"], pathname: "/usage"));
    }

    [NodeFact]
    public void Gemini_upper_case_tier_word_anywhere_counts_but_the_model_mode_Pro_does_not()
    {
        Assert.Equal(("PRO", "badge"), GeminiPlanRead(["Chat", "PRO"]));
        Assert.Equal((null, "none"), GeminiPlanRead(["Fast", "Thinking", "Pro"]));
    }

    [NodeFact]
    public void Gemini_label_that_is_exactly_the_product_name_counts_as_the_last_source()
    {
        Assert.Equal(("Google AI Ultra", "aria-label"), GeminiPlanRead([new { label = "Google AI Ultra" }]));
        Assert.Equal((null, "none"), GeminiPlanRead([new { label = "Upgrade to Google AI Ultra" }]));
    }

    [NodeFact]
    public void Gemini_page_without_a_tier_reports_source_none()
    {
        Assert.Equal((null, "none"), GeminiPlanRead(["Hello", "Neuer Chat"]));
        Assert.Equal((null, "none"), GeminiPlanRead(["Usage limits"], pageHeader: [], pathname: "/usage"));
    }

    [NodeFact]
    public void Gemini_discovery_and_direct_read_carry_the_tier_the_page_shows()
    {
        Assert.Equal("Google AI Pro", GeminiPlanOf(["Gemini", "  Google AI   Pro ", "Neuer Chat"]));
        Assert.Equal("Google AI Ultra", GeminiPlanOf(["Google AI Ultra"], direct: true));
    }

    [NodeFact]
    public void Gemini_tier_ignores_upgrade_offers_model_modes_and_other_Google_products()
    {
        Assert.Null(GeminiPlanOf(["Upgrade to Google AI Pro", "Pro", "Thinking", "Google AI Studio"]));
    }

    [NodeFact]
    public void Gemini_page_naming_two_tiers_reads_as_no_tier_rather_than_a_guess()
    {
        Assert.Null(GeminiPlanOf(["Google AI Pro", "Google AI Ultra"]));
    }

    [NodeFact]
    public void Gemini_tier_read_from_the_page_reaches_the_snapshot_as_the_plan()
    {
        var routes = new Dictionary<string, Route>
        {
            [GeminiDiscoveryScript.CandidatePaths[0]] = new(200, GeminiEnvelope("[2,[[2181,0.09,1,[[1792246090,287070000]]]],false]"), "text/plain"),
        };
        var envelope = RunInNode(GeminiDiscoveryScript.Discover(), routes, pageLeaves: ["Google AI Pro"]);
        var (result, _) = NewSource(new GeminiUsageEndpoint(), "gemini", "gemini.google.com").Interpret(envelope);
        Assert.Equal("Pro", AiUsage.Services.PlanTier.Normalize(result.PlanType));
    }

    private static WebUsageSource NewSource(IWebUsageEndpoint endpoint, string id, string host) =>
        new(new AiUsage.Web.WebSessionDescriptor(
                ProviderId: id, BaseUrl: "https://" + host + "/", SignInUrl: "https://" + host + "/",
                AllowedHosts: [host], ProfileFolderName: id),
            endpoint, (_, _) => Task.FromResult(""));
}
