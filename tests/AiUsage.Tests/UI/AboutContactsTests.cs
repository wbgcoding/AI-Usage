using System.Globalization;
using System.Xml.Linq;
using AiUsage.Services;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>The About card's "Contacted today" list: closed until opened, one line per address.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class AboutContactsTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void The_list_sits_in_a_named_expander_that_is_closed_by_default()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "SettingsWindow.xaml"));

        var expander = document.Descendants(Presentation + "Expander")
            .Single(e => (string?)e.Attribute(Xaml + "Name") == "AboutContactsExpander");

        Assert.Null(expander.Attribute("IsExpanded"));
        Assert.Contains("About.Contacts.Header", (string?)expander.Attribute("AutomationProperties.Name"), StringComparison.Ordinal);
        Assert.Equal("AboutContactsExpander_Expanded", (string?)expander.Attribute("Expanded"));
    }

    [Fact]
    public void One_contact_reads_once_and_several_read_with_their_count()
    {
        var loc = LocalizationService.Instance;
        var last = new DateTime(2026, 12, 6, 14, 5, 0);
        var time = last.ToString("t", CultureInfo.CurrentCulture);

        var lines = SettingsWindow.ContactLines(
            [new ContactEntry("one.example", 1, last), new ContactEntry("many.example", 3, last)], loc);

        Assert.Equal(string.Format(CultureInfo.CurrentCulture, loc["About.Contacts.Once"], "one.example", 1, time), lines[0]);
        Assert.Equal(string.Format(CultureInfo.CurrentCulture, loc["About.Contacts.Line"], "many.example", 3, time), lines[1]);
        Assert.Contains("3", lines[1], StringComparison.Ordinal);
        Assert.Contains(time, lines[1], StringComparison.Ordinal);
    }

    /// <summary>The lines are built in code, so their colour and size must be resource references: a one-time
    /// lookup would keep the old theme's values when the theme changes while the card is open.</summary>
    [Fact]
    public void The_lines_follow_a_theme_switch_through_resource_references()
    {
        var code = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "SettingsWindow.xaml.cs"));
        var start = code.IndexOf("private void FillAboutContacts()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var body = code[start..code.IndexOf("internal static IReadOnlyList<string> ContactLines(", start, StringComparison.Ordinal)];

        Assert.Contains("SetResourceReference(TextBlock.ForegroundProperty, \"Text.Secondary\")", body, StringComparison.Ordinal);
        Assert.Contains("SetResourceReference(TextBlock.FontSizeProperty, \"Font.Size.Small\")", body, StringComparison.Ordinal);
        Assert.DoesNotContain("FindResource", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_list_is_not_part_of_the_copied_support_details()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Services", "SupportReport.cs"));
        Assert.DoesNotContain("NetworkActivityLog", source, StringComparison.Ordinal);
    }
}
