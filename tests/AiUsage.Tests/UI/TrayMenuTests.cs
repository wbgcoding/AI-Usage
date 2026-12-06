using System.Windows;
using System.Windows.Controls;
using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

/// <summary>The tray menu: eight top-level entries, no separator lines, the window controls and the
/// notification pause each in one submenu.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TrayMenuTests
{
    private static string Text(string key) => LocalizationService.Instance[key];

    [Fact]
    public void The_top_level_lists_show_hide_stats_settings_refresh_pause_mute_widget_exit_without_separators()
    {
        var headers = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null);
            Assert.All(menu.Items.Cast<object>(), item => Assert.IsType<MenuItem>(item));
            return menu.Items.Cast<MenuItem>().Select(item => (string)item.Header).ToArray();
        });

        Assert.Equal(
            [Text("Tray.Hide"), Text("Tray.Stats"), Text("Tray.Settings"), Text("Action.RefreshNow"), Text("Tray.Pause"), Text("Tray.MuteAlerts"), Text("Tray.Widget"), Text("Tray.Exit")],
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

    [Fact]
    public void The_fetch_pause_is_a_submenu_with_an_hour_and_tomorrow_while_none_runs()
    {
        var headers = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null);
            var pause = menu.Items.Cast<MenuItem>().Single(item => (string)item.Header == Text("Tray.Pause"));
            return pause.Items.Cast<MenuItem>().Select(item => (string)item.Header).ToArray();
        });

        Assert.Equal([Text("Tray.MuteAlerts.Hour"), Text("Tray.MuteAlerts.Tomorrow")], headers);
    }

    [Fact]
    public void While_fetching_is_paused_one_plain_resume_entry_replaces_the_submenu()
    {
        var until = DateTimeOffset.Now.AddHours(2);
        var (header, children) = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null, pausedUntil: until);
            var pause = menu.Items.Cast<MenuItem>().Single(item => ((string)item.Header).StartsWith(Text("Tray.Resume").Split('{')[0], StringComparison.Ordinal));
            return ((string)pause.Header, pause.Items.Count);
        });

        Assert.Equal(LocalizationService.Instance.Format("Tray.Resume", TrayTooltipBuilder.ShortTime(until)), header);
        Assert.Equal(0, children);
    }

    [Fact]
    public void The_notification_pause_submenu_offers_an_hour_and_tomorrow_and_hides_resume_while_none_runs()
    {
        var entries = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null);
            var mute = menu.Items.Cast<MenuItem>().Single(item => (string)item.Header == Text("Tray.MuteAlerts"));
            return mute.Items.Cast<MenuItem>().Select(item => ((string)item.Header, item.Visibility)).ToArray();
        });

        Assert.Equal(3, entries.Length);
        Assert.Equal((Text("Tray.MuteAlerts.Hour"), Visibility.Visible), entries[0]);
        Assert.Equal((Text("Tray.MuteAlerts.Tomorrow"), Visibility.Visible), entries[1]);
        Assert.Equal(Visibility.Collapsed, entries[2].Visibility);
    }

    [Fact]
    public void While_a_notification_pause_runs_the_resume_entry_names_its_end()
    {
        var until = DateTimeOffset.Now.AddHours(2);
        var resume = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null, alertsMutedUntil: until);
            var mute = menu.Items.Cast<MenuItem>().Single(item => (string)item.Header == Text("Tray.MuteAlerts"));
            var last = mute.Items.Cast<MenuItem>().Last();
            return ((string)last.Header, last.Visibility);
        });

        Assert.Equal(LocalizationService.Instance.Format("Tray.MuteAlerts.Resume", TrayTooltipBuilder.ShortTime(until)), resume.Item1);
        Assert.Equal(Visibility.Visible, resume.Visibility);
    }

    [Fact]
    public void A_notification_pause_whose_time_is_up_shows_no_resume_entry()
    {
        var visibility = StaTestRunner.Run(() =>
        {
            var menu = TrayService.BuildMenu(WindowLayers.Normal, hotkeyShortcutText: null, alertsMutedUntil: DateTimeOffset.Now.AddMinutes(-1));
            var mute = menu.Items.Cast<MenuItem>().Single(item => (string)item.Header == Text("Tray.MuteAlerts"));
            return mute.Items.Cast<MenuItem>().Last().Visibility;
        });

        Assert.Equal(Visibility.Collapsed, visibility);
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
