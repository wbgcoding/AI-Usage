using System.Globalization;
using AiUsage.Services;
using AiUsage.ViewModels;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The statistics index line of the settings names its entry count as a label, so no noun has to agree with it.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "Logic")]
public class IndexSizePluralTests
{
    [Theory]
    [InlineData("pl", 1, "Wpisy w indeksie: 1, ")]
    [InlineData("pl", 2, "Wpisy w indeksie: 2, ")]
    [InlineData("pl", 22, "Wpisy w indeksie: 22, ")]
    [InlineData("ro", 20, "Intrări în index: 20, ")]
    [InlineData("en", 1, "Index entries: 1, ")]
    [InlineData("en", 20, "Index entries: 20, ")]
    public void The_index_line_names_the_count_as_a_label(string language, long entries, string expectedStart)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        LocalizationService.Instance.SetLanguage(language);
        try
        {
            var text = SettingsViewModel.FormatStatsIndexSize((entries, 5 * 1024 * 1024));
            Assert.StartsWith(expectedStart, text);
            Assert.True(text.Length > expectedStart.Length, "the size must follow the count");
        }
        finally
        {
            LocalizationService.Instance.SetLanguage("de");
            CultureInfo.CurrentCulture = previous;
        }
    }
}
