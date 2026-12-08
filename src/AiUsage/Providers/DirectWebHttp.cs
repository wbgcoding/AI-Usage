using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using AiUsage.Services;

namespace AiUsage.Providers;

/// <summary>
/// The routes that may read without a browser once one browser read has signed in and handed over
/// its cookies (see <see cref="WebUsageSource"/>). One line per route: a route that keeps failing in
/// the field is switched back to the browser by deleting its entry here. Cursor stays out (no test
/// account), Gemini until its three-step script is ported.
/// </summary>
internal static class DirectReadRoutes
{
    /// <summary>The provider ids (account suffix after '#' ignored) that read directly.</summary>
    internal static readonly string[] Enabled = ["claude", "codex"];

    internal static bool IsEnabled(string providerId) =>
        Enabled.Contains(providerId.Split('#')[0], StringComparer.Ordinal);
}

/// <summary>
/// The cookies and user agent of one signed-in browser session, held in memory only: never written
/// to a file, never logged (<see cref="ToString"/> names no value), dropped on the first answer that
/// does not look like the signed-in site. The class has no serializer-visible members on purpose.
/// </summary>
internal sealed class CapturedSession
{
    internal CapturedSession(string cookieHeader, string userAgent)
    {
        CookieHeader = cookieHeader;
        UserAgent = userAgent;
    }

    internal string CookieHeader { get; }

    internal string UserAgent { get; }

    public override string ToString() => "CapturedSession (values withheld)";
}

/// <summary>Why a direct read hands the read back to the browser. Carries a short fixed reason only,
/// never an address, a header or a body.</summary>
internal sealed class DirectReadFallbackException(string reason) : Exception(reason)
{
    internal string Reason { get; } = reason;
}

/// <summary>One answer of a direct request.</summary>
internal readonly record struct DirectAnswer(int Status, bool IsJson, string Body)
{
    internal bool Ok => Status is >= 200 and < 300;
}

/// <summary>The provider-specific half of a direct read: the same requests the page script of the
/// provider makes, in the same order, returning the same envelope text <see cref="WebUsageSource"/>
/// reads from a script. Anything that is not a clean signed-in answer throws
/// <see cref="DirectReadFallbackException"/>; the browser then reads as before.</summary>
internal interface IDirectWebReader
{
    /// <summary>The site the cookies belong to.</summary>
    Uri BaseUri { get; }

    Task<string> DiscoverAsync(DirectWebHttp http, CancellationToken ct);

    Task<string> FetchAsync(string path, CachedAccountExtras held, DirectWebHttp http, CancellationToken ct);
}

/// <summary>
/// The one place that sends a direct read: GET only, one fixed site (the host of
/// <see cref="IDirectWebReader.BaseUri"/>), the captured cookies and user agent on every request, no
/// redirect followed (a redirect to a sign-in page is a fallback, not a page to read). Never reads a
/// body into a log and never keeps a cookie beyond <see cref="CapturedSession"/>.
/// </summary>
internal sealed class DirectWebHttp
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);

    private static readonly Lazy<SocketsHttpHandler> SharedHandler = new(() => new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    });

    private readonly HttpClient _client;
    private readonly Uri _baseUri;
    private readonly CapturedSession _session;

    /// <param name="group">The provider (or account key) the requests are made for, so the About page files
    /// the contacted address under it.</param>
    internal DirectWebHttp(Uri baseUri, CapturedSession session, HttpMessageHandler? handler = null, string? group = null)
    {
        _baseUri = baseUri;
        _session = session;
        // A test injects a fake handler; the app shares one connection pool (its connections are kept per host).
        _client = CreateClient(handler ?? SharedHandler.Value, group);
    }

    // The client is light and owns no connections (the handler does and outlives it), so it is made per read.
    private static HttpClient CreateClient(HttpMessageHandler handler, string? group) =>
        new(new ActivityHandler(handler, group: group), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The captured session these requests ride on; a held answer that belongs to one session (a
    /// short-lived key) is only valid while this is the same object.</summary>
    internal CapturedSession Session => _session;

    /// <summary>The value of one cookie of the held session that <paramref name="pattern"/> captures in its
    /// first group (a page script reads the same one from <c>document.cookie</c>); null when absent.</summary>
    internal string? CookieValue(System.Text.RegularExpressions.Regex pattern)
    {
        var match = pattern.Match(_session.CookieHeader);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>A GET of <paramref name="path"/> on the fixed site. The path must start with a single
    /// slash; the request can never leave the site's host. <paramref name="headers"/> are added on top
    /// (the bearer token of Codex's session route, for that one call).</summary>
    internal async Task<DirectAnswer> GetAsync(string path, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        if (path.Length < 2 || path[0] != '/' || path[1] == '/' || path.Contains('\\') || path.Contains('\n') || path.Contains('\r'))
            throw new ArgumentException("A direct read asks one path on the provider's own site.", nameof(path));

        var uri = new Uri(_baseUri, path);
        if (!string.Equals(uri.Host, _baseUri.Host, StringComparison.OrdinalIgnoreCase) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("A direct read never leaves the provider's own site.", nameof(path));

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("User-Agent", _session.UserAgent);
        request.Headers.TryAddWithoutValidation("Cookie", _session.CookieHeader);
        if (headers is not null)
        {
            foreach (var (name, value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            // Cloudflare's own marker for a request it holds back behind a challenge page.
            if (response.Headers.TryGetValues("cf-mitigated", out var mitigated)
                && mitigated.Any(value => value.Contains("challenge", StringComparison.OrdinalIgnoreCase)))
                throw new DirectReadFallbackException("challenge");

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var isJson = contentType.Contains("json", StringComparison.OrdinalIgnoreCase);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            return new DirectAnswer((int)response.StatusCode, isJson, body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DirectReadFallbackException("timeout");
        }
        catch (HttpRequestException)
        {
            throw new DirectReadFallbackException("network");
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            // An answer in a character set .NET cannot decode, or a body whose gzip/brotli stream is
            // corrupt (not wrapped into HttpRequestException); the browser read copes with it.
            throw new DirectReadFallbackException("unreadable answer");
        }
    }
}
