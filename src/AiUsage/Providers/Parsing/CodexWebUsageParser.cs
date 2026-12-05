using System.Text.Json;
using AiUsage.Models;
using static AiUsage.Providers.Parsing.JsonReading;

namespace AiUsage.Providers.Parsing;

/// <summary>
/// Turns one Codex usage response into the same two windows the session files already produce
/// (see <see cref="CodexRateLimitParser"/>, which reads the identical rate-limit block out of a
/// local line). Pure function over the response text, no clock or file access beyond the "now" the
/// caller passes for the relative reset values. Never throws: an unknown shape yields no windows,
/// never a guessed number.
/// </summary>
public static class CodexWebUsageParser
{
    public static IReadOnlyList<UsageWindow> Parse(string json, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return [];

            var windows = new List<UsageWindow>(capacity: 2);

            // The web app's own shape: "rate_limit" holding "primary_window"/"secondary_window",
            // each with the window length and the reset in seconds.
            if (TryGetObject(root, "rate_limit") is { } rateLimit)
            {
                AddWindow(windows, TryGetObject(rateLimit, "primary_window"), WindowKind.FiveHour, now);
                AddWindow(windows, TryGetObject(rateLimit, "secondary_window"), WindowKind.Weekly, now);
                if (windows.Count > 0)
                    return windows;
            }

            // The session files' shape: the block nested under "rate_limits", or the same block at
            // the root.
            var limits = TryGetObject(root, "rate_limits") ?? root;
            AddWindow(windows, TryGetObject(limits, "primary"), WindowKind.FiveHour, now);
            AddWindow(windows, TryGetObject(limits, "secondary"), WindowKind.Weekly, now);
            return windows;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// What in the answer no longer matches what this parser was written for: a window under a name it
    /// does not know, a known window without <c>used_percent</c>, a window length that is neither five
    /// hours nor a week (see <see cref="CodexWindowKinds.CollectNotes"/>). Empty for an answer that
    /// looks as expected; a null window is the normal "no number" shape and says nothing.
    /// </summary>
    public static IReadOnlyList<string> ChangeNotes(string json)
    {
        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(json))
            return notes;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return notes;

            var rateLimit = TryGetObject(root, "rate_limit");
            var rateLimits = TryGetObject(root, "rate_limits");
            if (rateLimit is { } web)
                CodexWindowKinds.CollectNotes(web, "rate_limit", ["primary_window", "secondary_window"], notes);
            if (rateLimits is { } files)
                CodexWindowKinds.CollectNotes(files, "rate_limits", ["primary", "secondary"], notes);
            if (rateLimit is null && rateLimits is null)
                CodexWindowKinds.CollectNotes(root, "answer", ["primary", "secondary"], notes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return notes.Distinct().ToList();
    }

    /// <summary>The account's tier as the usage answer words it (<c>plan_type</c> at the root, e.g.
    /// "plus"), or null - the same document <see cref="Parse"/> already reads.</summary>
    public static string? ParsePlan(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("plan_type", out var plan) && plan.ValueKind == JsonValueKind.String
                ? plan.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddWindow(
        List<UsageWindow> windows, JsonElement? block, WindowKind byPosition, DateTimeOffset now)
    {
        if (block is not { } window || TryGetDouble(window, "used_percent") is not { } usedPercent)
            return;

        // A length that is not a plausible minute count reads as unknown; the percentage stays valid
        // on its own.
        var windowMinutes = CodexWindowKinds.WindowMinutes(window);

        // The length decides which bar this is; the position only answers when the length is unknown.
        var kind = CodexWindowKinds.KindFor(windowMinutes, byPosition, windows.Count > 0 ? windows[^1].Kind : null);
        windows.Add(new UsageWindow(CodexWindowKinds.LabelFor(kind, windowMinutes), kind, usedPercent, ResetsAt(window, now), windowMinutes));
    }

    // No usage window runs longer than a year; anything beyond reads as no reset at all.
    private const long MaxCountdownSeconds = UnixTimeConversion.MaxPlausibleDays * 24L * 60 * 60;

    /// <summary>Every spelling the rate-limit block is known to use: an absolute unix instant
    /// (<c>resets_at</c> in the session files, <c>reset_at</c> on the web) and a relative countdown
    /// (<c>resets_in_seconds</c>, <c>reset_after_seconds</c>). A countdown that has already run out
    /// describes a window that is over, not one resetting right now, so it is dropped rather than
    /// shown as a past instant.</summary>
    private static DateTimeOffset? ResetsAt(JsonElement window, DateTimeOffset now)
    {
        if ((TryGetInt64(window, "resets_at") ?? TryGetInt64(window, "reset_at")) is { } unixTime)
        {
            // An out-of-range number reads as no reset, never a throw.
            var instant = UnixTimeConversion.FromUnixSecondsOrMillisecondsOrNull(unixTime);
            // Bounded against the same clock as the "still ahead" check, so a caller's clock decides both.
            return instant is { } value && value > now && (value - now).TotalDays <= UnixTimeConversion.MaxPlausibleDays
                ? value
                : null;
        }

        // Bounded before the addition: an absurd countdown would otherwise overflow DateTimeOffset.
        if ((TryGetInt64(window, "resets_in_seconds") ?? TryGetInt64(window, "reset_after_seconds")) is { } seconds
            && seconds > 0 && seconds <= MaxCountdownSeconds)
            return now.AddSeconds(seconds);

        return null;
    }
}
