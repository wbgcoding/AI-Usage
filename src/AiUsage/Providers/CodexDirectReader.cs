using System.Text.Json;

namespace AiUsage.Providers;

/// <summary>
/// Codex's direct read: the requests <see cref="CodexDiscoveryScript"/> makes inside the page, sent
/// with the captured cookies instead - first the session route for the short-lived access key (held
/// for the one read only, never stored or logged, never part of the returned envelope), then the usage
/// address, then the account's e-mail. Same envelope as the scripts return. Any answer that is not a
/// clean signed-in JSON one hands the read back to the browser.
/// </summary>
internal sealed class CodexDirectReader : IDirectWebReader
{
    private static readonly Uri Site = new("https://chatgpt.com");

    public Uri BaseUri => Site;

    public async Task<string> DiscoverAsync(DirectWebHttp http, CancellationToken ct)
    {
        var headers = await AuthHeadersAsync(http, ct);
        var results = new List<Dictionary<string, string>>();
        var attempts = new List<string>();
        foreach (var path in CodexDiscoveryScript.CandidatePaths)
        {
            var answer = await http.GetAsync(path, headers, ct);
            attempts.Add(path + " " + answer.Status);
            if (answer.Status is 401 or 403 or 429)
                throw new DirectReadFallbackException($"status {answer.Status}");
            if (!answer.Ok)
                continue;

            if (answer.IsJson)
                results.Add(new Dictionary<string, string> { ["path"] = path, ["body"] = answer.Body });
        }

        if (results.Count == 0)
            throw new DirectReadFallbackException("no usage answer");

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["results"] = results,
            ["attempts"] = attempts,
            ["email"] = await ReadEmailAsync(http, headers, ct),
        });
    }

    public async Task<string> FetchAsync(string path, CachedAccountExtras held, DirectWebHttp http, CancellationToken ct)
    {
        if (!CodexDiscoveryScript.IsAllowedUsagePath(path))
            throw new ArgumentException("Path is not an allowed Codex usage endpoint.", nameof(path));

        var headers = await AuthHeadersAsync(http, ct);
        var answer = await http.GetAsync(path, headers, ct);
        if (!answer.Ok)
            throw new DirectReadFallbackException($"status {answer.Status}");
        if (!answer.IsJson)
            throw new DirectReadFallbackException("not json");

        // The e-mail comes from a request of its own; while a recent answer is held it is left out.
        var email = held.Email is null ? await ReadEmailAsync(http, headers, ct) : null;
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["path"] = path,
            ["body"] = answer.Body,
            ["email"] = email,
        });
    }

    /// <summary>The bearer header from the session route. Without a clean answer carrying the key the
    /// browser decides whether this is a sign-out, a limit or a failure.</summary>
    private static async Task<Dictionary<string, string>> AuthHeadersAsync(DirectWebHttp http, CancellationToken ct)
    {
        var answer = await http.GetAsync("/api/auth/session", null, ct);
        if (!answer.Ok)
            throw new DirectReadFallbackException($"status {answer.Status}");
        if (!answer.IsJson)
            throw new DirectReadFallbackException("not json");

        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("accessToken", out var token) && token.ValueKind == JsonValueKind.String
                && token.GetString() is { Length: > 0 } key)
                return new Dictionary<string, string> { ["Authorization"] = "Bearer " + key };
        }
        catch (JsonException)
        {
            throw new DirectReadFallbackException("unreadable answer");
        }

        throw new DirectReadFallbackException("no session key");
    }

    private static async Task<string?> ReadEmailAsync(DirectWebHttp http, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        try
        {
            var answer = await http.GetAsync("/backend-api/me", headers, ct);
            if (!answer.Ok || !answer.IsJson)
                return null;

            using var document = JsonDocument.Parse(answer.Body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("email", out var email) && email.ValueKind == JsonValueKind.String
                ? email.GetString()
                : null;
        }
        catch (Exception ex) when (ex is DirectReadFallbackException or JsonException)
        {
            // Only rides along with the usage read.
            return null;
        }
    }
}
