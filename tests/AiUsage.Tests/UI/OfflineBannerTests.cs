using System.Xml.Linq;

namespace AiUsage.Tests;

/// <summary>The one offline line at the top of the tile list.</summary>
[Trait("Layer", "UI")]
public class OfflineBannerTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void The_offline_banner_is_the_first_child_of_the_tile_list_and_follows_IsOffline_politely()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "MainWindow.xaml"));
        var panel = document.Descendants(Presentation + "StackPanel")
            .Single(p => (string?)p.Attribute(Xaml + "Name") == "ScrollContentPanel");

        var banner = panel.Elements().First();

        Assert.Equal("OfflineBanner", (string?)banner.Attribute(Xaml + "Name"));
        Assert.StartsWith("{Binding IsOffline", (string?)banner.Attribute("Visibility"), StringComparison.Ordinal);
        Assert.Equal("Polite", (string?)banner.Attribute("{http://schemas.microsoft.com/winfx/2006/xaml/presentation}AutomationProperties.LiveSetting")
            ?? banner.Attributes().SingleOrDefault(a => a.Name.LocalName == "AutomationProperties.LiveSetting")?.Value);
        Assert.Contains("Banner.Offline", banner.Descendants(Presentation + "TextBlock").Single().Attribute("Text")!.Value, StringComparison.Ordinal);
    }
}
