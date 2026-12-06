using System.Windows.Controls;
using System.Xml.Linq;
using AiUsage.Views.Controls;

namespace AiUsage.Tests;

/// <summary>The right-click menus carry no separator lines and list related entries together.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class ContextMenuOrderTests
{
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string Src(params string[] parts) => Path.Combine([RepoRoot.Find(), "src", "AiUsage", .. parts]);

    [Fact]
    public void No_popup_or_context_menu_draws_a_separator()
    {
        var hits = Directory.EnumerateFiles(Src(), "*.*", SearchOption.AllDirectories)
            .Where(f => (f.EndsWith(".xaml", StringComparison.Ordinal) || f.EndsWith(".cs", StringComparison.Ordinal))
                        && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select(line => (File: Path.GetFileName(f), Line: line)))
            .Where(x => x.Line.Contains("<Separator", StringComparison.Ordinal) || x.Line.Contains("new Separator", StringComparison.Ordinal))
            .Select(x => x.File)
            .ToList();

        Assert.Empty(hits);
    }

    [Fact]
    public void The_title_bar_menu_lists_refresh_window_level_collapse_minimize_close()
    {
        var items = StaTestRunner.Run(() =>
        {
            var titleBar = new TitleBar { ShowWindowMenu = true };
            return titleBar.WindowMenu.Items.Cast<object>().Select(item => item switch
            {
                MenuItem { Items.Count: 3 } => "level",
                MenuItem menuItem => (menuItem.Name ?? "") + "|" + (menuItem.Header as string ?? ""),
                _ => item.GetType().Name,
            }).ToList();
        });

        Assert.Equal(5, items.Count);
        Assert.StartsWith("RefreshMenuItem|", items[0], StringComparison.Ordinal);
        Assert.Equal("level", items[1]);
        Assert.StartsWith("CollapseMenuItem|", items[2], StringComparison.Ordinal);
    }

    [Fact]
    public void The_tile_menu_density_submenu_offers_like_all_full_and_small_with_the_current_pin_checked()
    {
        var document = XDocument.Load(Src("Views", "Controls", "ProviderTile.xaml"));
        var submenu = document.Descendants(Presentation + "MenuItem")
            .Single(m => (string?)m.Attribute(Xaml + "Name") == "DensityMenuItem");
        Assert.Contains("Tile.Menu.Density", (string?)submenu.Attribute("Header"), StringComparison.Ordinal);

        var entries = submenu.Elements(Presentation + "MenuItem")
            .Select(m => ((string?)m.Attribute("CommandParameter"), (string?)m.Attribute("Command"), (string?)m.Attribute("IsChecked"), (string?)m.Attribute("Header")))
            .ToList();

        Assert.Equal(3, entries.Count);
        Assert.All(entries, e => Assert.Equal("{Binding SetDensityPinCommand}", e.Item2));
        Assert.Equal(["", "Full", "Mini"], entries.Select(e => e.Item1));
        Assert.Equal(
            ["{Binding IsDensityPinNone, Mode=OneWay}", "{Binding IsDensityPinFull, Mode=OneWay}", "{Binding IsDensityPinMini, Mode=OneWay}"],
            entries.Select(e => e.Item3));
        Assert.Contains("Tile.Menu.DensityLikeAll", entries[0].Item4, StringComparison.Ordinal);
        Assert.Contains("Density.Full", entries[1].Item4, StringComparison.Ordinal);
        Assert.Contains("Density.Mini", entries[2].Item4, StringComparison.Ordinal);
    }

    [Fact]
    public void The_tile_menu_puts_copy_details_before_the_chart_toggle()
    {
        var document = XDocument.Load(Src("Views", "Controls", "ProviderTile.xaml"));
        var menu = document.Descendants(Presentation + "ContextMenu").Single();

        var commands = menu.Elements(Presentation + "MenuItem")
            .Select(item => (string?)item.Attribute("Command") ?? (item.HasElements && item.Elements(Presentation + "MenuItem").Any() ? "(submenu)" : "(click)"))
            .ToList();

        Assert.Equal(
        [
            "{Binding RefreshCommand}", "{Binding OpenUsagePageCommand}", "{Binding OpenStatusPageCommand}",
            "{Binding ShowTokenStatsCommand}", "{Binding ToggleDetailsCommand}",
            "{Binding CopyDetailsCommand}", "{Binding ToggleChartCommand}", "(submenu)", "(click)",
            "{Binding OpenSettingsCommand}", "{Binding HideCommand}", "{Binding SignOutCommand}",
        ], commands);
    }
}
