using System.Collections;
using System.Globalization;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The two kinds of history have one name each: "Kontingentverlauf" for the percentages behind the
/// tiles and "Tokenverlauf" for the token statistics, never the older spellings with a hyphen or "Index".</summary>
[Trait("Layer", "UI")]
public class LocalizationHistoryTermsTests
{
    [Fact]
    public void The_german_text_uses_one_spelling_for_each_kind_of_history()
    {
        var german = LocalizationService.Languages.Single(language => language.Code == "de").Resources!;
        var set = german.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!;
        string[] retired = ["Token-Index", "Token-Verlauf", "Token-Historie", "Kontingent-Verlauf"];

        var offenders = set.Cast<DictionaryEntry>()
            .Where(entry => entry.Value is string text && retired.Any(term => text.Contains(term, StringComparison.Ordinal)))
            .Select(entry => (string)entry.Key!)
            .ToList();

        Assert.True(offenders.Count == 0, "Retired spelling in: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_retention_setting_names_the_quota_history_and_leaves_the_token_statistics_out()
    {
        var english = LocalizationService.Languages.Single(language => language.Code == "en").Resources!;
        string Text(string key) => english.GetString(key, CultureInfo.InvariantCulture)!;

        Assert.Contains("quota history", Text("Settings.RetentionLabel"), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("quota history", Text("Tip.Settings.Retention"), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Token statistics are not affected.", Text("Settings.Retention.TokenHint"));
    }
}
