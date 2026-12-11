using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiUsage.Providers;

/// <summary>
/// The two requests of <see cref="ClaudeConsoleCreditScript"/> sent with the cookies a claude.ai usage
/// read handed over (see <see cref="WebUsageSource.HeldSessionHttp"/>), so a due credit read never
/// starts the released browser again. Each returns the same envelope text the script returns, so the
/// parsing after it stays one code path. Only the organisation list and the allow-listed credit address
/// are ever asked; no cookie or body reaches a log.
/// </summary>
internal static partial class ClaudeConsoleCreditDirect
{
    // The console's own pages name their client on every API call; claude.ai's value, as the script sends it there.
    private static readonly IReadOnlyDictionary<string, string> ClientHeaders =
        new Dictionary<string, string> { ["anthropic-client-platform"] = "web_claude_ai" };

    [GeneratedRegex(@"(?:^|;\s*)lastActiveOrg=([0-9a-fA-F-]{36})(?:;|$)")]
    private static partial Regex LastActiveOrgCookie();

    /// <summary>The organisation list plus the "last active organisation" cookie, as
    /// <see cref="ClaudeConsoleCreditScript.ListOrganizations"/> answers it.</summary>
    internal static async Task<string> ListOrganizationsAsync(DirectWebHttp http, CancellationToken ct)
    {
        var answer = await GetAsync(http, ClaudeConsoleCreditScript.OrganizationsPath, ct);
        if (answer.Envelope is { } failed)
            return failed;

        var (status, isJson, body) = answer.Answer;
        if (status is 401 or 403)
            return Envelope("not_signed_in", status.ToString(System.Globalization.CultureInfo.InvariantCulture), isJson);
        if (Refused(status, isJson) is { } refused)
            return refused;

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = "ok",
            ["body"] = body,
            ["lastActiveOrg"] = http.CookieValue(LastActiveOrgCookie()),
        });
    }

    /// <summary>The credit balance at <paramref name="path"/>, as <see cref="ClaudeConsoleCreditScript.FetchCredits"/>
    /// answers it. Throws for any path outside <see cref="ClaudeConsoleCreditScript.IsAllowedCreditPath"/>.</summary>
    internal static async Task<string> FetchCreditsAsync(DirectWebHttp http, string path, CancellationToken ct)
    {
        if (!ClaudeConsoleCreditScript.IsAllowedCreditPath(path))
            throw new ArgumentException("Path is not the Claude Console credit endpoint.", nameof(path));

        var answer = await GetAsync(http, path, ct);
        if (answer.Envelope is { } failed)
            return failed;

        var (status, isJson, body) = answer.Answer;
        if (Refused(status, isJson) is { } refused)
            return refused;

        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["status"] = "ok", ["body"] = body });
    }

    /// <summary>The answer, or the envelope for a request that never got a clean one (a challenge page
    /// counts as blocked, a timeout or a network failure as failed).</summary>
    private static async Task<(DirectAnswer Answer, string? Envelope)> GetAsync(DirectWebHttp http, string path, CancellationToken ct)
    {
        try
        {
            return (await http.GetAsync(path, ClientHeaders, ct), null);
        }
        catch (DirectReadFallbackException ex)
        {
            return (default, ex.Reason == "challenge" ? Envelope("blocked", "challenge") : Envelope("failed", ex.Reason));
        }
    }

    private static string? Refused(int status, bool isJson)
    {
        if (status == 429)
            return Envelope("blocked", "429");
        if (status is < 200 or >= 300)
            return Envelope("failed", status.ToString(System.Globalization.CultureInfo.InvariantCulture), isJson);
        return isJson ? null : Envelope("blocked", "html");
    }

    // clear: the site itself answered with a JSON body, not a challenge page (see ClaudeConsoleCreditScript).
    private static string Envelope(string status, string code, bool? clear = null) =>
        JsonSerializer.Serialize(clear is { } flag
            ? new Dictionary<string, object> { ["status"] = status, ["code"] = code, ["clear"] = flag }
            : new Dictionary<string, object> { ["status"] = status, ["code"] = code });
}
