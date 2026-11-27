using System.Windows;
using System.Windows.Controls;
using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>The tray menu: seven top-level entries, no separator lines, the window controls in one submenu.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TrayMenuTests
{
    private static string Text(string key) => LocalizationService.Instance[key];

    [Fact]
    public void The_top_level_lists_show_hide_stats_settings_refresh_pause_widget_exit_without_separators()
    {
        var headers = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null);
            Assert.All(menu.Items.Cast<object>(), item => Assert.IsType<MenuItem>(item));
            return menu.Items.Cast<MenuItem>().Select(item => (string)item.Header).ToArray();
        });

        Assert.Equal(
            [Text("Tray.Hide"), Text("Tray.Stats"), Text("Tray.Settings"), Text("Action.RefreshNow"), Text("Tray.Pause"), Text("Tray.Widget"), Text("Tray.Exit")],
            headers);
    }

    [Fact]
    public void The_widget_submenu_holds_the_three_levels_then_reset_position()
    {
        var (headers, tags, checkable) = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Overlay, hotkeyShortcutText: null);
            var widget = menu.Items.Cast<MenuItem>().Single(item => (string)item.Header == Text("Tray.Widget"));
            Assert.All(widget.Items.Cast<object>(), item => Assert.IsType<MenuItem>(item));
            var items = widget.Items.Cast<MenuItem>().ToList();
            return (items.Select(item => (string)item.Header).ToArray(),
                items.Select(item => item.Tag as string).ToArray(),
                items.Select(item => (item.IsCheckable, item.IsChecked)).ToArray());
        });

        Assert.Equal(4, headers.Length);
        Assert.Equal(new string?[] { WindowLayers.Normal, WindowLayers.OnTop, WindowLayers.Overlay, null }, tags);
        Assert.Equal(Text("WindowLayer.Overlay"), headers[2]);
        Assert.Equal(Text("Tray.ResetPosition"), headers[3]);
        Assert.Equal([(true, false), (true, false), (true, true)], checkable.Take(3));
        Assert.False(checkable[3].IsCheckable);
    }

    [Theory]
    [InlineData(true, "Tray.Hide")]
    [InlineData(false, "Tray.Show")]
    public void The_first_entry_is_bold_and_follows_the_widget_visibility(bool widgetVisible, string key)
    {
        var (header, weight, gesture) = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: "Ctrl+Alt+U", widgetVisible: widgetVisible);
            var first = (MenuItem)menu.Items[0];
            return ((string)first.Header, first.FontWeight, first.InputGestureText);
        });

        Assert.Equal(Text(key), header);
        Assert.Equal(FontWeights.SemiBold, weight);
        Assert.Equal(GlobalHotkey.FormatForDisplay("Ctrl+Alt+U"), gesture);
    }
}
