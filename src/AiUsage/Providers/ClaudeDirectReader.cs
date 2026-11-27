using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiUsage.Providers;

/// <summary>
/// Claude's direct read: the requests <see cref="ClaudeDiscoveryScript"/> makes inside the page, sent
/// with the captured cookies instead (organisation list, then the usage address, then the plan from
/// the organisation record). Returns the envelope text the scripts return, so everything after it
/// (parsing, caching of the path, plan and account holding) stays the same code. Any answer that is
/// not a clean signed-in JSON one hands the read back to the browser.
/// </summary>
internal sealed partial class ClaudeDirectReader : IDirectWebReader
{
    private const string OrganizationsPath = "/api/organizations";

    private static readonly Uri Site = new("https://claude.ai");

    [GeneratedRegex(@"\A[0-9a-fA-F-]{36}\z")]
    private static partial Regex OrganizationIdPattern();

    public Uri BaseUri => Site;

    public async Task<string> DiscoverAsync(DirectWebHttp http, CancellationToken ct)
    {
        var org = await ReadOrganizationAsync(http, ct);
        var results = new List<Dictionary<string, string>>();
        var attempts = new List<string>();
        foreach (var template in ClaudeDiscoveryScript.CandidatePaths)
        {
            var path = template.Replace("{0}", org.Id, StringComparison.Ordinal);
            var answer = await http.GetAsync(path, null, ct);
            attempts.Add(path + " " + answer.Status);
            if (!answer.Ok)
            {
                // The page script skips a refused address and goes on; an answer that signals a lost
                // session or a limit is the browser's to judge.
                if (answer.Status is 401 or 403 or 429)
                    throw new DirectReadFallbackException($"status {answer.Status}");
                continue;
            }

            if (answer.IsJson)
                results.Add(new Dictionary<string, string> { ["path"] = path, ["body"] = answer.Body });
        }

        if (results.Count == 0)
            throw new DirectReadFallbackException("no usage answer");

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["results"] = results,
            ["plan"] = org.Plan,
            ["attempts"] = attempts,
        });
    }

    public async Task<string> FetchAsync(string path, CachedAccountExtras held, DirectWebHttp http, CancellationToken ct)
    {
        if (!ClaudeDiscoveryScript.IsAllowedUsagePath(path))
            throw new ArgumentException("Path is not an allowed Claude usage endpoint.", nameof(path));

        var answer = await http.GetAsync(path, null, ct);
        if (!answer.Ok)
            throw new DirectReadFallbackException($"status {answer.Status}");
        if (!answer.IsJson)
            throw new DirectReadFallbackException("not json");

        // The plan comes from a request of its own; while a recent answer is held it is left out.
        string? plan = null;
        if (held.Plan is null)
        {
            try
            {
                plan = (await ReadOrganizationAsync(http, ct)).Plan;
            }
            catch (DirectReadFallbackException)
            {
                // The plan only rides along: the usage numbers stand without it.
            }
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["path"] = path,
            ["body"] = answer.Body,
            ["plan"] = plan,
        });
    }

    private static async Task<(string Id, string? Plan)> ReadOrganizationAsync(DirectWebHttp http, CancellationToken ct)
    {
        var answer = await http.GetAsync(OrganizationsPath, null, ct);
        if (!answer.Ok)
            throw new DirectReadFallbackException($"status {answer.Status}");
        if (!answer.IsJson)
            throw new DirectReadFallbackException("not json");

        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            if (document.RootElement.ValueKind != JsonValueKind.Array || document.RootElement.GetArrayLength() == 0)
                throw new DirectReadFallbackException("no organization");

            var org = PickOrganization(document.RootElement);
            if (org.ValueKind != JsonValueKind.Object
                || !org.TryGetProperty("uuid", out var uuid) || uuid.ValueKind != JsonValueKind.String
                || uuid.GetString() is not { } id || !OrganizationIdPattern().IsMatch(id))
                throw new DirectReadFallbackException("no organization");

            return (id, PlanOf(org));
        }
        catch (JsonException)
        {
            throw new DirectReadFallbackException("unreadable answer");
        }
    }

    /// <summary>The organisation with the chat capability, else the first one - the page script's own pick.</summary>
    private static JsonElement PickOrganization(JsonElement orgs)
    {
        foreach (var org in orgs.EnumerateArray())
        {
            if (org.ValueKind == JsonValueKind.Object && org.TryGetProperty("capabilities", out var caps)
                && caps.ValueKind == JsonValueKind.Array
                && caps.EnumerateArray().Any(c => c.ValueKind == JsonValueKind.String && c.GetString() == "chat"))
                return org;
        }

        return orgs[0];
    }

    /// <summary>The rate limit tier and the capability names joined by blanks, as the page script builds it;
    /// null when empty or longer than 200 characters.</summary>
    private static string? PlanOf(JsonElement org)
    {
        var parts = new List<string>();
        if (org.TryGetProperty("rate_limit_tier", out var tier) && tier.ValueKind == JsonValueKind.String)
            parts.Add(tier.GetString()!);
        if (org.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
        {
            foreach (var cap in caps.EnumerateArray())
            {
                if (cap.ValueKind == JsonValueKind.String)
                    parts.Add(cap.GetString()!);
            }
        }

        var text = string.Join(' ', parts);
        return text.Length is > 0 and <= 200 ? text : null;
    }
}
