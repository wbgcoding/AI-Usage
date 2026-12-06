using System.Xml.Linq;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>The help entry points are markup: the About section link and the tile menu item that only
/// shows when a tile has a problem, plus the two README answers they lead to.</summary>
[Trait("Layer", "UI")]
public class HelpEntriesTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static XDocument Load(params string[] parts) =>
        XDocument.Load(Path.Combine([RepoRoot.Find(), .. parts]));

    [Fact]
    public void The_about_section_links_to_the_faq()
    {
        var document = Load("src", "AiUsage", "Views", "SettingsWindow.xaml");

        var button = document.Descendants(Presentation + "Button")
            .Single(b => (string?)b.Attribute(Xaml + "Name") == "AboutHelpButton");
        Assert.Contains("About.Help", (string?)button.Attribute("Content"), StringComparison.Ordinal);
        Assert.Equal("https://github.com/wbgcoding/AI-Usage#faq", AppInfo.HelpUrl);
    }

    [Fact]
    public void The_help_window_is_titled_like_the_about_link_and_the_german_answers_use_german_quotes()
    {
        var views = Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views");
        var xaml = File.ReadAllText(Path.Combine(views, "HelpWindow.xaml"));
        var code = File.ReadAllText(Path.Combine(views, "HelpWindow.xaml.cs"));
        var content = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Services", "HelpContent.cs"));

        Assert.Contains("[About.Help]", xaml, StringComparison.Ordinal);
        Assert.Contains("[\"About.Help\"]", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Help.Title", xaml + code, StringComparison.Ordinal);
        Assert.Contains("„Im Akkubetrieb Strom sparen“", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\\\"Der Computer", content, StringComparison.Ordinal);
    }

    [Fact]
    public void The_about_link_and_the_tile_menu_open_the_help_window_not_the_browser()
    {
        var views = Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views");
        var settings = File.ReadAllText(Path.Combine(views, "SettingsWindow.xaml.cs"));
        var tile = File.ReadAllText(Path.Combine(views, "Controls", "ProviderTile.xaml.cs"));

        Assert.Contains("HelpWindow.ShowFor(this)", settings, StringComparison.Ordinal);
        Assert.Contains("HelpWindow.ShowFor(", tile, StringComparison.Ordinal);
        Assert.DoesNotContain("AppInfo.HelpUrl", settings, StringComparison.Ordinal);
        Assert.DoesNotContain("AppInfo.HelpUrl", tile, StringComparison.Ordinal);
    }

    [Fact]
    public void The_about_section_offers_the_introduction_again_and_raises_one_event_for_it()
    {
        var document = Load("src", "AiUsage", "Views", "SettingsWindow.xaml");

        var button = document.Descendants(Presentation + "Button")
            .Single(b => (string?)b.Attribute(Xaml + "Name") == "AboutShowWelcomeButton");
        Assert.Contains("About.ShowWelcome", (string?)button.Attribute("Content"), StringComparison.Ordinal);
        Assert.Equal("AboutShowWelcome_Click", (string?)button.Attribute("Click"));
        Assert.Contains("ShowWelcomeRequested?.Invoke", File.ReadAllText(
            Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "SettingsWindow.xaml.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_tile_menu_offers_help_only_for_failed_blocked_and_unavailable_tiles()
    {
        var document = Load("src", "AiUsage", "Views", "Controls", "ProviderTile.xaml");

        var item = document.Descendants(Presentation + "MenuItem")
            .Single(m => (string?)m.Attribute(Xaml + "Name") == "HelpMenuItem");
        Assert.Contains("Tile.Menu.Help", (string?)item.Attribute("Header"), StringComparison.Ordinal);
        var shownFor = item.Descendants(Presentation + "DataTrigger")
            .Where(t => (string?)t.Attribute("Binding") == "{Binding Status}")
            .Select(t => (string?)t.Attribute("Value"))
            .Order()
            .ToList();
        Assert.Equal(["Blocked", "Failed", "SourceUnavailable"], shownFor);
    }

    [Fact]
    public void The_readme_faq_answers_both_questions()
    {
        var readme = File.ReadAllText(Path.Combine(RepoRoot.Find(), "README.md"));

        Assert.Contains("**A tile says an agent is not answering or having problems.**", readme, StringComparison.Ordinal);
        Assert.Contains("**Numbers update less often on battery.**", readme, StringComparison.Ordinal);
    }
}
