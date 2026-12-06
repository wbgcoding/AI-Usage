using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// A number and the word it counts always agree, in every language: "1 token", never "1 tokens";
/// "2 tokeny" and "5 tokenów" in Polish, "20 de tokeni" in Romanian. Every text that puts a number
/// before a counted word goes through <see cref="LocalizationService.FormatCount"/> or
/// <see cref="LocalizationService.CountWord(string, double)"/>, and every such key keeps the forms
/// its languages need.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class CountFormTests
{
    private static readonly string SrcDir = FindSrcDir();

    private static string FindSrcDir([CallerFilePath] string here = "")
    {
        var testsDir = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(here)))!;
        return Path.Combine(Path.GetDirectoryName(testsDir)!, "src", "AiUsage");
    }

    // Languages with a singular after a number, and those with a second plural form.
    private static readonly string[] OneFormLanguages = ["en", "de", "es", "fr", "it", "nl", "pl", "pt-BR", "ro"];
    private static readonly string[] FewFormLanguages = ["pl", "ro"];

    // English texts with a number before a word ending in "s" that is not a counted noun.
    private static readonly Dictionary<string, string> NotACount = new()
    {
        ["About.Contacts.Line"] = "{1} times: the single contact has its own key (About.Contacts.Once), every other count reads the same",
        ["About.UpdateAvailable"] = "{0} is a version number",
        ["Tile.ReadChange.UpdateAvailable"] = "{0} is a version number",
        ["Tile.ActiveAccount.Tip"] = "{0} is the name of the tool",
        ["Notify.UnusedQuota"] = "{1} is a window name followed by the verb",
        ["Notify.UnusedQuotaEarly"] = "{1} is a window name followed by the verb",
        ["Notify.UnusualUsage"] = "{1} is a multiplier (rounded down), the same wording in every language",
        ["Settings.Backup.RestoreConfirm"] = "{0} is a folder path",
        ["Settings.DataFolder.Unreachable"] = "{0} is a folder path",
        ["Settings.UnusedEarlyDays.Many"] = "the picker only offers 2 to 6, which is one plural form in every language",
        ["State.Failed.RateLimited.Head"] = "{0} is a provider name followed by the verb",
        ["State.Failed.Server.Head"] = "{0} is a provider name followed by the verb",
        ["State.Failed.Timeout.Head"] = "{0} is a provider name followed by the verb",
        ["Stats.Forecast.PriceLess"] = "{0} is a plan name followed by the verb",
        ["Stats.Forecast.PriceMore"] = "{0} is a plan name followed by the verb",
        ["Stats.Forecast.VsCurrent"] = "{0} is a plan name followed by the verb",
        ["Stats.Forecast.Verdict.UpFiveHour"] = "the verdict needs at least 8 times, so the count is never one",
        ["Stats.Forecast.Verdict.UpWeekly"] = "the verdict needs at least 2 weeks, so the count is never one",
        ["Tile.CheckStatus"] = "{0} is a provider name",
    };

    // A placeholder, then (optionally one word, then) an English plural: "{0} tokens", "{0} limit resets".
    private static readonly Regex NumberBeforePlural =
        new(@"\{\d+(:[^}]*)?\}\s+(?:[a-z]+\s+)?[a-z]+s\b", RegexOptions.Compiled);

    private static readonly Regex CountCall =
        new(@"\b(?:FormatCount|CountWord)\(\s*([^,]+),", RegexOptions.Compiled);

    private static readonly Regex KeyLiteral = new(@"""([A-Za-z][\w.]*)""", RegexOptions.Compiled);

    private static HashSet<string> CountKeys()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(SrcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;
            foreach (Match call in CountCall.Matches(File.ReadAllText(file)))
                foreach (Match key in KeyLiteral.Matches(call.Groups[1].Value))
                    keys.Add(key.Groups[1].Value);
        }
        return keys;
    }

    private static Dictionary<string, string> Values(string code)
    {
        var language = LocalizationService.Languages.Single(l => l.Code == code);
        var set = language.Resources!.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!;
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
    }

    [Fact]
    public void The_source_scan_finds_the_count_keys()
    {
        var keys = CountKeys();
        // Literal, ternary and multi-line calls all count.
        Assert.Contains("Stats.TokenUnit", keys);
        Assert.Contains("Window.TokensSinceReset", keys);
        Assert.Contains("Window.TokensThisSession", keys);
        Assert.Contains("Window.TokensInline", keys);
        Assert.Contains("Stats.Heatmap.Tooltip", keys);
    }

    [Fact]
    public void Every_count_key_has_a_singular_and_the_second_plural_where_a_language_has_one()
    {
        var keys = CountKeys();
        var problems = new List<string>();
        foreach (var code in OneFormLanguages)
        {
            var values = Values(code);
            foreach (var key in keys)
            {
                if (!values.ContainsKey(key))
                    problems.Add($"{code}: {key} missing");
                if (!values.ContainsKey(key + ".One"))
                    problems.Add($"{code}: {key}.One missing");
                if (FewFormLanguages.Contains(code) && !values.ContainsKey(key + ".Few"))
                    problems.Add($"{code}: {key}.Few missing");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void Every_English_text_with_a_number_before_a_plural_is_a_count_key()
    {
        var keys = CountKeys();
        var offenders = Values("en")
            .Where(pair => !pair.Key.EndsWith(".One", StringComparison.Ordinal))
            .Where(pair => NumberBeforePlural.IsMatch(pair.Value))
            .Where(pair => !keys.Contains(pair.Key) && !NotACount.ContainsKey(pair.Key))
            .Select(pair => $"{pair.Key} = {pair.Value}")
            .Order()
            .ToList();
        Assert.True(offenders.Count == 0,
            "Use FormatCount (with .One/.Few forms) or a label form for:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void The_plural_detector_fires_on_a_count_text()
    {
        Assert.Matches(NumberBeforePlural, "{0} session files read");
        Assert.Matches(NumberBeforePlural, "Reading session logs: {0} of {1} files");
        Assert.DoesNotMatch(NumberBeforePlural, "Session files read: {0}, new: {1}");
    }

    [Fact]
    public void Every_exemption_still_exists()
    {
        var english = Values("en");
        Assert.All(NotACount.Keys, key => Assert.True(english.ContainsKey(key), $"{key} is gone, drop its exemption"));
    }

    [Theory]
    [InlineData("en", 1, "1 token")]
    [InlineData("en", 5, "5 tokens")]
    [InlineData("de", 1, "1 Token")]
    [InlineData("fr", 1, "1 token")]
    [InlineData("fr", 2, "2 tokens")]
    [InlineData("it", 1, "1 token")]
    [InlineData("pl", 1, "1 token")]
    [InlineData("pl", 2, "2 tokeny")]
    [InlineData("pl", 5, "5 tokenów")]
    [InlineData("pl", 12, "12 tokenów")]
    [InlineData("pl", 22, "22 tokeny")]
    [InlineData("ro", 1, "1 token")]
    [InlineData("ro", 5, "5 tokeni")]
    [InlineData("ro", 20, "20 de tokeni")]
    [InlineData("tr", 1, "1 token")]
    [InlineData("tr", 5, "5 token")]
    public void A_token_amount_agrees_with_its_number(string language, int count, string expected)
    {
        var loc = LocalizationService.Instance;
        loc.SetLanguage(language);
        try
        {
            Assert.Equal(expected, loc.FormatCount("Window.TokensInline", count, count));
        }
        finally
        {
            loc.SetLanguage("de");
        }
    }

    [Theory]
    [InlineData("en", 1, "1 day")]
    [InlineData("en", 3, "3 days")]
    [InlineData("de", 1, "1 Tag")]
    [InlineData("pl", 1, "1 dzień")]
    [InlineData("ro", 1, "1 zi")]
    [InlineData("ro", 25, "25 de zile")]
    public void A_day_count_agrees_with_its_number(string language, int days, string expected)
    {
        var loc = LocalizationService.Instance;
        loc.SetLanguage(language);
        try
        {
            Assert.Equal(expected, loc.FormatCount("Duration.Days", days, days));
        }
        finally
        {
            loc.SetLanguage("de");
        }
    }

    [Fact]
    public void French_takes_the_singular_below_two()
    {
        var loc = LocalizationService.Instance;
        loc.SetLanguage("fr");
        try
        {
            Assert.Equal("{0} an", loc.CountWord("Duration.Years", 1.5));
            Assert.Equal("{0} ans", loc.CountWord("Duration.Years", 2));
        }
        finally
        {
            loc.SetLanguage("de");
        }
    }

    [Fact]
    public void A_unit_word_a_control_was_handed_takes_the_form_of_its_count()
    {
        var loc = LocalizationService.Instance;
        loc.SetLanguage("en");
        try
        {
            Assert.Equal("1 token", TextCompose.Tokens("1", loc["Stats.TokenUnit"], 1));
            Assert.Equal("5 tokens", TextCompose.Tokens("5", loc["Stats.TokenUnit"], 5));
            // A word that is not the active token word (a test fixture, another language) stays as given.
            Assert.Equal("1 Token", TextCompose.Tokens("1", "Token", 1));
            Assert.Equal("1", TextCompose.Tokens("1", "", 1));
        }
        finally
        {
            loc.SetLanguage("de");
        }
    }
}
