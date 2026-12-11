using System.Net.Http;
using System.Text.Json;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Web;

namespace AiUsage.Providers;

public enum WebUsageOutcome { Ok, NotSignedIn, Blocked, Failed }

/// <param name="SessionSignedIn">True whenever the site's own session route handed out a key and
/// the usage address answered with JSON - the session is signed in even when that answer's shape is
/// one the parser does not know yet, so the sign-out button must not vanish with the numbers.</param>
/// <param name="PlanType">The subscription tier as the provider's own response words it - read from a
/// field of an answer the read already fetched, never from a request of its own; null when the
/// answer carries none. <see cref="Services.PlanTier"/> turns it into the name the tile shows.</param>
public sealed record WebUsageResult(
    WebUsageOutcome Outcome, IReadOnlyList<UsageWindow> Windows, string? AccountLabel = null, bool SessionSignedIn = false,
    string? PlanType = null, ClaudeExtraUsage? Extra = null)
{
    public static readonly WebUsageResult NotSignedIn = new(WebUsageOutcome.NotSignedIn, []);
    public static readonly WebUsageResult Blocked = new(WebUsageOutcome.Blocked, []);
    public static readonly WebUsageResult Failed = new(WebUsageOutcome.Failed, []);
}

/// <summary>
/// The provider-neutral half of a web-backed provider's read path: discovers the real usage
/// endpoint once, caches it in settings, and re-fetches it directly on every later call. Never
/// reads, stores or logs the session cookie itself - only the JSON the endpoint itself returns.
/// The other half - what to fetch and how to parse the response - arrives as an
/// <see cref="IWebUsageEndpoint"/>, so this class names no provider at all.
/// </summary>
public sealed class WebUsageSource
{
    // A discovery answer names at most the provider's own candidate paths; a page that returns more
    // than this is not describing a walk the app made, so the rest never reaches the log.
    private const int MaxLoggedAttempts = 10;

    private readonly Func<string, CancellationToken, Task<string>> _executeScript;
    private readonly IWebUsageEndpoint _endpoint;
    private readonly Action<string>? _log;
    // The kind of the last thrown read that was logged: a session that keeps failing the same way
    // writes one line, not one per tick.
    private string? _loggedFailureKind;
    // The outcome the last answered read was logged with; a change is logged once, not every read.
    private WebUsageOutcome? _loggedOutcome = WebUsageOutcome.Ok;
    // Where the page script found the subscription tier on the last read that was logged.
    private string? _loggedPlanSource;
    private readonly AccountExtrasCache _extras;

    // The account ids a discovered usage path carries (the Claude organisation, Cursor's account).
    // Kept in memory only: settings.json stores the path with {org}/{sub} placeholders, so a copy of
    // that file or a backup never carries an account id. Filled by a discovery or by an older file's
    // raw path; a stored placeholder with no id here is rediscovered.
    private string? _organizationId;
    private string? _accountId;

    // The direct read (see DirectReadRoutes): the cookies one browser read handed over, in memory only,
    // and the last state a line was written for, so a steady direct read logs once, not every tick.
    private DirectReadOptions? _direct;
    // Volatile: a companion read (the Claude Console credit) borrows it from another thread.
    private volatile CapturedSession? _session;
    private string? _loggedDirectState;

    /// <summary>What a route needs to read without a browser: its own requests, the way to take the
    /// session's cookies out of the browser after a read that worked, and the way to release that
    /// browser at once. <paramref name="Handler"/> is a test's fake network.</summary>
    internal sealed record DirectReadOptions(
        IDirectWebReader Reader,
        Func<CancellationToken, Task<CapturedSession?>> Capture,
        Func<Task> Release,
        Func<bool>? IsClosed = null,
        HttpMessageHandler? Handler = null);

    /// <summary>Lets this source read directly after a browser read, when its provider is on
    /// <see cref="DirectReadRoutes"/>. Returns this instance.</summary>
    internal WebUsageSource WithDirectRead(DirectReadOptions options)
    {
        _direct = options;
        return this;
    }

    /// <summary>A client on the provider's own site with the cookies the last browser read handed over,
    /// for a companion read of the same account (the Claude Console credit) that must not start the
    /// released browser again. Null while no session is held or the session's runner is closed. The
    /// cookies stay in memory; a refused answer there is the companion's to judge, the usage read keeps
    /// its own fallback.</summary>
    internal DirectWebHttp? HeldSessionHttp()
    {
        var options = _direct;
        if (options is null || !DirectReadRoutes.IsEnabled(Descriptor.ProviderId) || options.IsClosed?.Invoke() == true)
            return null;

        return _session is { } session ? new DirectWebHttp(options.Reader.BaseUri, session, options.Handler, Descriptor.ProviderId) : null;
    }

    /// <summary>Which provider this instance reads for - carried mainly so callers and future
    /// providers have one place to confirm which session a given instance belongs to.</summary>
    public WebSessionDescriptor Descriptor { get; }

    /// <param name="descriptor">Identifies which provider's web session this instance reads.</param>
    /// <param name="endpoint">This provider's own scripts, path allow-list and response shape.</param>
    /// <param name="executeScript">Runs a script in the hidden, signed-in WebView2 session (see
    /// Web/WebViewHost.cs) and returns its result's JSON text - production wraps
    /// CoreWebView2.ExecuteScriptAsync; a test injects a canned envelope instead, so everything
    /// below this line is testable without a live browser.</param>
    /// <param name="log">Optional: receives one line per discovery run naming each candidate path
    /// and the status code it answered with. Never a response body, a cookie or a token - just
    /// enough for the app's own log to say which address exists today.</param>
    public WebUsageSource(
        WebSessionDescriptor descriptor,
        IWebUsageEndpoint endpoint,
        Func<string, CancellationToken, Task<string>> executeScript,
        Action<string>? log = null,
        TimeProvider? timeProvider = null)
    {
        _extras = new AccountExtrasCache(timeProvider);
        Descriptor = descriptor;
        _executeScript = executeScript;
        _endpoint = endpoint;
        _log = log;
    }

    public async Task<WebUsageResult> FetchAsync(AppSettings settings, Action<AppSettings> save, CancellationToken ct)
    {
        var accountKey = Descriptor.ProviderId;
        if (settings.WebUsagePaths.TryGetValue(accountKey, out var storedPath) && storedPath is { Length: > 0 })
        {
            // An older file holds the raw id: take it into memory and store the placeholder form.
            var (placeholderPath, pathOrg, pathAccount) = ToPlaceholderPath(storedPath);
            _organizationId = pathOrg ?? _organizationId;
            _accountId = pathAccount ?? _accountId;
            if (placeholderPath != storedPath)
            {
                settings.WebUsagePaths[accountKey] = placeholderPath;
                save(settings);
            }

            var cachedPath = FillPlaceholders(placeholderPath, _organizationId, _accountId);
            if (cachedPath is null)
            {
                // The id is not known in this session yet: the discovery below finds it again.
            }
            else if (!_endpoint.IsAllowedUsagePath(cachedPath))
            {
                // A stored path outside the allow-list is treated as poisoned, never handed to
                // Fetch: drop it and fall through to a fresh discovery.
                settings.WebUsagePaths.Remove(accountKey);
                save(settings);
            }
            else
            {
                var held = _extras.Current();
                var (envelopeJson, (cached, _)) = await RunEnvelopeAsync(
                    _endpoint.Fetch(cachedPath, held), (reader, http, token) => reader.FetchAsync(cachedPath, held, http, token), ct);
                switch (cached.Outcome)
                {
                    case WebUsageOutcome.NotSignedIn:
                        ForgetSession();
                        break;
                    case WebUsageOutcome.Ok:
                        // What this read fetched is held from now on; what it left out comes from the hold.
                        if (envelopeJson is not null)
                            RememberExtras(envelopeJson);
                        cached = cached with { AccountLabel = cached.AccountLabel ?? held.Email, PlanType = cached.PlanType ?? held.Plan };
                        break;
                }

                if (cached.Outcome != WebUsageOutcome.Failed)
                    return cached;
            }
            // A cached path that stopped answering, or one that failed the allow-list, is
            // re-discovered below rather than trusted forever - the API can change shape without
            // this app ever being told.
        }

        // A discovery starts over: whatever was held may belong to a session that has changed.
        _extras.Clear();
        var (result, discoveredPath) = await RunDiscoveryAsync(ct);
        if (result.Outcome == WebUsageOutcome.NotSignedIn)
            ForgetSession();
        if (result.Outcome == WebUsageOutcome.Ok && discoveredPath is not null)
        {
            var (placeholderPath, discoveredOrg, discoveredAccount) = ToPlaceholderPath(discoveredPath);
            _organizationId = discoveredOrg ?? _organizationId;
            _accountId = discoveredAccount ?? _accountId;
            settings.WebUsagePaths[accountKey] = placeholderPath;
            save(settings);
        }
        return result;
    }

    /// <summary>The next sign-in may be another account or organisation: its ids, cookies and extras
    /// are found again instead of reusing this session's.</summary>
    private void ForgetSession()
    {
        _extras.Clear();
        _organizationId = null;
        _accountId = null;
        _session = null;
    }

    private const string OrganizationPlaceholder = "{org}";
    private const string AccountPlaceholder = "{sub}";

    /// <summary>The path with its account ids swapped for <c>{org}</c> (a 36-character id as a path
    /// segment) and <c>{sub}</c> (the value of a <c>user</c> query parameter), plus the ids found.
    /// A path without ids comes back unchanged.</summary>
    internal static (string Path, string? OrganizationId, string? AccountId) ToPlaceholderPath(string path)
    {
        string? organizationId = null;
        string? accountId = null;

        var queryStart = path.IndexOf('?');
        var pathPart = queryStart < 0 ? path : path[..queryStart];
        var segments = pathPart.Split('/');
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i].Length == 36 && segments[i].All(c => char.IsAsciiHexDigit(c) || c == '-'))
            {
                organizationId = segments[i];
                segments[i] = OrganizationPlaceholder;
            }
        }

        var result = string.Join('/', segments);
        if (queryStart >= 0)
        {
            var pairs = path[(queryStart + 1)..].Split('&');
            for (var i = 0; i < pairs.Length; i++)
            {
                if (pairs[i].StartsWith("user=", StringComparison.Ordinal) && pairs[i].Length > "user=".Length
                    && pairs[i] != "user=" + AccountPlaceholder)
                {
                    accountId = pairs[i]["user=".Length..];
                    pairs[i] = "user=" + AccountPlaceholder;
                }
            }

            result += "?" + string.Join('&', pairs);
        }

        return (result, organizationId, accountId);
    }

    /// <summary>The path with the held ids put back; null when it names a placeholder whose id is not
    /// known.</summary>
    internal static string? FillPlaceholders(string path, string? organizationId, string? accountId)
    {
        if (path.Contains(OrganizationPlaceholder, StringComparison.Ordinal))
        {
            if (organizationId is null)
                return null;
            path = path.Replace(OrganizationPlaceholder, organizationId, StringComparison.Ordinal);
        }

        if (path.Contains(AccountPlaceholder, StringComparison.Ordinal))
        {
            if (accountId is null)
                return null;
            path = path.Replace(AccountPlaceholder, accountId, StringComparison.Ordinal);
        }

        return path;
    }

    private void RememberExtras(string envelopeJson)
    {
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
                _extras.Store(ReadPlan(root), ReadAccountLabel(root), ReadGrokBot(root));
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>The Grok Bot answer a Cursor read fetched, rebuilt from its two values so that what is
    /// held (and later written back into a script) is a JSON object this app made, never page text:
    /// a finite percentage, and a reset that is a short string or a finite number.</summary>
    private static string? ReadGrokBot(JsonElement root)
    {
        if (!root.TryGetProperty("grokBot", out var grokBot) || grokBot.ValueKind != JsonValueKind.Object
            || !grokBot.TryGetProperty("usagePercent", out var percentEl) || percentEl.ValueKind != JsonValueKind.Number
            || !percentEl.TryGetDouble(out var percent) || !double.IsFinite(percent))
            return null;

        object? reset = null;
        if (grokBot.TryGetProperty("nextResetTimestampUtc", out var resetEl))
        {
            if (resetEl.ValueKind == JsonValueKind.String && resetEl.GetString() is { Length: <= 64 } text)
                reset = text;
            else if (resetEl.ValueKind == JsonValueKind.Number && resetEl.TryGetDouble(out var number) && double.IsFinite(number))
                reset = number;
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["usagePercent"] = percent, ["nextResetTimestampUtc"] = reset });
    }

    private async Task<(WebUsageResult Result, string? Path)> RunDiscoveryAsync(CancellationToken ct)
    {
        var (envelopeJson, result) = await RunEnvelopeAsync(
            _endpoint.Discover(), (reader, http, token) => reader.DiscoverAsync(http, token), ct);
        if (envelopeJson is not null && result.Result.Outcome == WebUsageOutcome.Failed && !result.Result.SessionSignedIn)
            ReportMovedEndpoint(envelopeJson);
        // Held like a cached read's, so the next cached read does not fetch plan and email again.
        if (envelopeJson is not null && result.Result.Outcome == WebUsageOutcome.Ok)
            RememberExtras(envelopeJson);
        if (_log is not null && envelopeJson is not null)
        {
            var attempts = ReadAttempts(envelopeJson);
            if (attempts.Length > 0)
                _log($"{Descriptor.ProviderId}: usage endpoint discovery tried {attempts}");

            // Cursor's answers differ by plan - one shape line per collected candidate shows which
            // fields a live run actually got, without ever writing a value out of the body itself.
            foreach (var (path, body) in ReadResultEntries(envelopeJson))
                _log($"{Descriptor.ProviderId}: usage response shape {MaskIds(path)} {DescribeShape(body)}");

            // A signed-in answer the parser could not read: its key layout (never a value) is what
            // fixing the parser needs, and this is the only place that ever sees it.
            if (result.Result.Outcome == WebUsageOutcome.Failed && result.Result.SessionSignedIn
                && ReadSingleBody(envelopeJson) is { } single)
                _log($"{Descriptor.ProviderId}: unread usage response shape {MaskIds(single.Path)} {DescribeShape(single.Body)}");
        }

        return result;
    }

    /// <summary>The provider's name as the change line words it: its id, up to a further account's
    /// "#" suffix, with a capital first letter ("claude#2" reads "Claude").</summary>
    private string ProviderName
    {
        get
        {
            var id = Descriptor.ProviderId.Split('#')[0];
            return id.Length == 0 ? "Provider" : char.ToUpperInvariant(id[0]) + id[1..];
        }
    }

    /// <summary>A discovery walk that ended without any answer because every candidate address replied
    /// "not found": the provider moved its usage endpoint, which only an adaptation of the candidate
    /// list fixes. A walk with a single other reply (a sign-out, a rate limit, a server error, a
    /// connection that never got through) is not that and says nothing here.</summary>
    private void ReportMovedEndpoint(string envelopeJson)
    {
        var attempts = ReadAttemptList(envelopeJson);
        if (attempts.Count == 0 || !attempts.All(attempt => attempt.EndsWith(" 404", StringComparison.Ordinal)))
            return;

        var paths = string.Join(", ", attempts.Select(attempt => MaskIds(attempt[..attempt.LastIndexOf(' ')])));
        ReadChangeLog.Report(ProviderName, $"every usage address answered with HTTP 404 ({paths}); the endpoint has probably moved.");
    }

    /// <summary>A usage path with every id-like part replaced by <c>{id}</c>: a GUID, or any path
    /// segment or query value of 16 or more letters, digits, underscores and hyphens. The path of the
    /// Claude usage read carries the organisation id and Cursor's carries the account id; neither may
    /// reach the log.</summary>
    internal static string MaskIds(string path)
    {
        var queryStart = path.IndexOf('?');
        var pathPart = queryStart < 0 ? path : path[..queryStart];
        var masked = string.Join('/', pathPart.Split('/').Select(segment => IsIdLike(segment) ? "{id}" : segment));
        if (queryStart < 0)
            return masked;

        var query = string.Join('&', path[(queryStart + 1)..].Split('&').Select(pair =>
        {
            var equals = pair.IndexOf('=');
            return equals < 0 ? pair : pair[..(equals + 1)] + "{id}";
        }));
        return masked + "?" + query;
    }

    private static bool IsIdLike(string segment) =>
        Guid.TryParse(segment, out _)
        || (segment.Length >= 16 && segment.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'));

    private const int MaxLoggedNameLength = 40;

    /// <summary>A property name from an external response, safe for the log: <c>{id}</c> for a GUID,
    /// an email address or a long unbroken token with digits (an account or organisation id keying
    /// the body), otherwise cut to a short length with every non-printable character replaced. A long
    /// hyphenated name such as a model name stays readable.</summary>
    private static string CleanName(string name)
    {
        if (name.Contains('@') || Guid.TryParse(name, out _)
            || (name.Length >= 16 && !name.Contains('-') && name.Any(char.IsAsciiDigit) && IsIdLike(name)))
            return "{id}";

        var shortened = name.Length > MaxLoggedNameLength ? name[..MaxLoggedNameLength] : name;
        return string.Create(shortened.Length, shortened, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = AccountLabels.IsPrintable(source[i]) ? source[i] : '?';
        });
    }

    /// <summary>The one path/body pair a first-answer-wins discovery returns, only when the path is
    /// one of this provider's own allowed usage paths.</summary>
    private (string Path, string Body)? ReadSingleBody(string envelopeJson)
    {
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("body", out var bodyEl) || bodyEl.ValueKind != JsonValueKind.String)
                return null;

            var path = pathEl.GetString();
            return path is not null && _endpoint.IsAllowedUsagePath(path) ? (path, bodyEl.GetString() ?? "") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The path/body pairs a discovery script collected (see
    /// <see cref="CursorDiscoveryScript.Discover"/>), for <see cref="DescribeShape"/> to describe -
    /// only entries whose path is one of this provider's own allowed usage paths, capped the same way
    /// <see cref="ReadAttempts"/> caps its own list.</summary>
    private List<(string Path, string Body)> ReadResultEntries(string envelopeJson)
    {
        var entries = new List<(string Path, string Body)>();
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
                return entries;

            foreach (var entry in results.EnumerateArray().Take(MaxLoggedAttempts))
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String
                    || !entry.TryGetProperty("body", out var bodyEl) || bodyEl.ValueKind != JsonValueKind.String)
                    continue;

                var path = pathEl.GetString();
                if (path is null || !_endpoint.IsAllowedUsagePath(path))
                    continue;

                entries.Add((path, bodyEl.GetString() ?? ""));
            }
        }
        catch (JsonException)
        {
        }
        return entries;
    }

    // Bounds for DescribeShape's own output - a future API returning a huge or deeply nested body
    // must never grow the log unbounded, and two levels is already enough to show a per-model object
    // like Cursor's candidate responses nest their numbers under.
    private const int MaxShapeEntries = 20;
    private const int MaxShapeDepth = 2;

    /// <summary>One usage response body's shape, as a flat line of field names and value kinds only -
    /// "gpt-5:{numRequests:number,maxRequestUsage:null}, startOfMonth:string" - proving what fields a
    /// live response actually carries without ever writing a value, a number or a string content into
    /// the log. At most <see cref="MaxShapeDepth"/> levels deep and <see cref="MaxShapeEntries"/>
    /// entries total, so a huge or deeply nested response cannot grow the log unbounded. Internal, not
    /// private: this class's own testable surface runs through <c>InternalsVisibleTo</c>, the same as
    /// <see cref="Interpret"/>.</summary>
    internal static string DescribeShape(string bodyJson)
    {
        try
        {
            using var document = JsonDocument.Parse(bodyJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return "";

            var budget = MaxShapeEntries;
            return string.Join(", ", DescribeProperties(document.RootElement, depth: 1, ref budget));
        }
        catch (JsonException)
        {
            return "";
        }
    }

    private static List<string> DescribeProperties(JsonElement obj, int depth, ref int budget)
    {
        var entries = new List<string>();
        foreach (var property in obj.EnumerateObject())
        {
            if (budget <= 0)
                break;
            budget--;

            entries.Add(property.Value.ValueKind == JsonValueKind.Object && depth < MaxShapeDepth
                ? $"{CleanName(property.Name)}:{{{string.Join(",", DescribeProperties(property.Value, depth + 1, ref budget))}}}"
                : $"{CleanName(property.Name)}:{ShapeKindName(property.Value.ValueKind)}");
        }
        return entries;
    }

    private static string ShapeKindName(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Number => "number",
        JsonValueKind.String => "string",
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.Null => "null",
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        _ => "unknown",
    };

    /// <summary>The candidate/status pairs a discovery script reports back, as one flat line. The page
    /// itself shapes this answer, so only entries of the exact expected form survive: one of this
    /// provider's own allowed paths, a space, and a three-digit status code. Anything else is dropped
    /// rather than written into the log.</summary>
    private string ReadAttempts(string envelopeJson) =>
        string.Join(", ", ReadAttemptList(envelopeJson)
            .Select(entry => MaskIds(entry[..entry.LastIndexOf(' ')]) + entry[entry.LastIndexOf(' ')..]));

    /// <summary>The entries of <see cref="ReadAttempts"/> before they are masked and joined.</summary>
    private List<string> ReadAttemptList(string envelopeJson)
    {
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("attempts", out var attempts)
                || attempts.ValueKind != JsonValueKind.Array)
                return [];

            return attempts.EnumerateArray()
                .Where(entry => entry.ValueKind == JsonValueKind.String)
                .Select(entry => entry.GetString())
                .OfType<string>()
                .Where(IsPathAndStatus)
                .Take(MaxLoggedAttempts)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>"&lt;an allowed usage path&gt; &lt;three-digit status&gt;" and nothing else.</summary>
    private bool IsPathAndStatus(string? entry)
    {
        if (entry is null)
            return false;

        var separator = entry.LastIndexOf(' ');
        if (separator <= 0 || entry.Length - separator - 1 != 3)
            return false;

        var status = entry.AsSpan(separator + 1);
        foreach (var digit in status)
        {
            if (!char.IsAsciiDigit(digit))
                return false;
        }

        return _endpoint.IsAllowedUsagePath(entry[..separator]);
    }

    /// <summary>Runs one script and hands back both the raw envelope (null when the call itself
    /// failed) and its interpretation, so a caller that wants more out of the envelope than the
    /// result does not have to run the script twice.</summary>
    private async Task<(string? EnvelopeJson, (WebUsageResult Result, string? Path) Result)> RunEnvelopeAsync(
        string script, Func<IDirectWebReader, DirectWebHttp, CancellationToken, Task<string>>? direct, CancellationToken ct)
    {
        var directOptions = direct is not null && _direct is not null && DirectReadRoutes.IsEnabled(Descriptor.ProviderId)
            ? _direct
            : null;
        if (directOptions is not null && _session is { } session)
        {
            if (directOptions.IsClosed?.Invoke() == true)
            {
                _session = null;
            }
            else
            {
                try
                {
                    var directEnvelope = await direct!(directOptions.Reader, new DirectWebHttp(directOptions.Reader.BaseUri, session, directOptions.Handler, Descriptor.ProviderId), ct);
                    LogDirectState("direct read ok");
                    _loggedFailureKind = null;
                    var direct1 = Interpret(directEnvelope);
                    LogOutcomeChange(direct1.Result.Outcome, directEnvelope);
                    return (directEnvelope, direct1);
                }
                catch (DirectReadFallbackException ex)
                {
                    // The cookies are dropped with the first answer that does not look like the signed-in
                    // site; the browser read below re-captures them.
                    _session = null;
                    LogDirectState($"direct read fallback ({ex.Reason})");
                }
            }
        }

        string envelopeJson;
        try
        {
            envelopeJson = await _executeScript(script, ct);
        }
        // Only the caller's own cancellation propagates: a hidden session closed under a running read
        // throws one of its own, which is a failed read like any other.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Without a line a thrown read (a start navigation that failed, a timeout) looks exactly
            // like a site that never answered. The exception type only, never its message.
            var kind = ex.GetType().Name;
            if (_log is not null && kind != _loggedFailureKind)
            {
                _loggedFailureKind = kind;
                _log($"{Descriptor.ProviderId}: web read failed ({kind})");
            }
            return (null, (WebUsageResult.Failed, null));
        }

        _loggedFailureKind = null;
        var interpreted = Interpret(envelopeJson);
        LogOutcomeChange(interpreted.Result.Outcome, envelopeJson);
        LogPlanSource(envelopeJson);
        if (directOptions is not null && interpreted.Result.Outcome == WebUsageOutcome.Ok)
            await TakeOverSessionAsync(directOptions, ct);
        return (envelopeJson, interpreted);
    }

    /// <summary>After a browser read that signed in: takes the browser's cookies for the next reads and
    /// releases the browser at once. A browser that hands over nothing stays as it is.</summary>
    private async Task TakeOverSessionAsync(DirectReadOptions options, CancellationToken ct)
    {
        try
        {
            _session = await options.Capture(ct);
            if (_session is not null)
                await options.Release();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _session = null;
            LogDirectState($"direct read fallback (capture {ex.GetType().Name})");
        }
    }

    /// <summary>One line per change of the direct read's state, never an address, a cookie or a body.</summary>
    private void LogDirectState(string state)
    {
        if (_log is null || state == _loggedDirectState)
            return;

        _loggedDirectState = state;
        _log($"{Descriptor.ProviderId}: {state}");
    }

    /// <summary>Names the answer of a read whenever it differs from the last one: a session that
    /// silently stopped answering (signed out, a page that lost its request token) otherwise leaves
    /// only a fast read time in the log. The script's own short reason word is added when it gives
    /// one, never any part of a body.</summary>
    private void LogOutcomeChange(WebUsageOutcome outcome, string envelopeJson)
    {
        if (_log is null || outcome == _loggedOutcome)
            return;

        _loggedOutcome = outcome;
        var reason = ReadReason(envelopeJson);
        _log($"{Descriptor.ProviderId}: web read answered {outcome}{(reason is null ? "" : " (" + reason + ")")}");
    }

    /// <summary>Writes one line when the page script says where it found the subscription tier (or that
    /// it found none), and again only when that changes: a log that never mentions the tier cannot tell
    /// a page that shows none from a read that never looked. The source is a short word the script
    /// itself names, never page text; anything else is dropped.</summary>
    private void LogPlanSource(string envelopeJson)
    {
        if (_log is null)
            return;

        var source = ReadPlanSource(envelopeJson);
        if (source is null || source == _loggedPlanSource)
            return;

        _loggedPlanSource = source;
        _log($"{Descriptor.ProviderId}: plan source {source}");
    }

    /// <summary>The optional "planSource" word of an envelope (lower-case letters and hyphens, at most 16
    /// characters); null when there is none or it is not such a word.</summary>
    internal static string? ReadPlanSource(string envelopeJson)
    {
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("planSource", out var sourceEl) || sourceEl.ValueKind != JsonValueKind.String)
                return null;

            var source = sourceEl.GetString();
            return source is { Length: > 0 and <= 16 } && source.All(c => c is (>= 'a' and <= 'z') or '-') ? source : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The optional "reason" word of an envelope, made safe for the log; null when there is none.</summary>
    internal static string? ReadReason(string envelopeJson)
    {
        try
        {
            using var document = JsonDocument.Parse(envelopeJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("reason", out var reasonEl) && reasonEl.ValueKind == JsonValueKind.String
                ? ReadChangeLog.SafeName(reasonEl.GetString())
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A label loose enough to have come from a page script must look at least roughly like an email
    // address before it is trusted as one - never guessed, never reconstructed from a partial value.
    /// <summary>An optional "email" field a discovery/fetch script may carry at the envelope's own
    /// root level, alongside "status" - never required, and never anything but a plain string the
    /// page itself read from the signed-in account (see <see cref="CursorDiscoveryScript.Discover"/>
    /// and <see cref="CodexDiscoveryScript.Discover"/>). Accepted only when it is a string
    /// passing <see cref="AccountLabels.LooksLikeEmail"/> - anything else is dropped rather than
    /// shown as a guessed account name.</summary>
    internal static string? ReadAccountLabel(JsonElement root)
    {
        if (!root.TryGetProperty("email", out var emailEl) || emailEl.ValueKind != JsonValueKind.String)
            return null;

        var email = emailEl.GetString();
        return AccountLabels.LooksLikeEmail(email) ? email : null;
    }

    // The tier wording a page script reads out of the signed-in account; a plain string, bounded so a
    // page can never push a long text through to the tile.
    private const int MaxPlanLength = 200;

    /// <summary>An optional "plan" string at the envelope's own root level, next to "email" - used
    /// where the tier lives in an account answer rather than in the usage body itself (Claude's
    /// organisation record). Anything that is not a short string reads as no plan at all.</summary>
    private static string? ReadPlan(JsonElement root)
    {
        if (!root.TryGetProperty("plan", out var planEl) || planEl.ValueKind != JsonValueKind.String)
            return null;

        var plan = planEl.GetString();
        return plan is { Length: > 0 and <= MaxPlanLength } ? plan : null;
    }

    /// <summary>Pure envelope parsing - the actual unit-tested surface of this class.</summary>
    internal (WebUsageResult Result, string? Path) Interpret(string envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson))
            return (WebUsageResult.Failed, null);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(envelopeJson);
        }
        catch (JsonException)
        {
            return (WebUsageResult.Failed, null);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("status", out var statusEl) || statusEl.ValueKind != JsonValueKind.String)
                return (WebUsageResult.Failed, null);

            switch (statusEl.GetString())
            {
                case "not_signed_in":
                    return (WebUsageResult.NotSignedIn, null);
                case "blocked":
                    return (WebUsageResult.Blocked, null);
                case "ok":
                    var accountLabel = ReadAccountLabel(root);
                    var envelopePlan = _endpoint.NormalizePlan(ReadPlan(root));
                    if (root.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind == JsonValueKind.String)
                    {
                        var parsed = _endpoint.ParseBody(bodyEl.GetString() ?? "");
                        // The session named its account even when the body carried no usable numbers.
                        if (parsed.Outcome != WebUsageOutcome.Ok)
                            return (parsed with { AccountLabel = accountLabel, SessionSignedIn = true, PlanType = parsed.PlanType ?? envelopePlan }, null);

                        var path = root.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String
                            ? pathEl.GetString()
                            : null;
                        // A page that shapes the discovery answer must never get an unvalidated path
                        // stored and later handed to Fetch - drop it instead of caching it.
                        if (path is not null && !_endpoint.IsAllowedUsagePath(path))
                            path = null;
                        return (parsed with { AccountLabel = accountLabel, SessionSignedIn = true, PlanType = parsed.PlanType ?? envelopePlan }, path);
                    }

                    // No single body: a discovery walk that never stops at the first JSON answer (see
                    // CursorDiscoveryScript.Discover) reports every candidate it collected instead, and
                    // this picks the first one that actually parses into a window - the earlier
                    // candidates in the walk are not necessarily the right endpoint.
                    if (root.TryGetProperty("results", out var resultsEl) && resultsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var entry in resultsEl.EnumerateArray().Take(MaxLoggedAttempts))
                        {
                            if (entry.ValueKind != JsonValueKind.Object
                                || !entry.TryGetProperty("body", out var entryBodyEl) || entryBodyEl.ValueKind != JsonValueKind.String)
                                continue;

                            var entryParsed = _endpoint.ParseBody(entryBodyEl.GetString() ?? "");
                            if (entryParsed.Outcome != WebUsageOutcome.Ok)
                                continue;

                            var entryPath = entry.TryGetProperty("path", out var entryPathEl) && entryPathEl.ValueKind == JsonValueKind.String
                                ? entryPathEl.GetString()
                                : null;
                            // Same allow-list gate as the single-body path above: an entry whose path
                            // is not one of this provider's own usage paths is skipped rather than
                            // returned with a null path, so it never wins over a later, valid entry.
                            if (entryPath is null || !_endpoint.IsAllowedUsagePath(entryPath))
                                continue;

                            return (entryParsed with { AccountLabel = accountLabel, SessionSignedIn = true, PlanType = entryParsed.PlanType ?? envelopePlan }, entryPath);
                        }
                    }

                    return (WebUsageResult.Failed with { AccountLabel = accountLabel, SessionSignedIn = true, PlanType = envelopePlan }, null);
                default:
                    return (WebUsageResult.Failed, null);
            }
        }
    }
}
