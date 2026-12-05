using System.Collections;
using System.Globalization;
using System.Resources;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// Buttons and menu entries never end in an ellipsis ("Export…"): a click simply opens what it names.
/// Only texts that show work in progress keep one.
/// </summary>
[Trait("Layer", "UI")]
public class LabelEllipsisTests
{
    private static readonly HashSet<string> ProgressTexts =
    [
        "WebView2.Install.Downloading",
        "WebView2.Install.Installing",
        "Settings.MovingData",
        "SignIn.Loading",
        "StatsWindow.Loading",
        "Update.Downloading",
    ];

    [Fact]
    public void Only_progress_texts_end_in_an_ellipsis_in_every_language()
    {
        var offenders = new List<string>();
        foreach (var language in LocalizationService.Languages.Where(l => l.Resources is not null))
        {
            var set = language.Resources!.GetResourceSet(CultureInfo.InvariantCulture, createIfNotExists: true, tryParents: false)!;
            foreach (var entry in set.Cast<DictionaryEntry>())
            {
                if (entry.Value is not string value || ProgressTexts.Contains((string)entry.Key))
                    continue;
                var trimmed = value.TrimEnd();
                if (trimmed.EndsWith('…') || trimmed.EndsWith("...", StringComparison.Ordinal))
                    offenders.Add($"{language.Code}: {entry.Key} = {value}");
            }
        }

        Assert.True(offenders.Count == 0, "Labels ending in an ellipsis:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }
}
