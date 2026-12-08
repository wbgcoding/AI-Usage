using System.Text.RegularExpressions;
using AiUsage.Services;

namespace AiUsage.Providers.Parsing;

/// <summary>
/// The subscription tier of a Gemini account as the signed-in page words it ("Google AI Pro",
/// "Google AI Ultra", "Google AI Plus"). The usage answer itself carries no tier, so the page script
/// (<see cref="GeminiDiscoveryScript"/>) reads it off the page and the envelope hands it over as plain
/// text. <see cref="PlanTier"/> maps the known names for the tile; what it cannot map stays visible as
/// the tidied text and is reported once through <see cref="ReadChangeLog"/>. A free account names no
/// tier on the page, so it reads as no plan, never as a guessed one.
/// </summary>
public static class GeminiPlanParser
{
    private const int MaxLength = 40;

    // The tiers of Google's consumer plans the tile names itself (see PlanTier).
    private static readonly Regex KnownTier = new(@"\b(plus|pro|ultra|free)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The tier text with its whitespace collapsed and cut to a short length, or null when
    /// there is none. Foreign text never goes further than this.</summary>
    public static string? Tidy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var words = raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var text = string.Join(' ', words);
        return text.Length > MaxLength ? text[..MaxLength].TrimEnd() : text;
    }

    /// <summary>One note when the tier text names no tier the tile knows, empty otherwise. Names
    /// only: the text is cleaned like any other name taken from an answer.</summary>
    public static IReadOnlyList<string> ChangeNotes(string? tidyPlan) =>
        tidyPlan is not null && !KnownTier.IsMatch(tidyPlan)
            ? [$"the account names the subscription tier '{ReadChangeLog.SafeName(tidyPlan)}', which is not a known one; it is shown as written."]
            : [];
}
