using System.Xml.Linq;

namespace AiUsage.Tests;

/// <summary>Scans the title bar markup as text: it carries no logic worth instantiating a window for.</summary>
[Trait("Layer", "UI")]
public class TitleBarMarkupTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void The_window_menu_leads_with_refresh()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "TitleBar.xaml"));

        var menu = document.Descendants(Presentation + "ContextMenu").Single(m => (string?)m.Attribute(Xaml + "Name") == "WindowMenu");
        var first = menu.Elements().First();
        Assert.Equal(Presentation + "MenuItem", first.Name);
        Assert.Equal("RefreshMenuItem", (string?)first.Attribute(Xaml + "Name"));
        Assert.Equal("F5", (string?)first.Attribute("InputGestureText"));
        Assert.Contains("Action.RefreshNow", (string?)first.Attribute("Header"), StringComparison.Ordinal);
    }

    /// <summary>Only the main widget shows the refresh button: every other window hosting the bar
    /// must switch it off, so a new host cannot get it by accident.</summary>
    [Fact]
    public void Every_title_bar_host_except_the_main_window_switches_the_refresh_button_off()
    {
        var views = Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views");
        var hosts = Directory.EnumerateFiles(views, "*.xaml", SearchOption.AllDirectories)
            .Where(file => !file.EndsWith(Path.Combine("Controls", "TitleBar.xaml"), StringComparison.Ordinal))
            .Select(file => (File: file, Bars: XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "TitleBar").ToList()))
            .Where(host => host.Bars.Count > 0)
            .ToList();

        Assert.True(hosts.Count >= 9, "the scan found too few title bar hosts");
        foreach (var (file, bars) in hosts)
        {
            var isMain = Path.GetFileName(file) == "MainWindow.xaml";
            foreach (var bar in bars)
                Assert.Equal(isMain ? null : "False", (string?)bar.Attribute("ShowRefresh"));
        }
    }

    [Fact]
    public void The_eye_button_draws_the_eye_icons_and_no_longer_the_sliders()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "TitleBar.xaml"));
        var eyeButton = text[text.IndexOf("x:Name=\"EyeButton\"", StringComparison.Ordinal)..text.IndexOf("<Popup x:Name=\"EyePopup\"", StringComparison.Ordinal)];

        Assert.Contains("Icon.Eye}", eyeButton, StringComparison.Ordinal);
        var code = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "TitleBar.xaml.cs"));
        Assert.Contains("Icon.EyeOff", code, StringComparison.Ordinal);
        Assert.DoesNotContain("Icon.Layout", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_layout_popup_offers_no_automatic_size_check_boxes()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "TitleBar.xaml"));

        Assert.DoesNotContain("Window.AutoHeight", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Window.AutoWidth", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_title_bar_keeps_the_eye_refresh_stats_settings_minimize_and_close_buttons_in_order()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "TitleBar.xaml"));

        var names = document.Descendants(Presentation + "Button")
            .Select(button => (string?)button.Attribute(Xaml + "Name"))
            .Where(name => name is not null && name.EndsWith("Button", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(["EyeButton", "RefreshButton", "StatsButton", "SettingsButton", "MinimizeButton", "CloseButton"], names);
    }

    /// <summary>The title text may carry the collapsed value: a tooltip shows it whole, and the
    /// screen reader keeps a stable name instead of announcing every change.</summary>
    [Fact]
    public void The_title_text_has_a_tooltip_and_a_stable_automation_name_that_never_announces_changes()
    {
        var document = XDocument.Load(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "Controls", "TitleBar.xaml"));

        var title = document.Descendants(Presentation + "TextBlock")
            .Single(t => ((string?)t.Attribute("Text") ?? "").Contains("TitleText", StringComparison.Ordinal));
        Assert.Contains("TitleText", (string?)title.Attribute("ToolTip"), StringComparison.Ordinal);
        Assert.Contains("AutomationTitle", (string?)title.Attribute("AutomationProperties.Name"), StringComparison.Ordinal);
        Assert.Equal("Off", (string?)title.Attribute("AutomationProperties.LiveSetting"));
    }
}
