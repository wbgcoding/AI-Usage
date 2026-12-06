using System.Windows.Controls;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.Views.Controls;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class WindowLayerTests
{
    [Theory]
    [InlineData("{\"schemaVersion\":1,\"alwaysOnTop\":true}", WindowLayers.OnTop)]
    [InlineData("{\"schemaVersion\":1,\"AlwaysOnTop\":true}", WindowLayers.OnTop)]
    [InlineData("{\"schemaVersion\":1,\"alwaysOnTop\":false}", WindowLayers.Normal)]
    [InlineData("{\"schemaVersion\":1}", WindowLayers.Normal)]
    [InlineData("{\"schemaVersion\":1,\"windowLayer\":\"Desktop\"}", WindowLayers.Normal)]
    [InlineData("{\"schemaVersion\":1,\"windowLayer\":\"Desktop\",\"alwaysOnTop\":true}", WindowLayers.Normal)]
    [InlineData("{\"schemaVersion\":1,\"windowLayer\":\"Overlay\"}", WindowLayers.Overlay)]
    [InlineData("{\"schemaVersion\":1,\"clickThrough\":true}", WindowLayers.Overlay)]
    [InlineData("{\"schemaVersion\":1,\"clickThrough\":true,\"windowLayer\":\"Desktop\"}", WindowLayers.Overlay)]
    [InlineData("{\"schemaVersion\":1,\"clickThrough\":true,\"windowLayer\":\"Normal\"}", WindowLayers.Overlay)]
    [InlineData("{\"schemaVersion\":1,\"clickThrough\":false,\"windowLayer\":\"OnTop\"}", WindowLayers.OnTop)]
    [InlineData("{\"schemaVersion\":1,\"clickThrough\":false}", WindowLayers.Normal)]
    [InlineData("{\"schemaVersion\":1,\"windowLayer\":\"Normal\",\"alwaysOnTop\":true}", WindowLayers.Normal)]
    [InlineData("{\"schemaVersion\":1,\"windowLayer\":\"Sideways\"}", WindowLayers.Normal)]
    public void A_loaded_file_resolves_to_one_window_level(string json, string expected)
    {
        var (settings, refusal) = SettingsStore.Validate(json);

        Assert.Null(refusal);
        Assert.Equal(expected, settings!.WindowLayer);
        Assert.Null(settings.LegacyAlwaysOnTop);
        Assert.Null(settings.LegacyClickThrough);
    }

    /// <summary>MainWindow cannot be built in a test (a live window), so its wiring is read from the source:
    /// the level change and the setting change both reach the one method that sets the button, and a
    /// minimize without a button goes to the tray, because a minimized window with no button cannot be found.</summary>
    [Fact]
    public void The_main_window_applies_the_taskbar_button_on_a_level_or_setting_change_and_minimizes_to_the_tray_without_it()
    {
        var views = Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views");
        var code = File.ReadAllText(Path.Combine(views, "MainWindow.xaml.cs"));
        var ini = File.ReadAllText(Path.Combine(views, "MainWindow.SettingsIni.cs"));

        var layer = code.IndexOf("private void ApplyWindowLayer(", StringComparison.Ordinal);
        Assert.True(layer >= 0);
        Assert.Contains("ApplyTaskbarButton();", code[layer..code.IndexOf("private bool TaskbarButtonVisible", layer, StringComparison.Ordinal)], StringComparison.Ordinal);
        Assert.Contains("nameof(SettingsViewModel.TaskbarButton)", ini, StringComparison.Ordinal);
        Assert.Contains("ApplyTaskbarButton();", ini, StringComparison.Ordinal);

        var minimize = code.IndexOf("private void TitleBarControl_MinimizeRequested(", StringComparison.Ordinal);
        Assert.True(minimize >= 0);
        var body = code[minimize..code.IndexOf("WindowState = WindowState.Minimized;", minimize, StringComparison.Ordinal)];
        Assert.Contains("if (!TaskbarButtonVisible)", body, StringComparison.Ordinal);
        Assert.Contains("HideToTray();", body, StringComparison.Ordinal);
    }

    /// <summary>Switching the button off while the window is minimized must not leave a minimized
    /// tool window nobody can reach: the apply method itself sends it to the tray.</summary>
    [Fact]
    public void Switching_the_taskbar_button_off_while_minimized_sends_the_window_to_the_tray()
    {
        var code = File.ReadAllText(Path.Combine(RepoRoot.Find(), "src", "AiUsage", "Views", "MainWindow.xaml.cs"));

        var apply = code.IndexOf("private void ApplyTaskbarButton()", StringComparison.Ordinal);
        Assert.True(apply >= 0);
        var body = code[apply..code.IndexOf("private void ApplyOverlay(", apply, StringComparison.Ordinal)];
        Assert.Contains("!TaskbarButtonVisible", body, StringComparison.Ordinal);
        Assert.Contains("WindowState == WindowState.Minimized", body, StringComparison.Ordinal);
        Assert.Contains("HideToTray();", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_old_click_through_switch_is_never_written_back_and_the_overlay_survives_a_round_trip()
    {
        using var directory = TestPaths.CreateDisposableDirectory("ai-usage-window-layer");
        using var store = new SettingsStore(directory);
        var (migrated, _) = SettingsStore.Validate("{\"schemaVersion\":1,\"clickThrough\":true}");

        store.SaveNow(migrated!);
        var json = File.ReadAllText(Path.Combine(directory, "settings.json"));

        Assert.DoesNotContain("clickThrough\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"windowLayer\": \"Overlay\"", json, StringComparison.Ordinal);
        using var reload = new SettingsStore(directory);
        Assert.Equal(WindowLayers.Overlay, reload.Load().WindowLayer);
    }

    [Fact]
    public void The_old_flag_is_never_written_back_and_the_level_survives_a_round_trip()
    {
        using var directory = TestPaths.CreateDisposableDirectory("ai-usage-window-layer");
        using var store = new SettingsStore(directory);
        var (migrated, _) = SettingsStore.Validate("{\"schemaVersion\":1,\"alwaysOnTop\":true}");

        store.SaveNow(migrated!);
        var json = File.ReadAllText(Path.Combine(directory, "settings.json"));

        Assert.DoesNotContain("alwaysOnTop", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"windowLayer\": \"OnTop\"", json, StringComparison.Ordinal);
        using var reload = new SettingsStore(directory);
        Assert.Equal(WindowLayers.OnTop, reload.Load().WindowLayer);
    }

    [Fact]
    public void A_fresh_install_starts_with_a_normal_window()
    {
        using var directory = TestPaths.CreateDisposableDirectory("ai-usage-window-layer");
        using var store = new SettingsStore(directory);

        Assert.Equal(WindowLayers.Normal, store.Load().WindowLayer);
    }

    [Theory]
    [InlineData("OnTop", "OnTop")]
    [InlineData("overlay", "Overlay")]
    [InlineData("desktop", "Normal")]
    [InlineData(null, "Normal")]
    [InlineData("", "Normal")]
    [InlineData("Floating", "Normal")]
    public void A_stored_value_is_normalized_to_a_known_level(string? stored, string expected) =>
        Assert.Equal(expected, WindowLayers.Normalize(stored));

    [Fact]
    public void The_window_level_menu_checks_exactly_one_entry_and_reports_a_pick()
    {
        var result = StaTestRunner.Run(() =>
        {
            var menu = new WindowLayerMenu(WindowLayers.Normal);
            string? chosen = null;
            menu.Chosen += (_, layer) => chosen = layer;

            menu.Select(WindowLayers.Overlay);
            var afterSelect = CheckedTags(menu.Header);
            var raisedBySelect = chosen;

            var onTop = menu.Header.Items.Cast<MenuItem>().First(i => (string)i.Tag == WindowLayers.OnTop);
            onTop.RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));

            return new MenuResult(afterSelect, raisedBySelect, chosen, CheckedTags(menu.Header),
                (string)menu.Header.Header, menu.Header.Items.Cast<MenuItem>().Select(i => (string)i.Header).ToArray());
        });

        Assert.Equal(WindowLayers.Overlay, result.CheckedAfterSelect);
        Assert.Null(result.RaisedBySelect);
        Assert.Equal(WindowLayers.OnTop, result.Picked);
        Assert.Equal(WindowLayers.OnTop, result.CheckedAfterPick);
        Assert.False(string.IsNullOrEmpty(result.ParentHeader));
        Assert.Equal(3, result.ChildHeaders.Length);
        Assert.All(result.ChildHeaders, header => Assert.False(string.IsNullOrEmpty(header)));
    }

    [Fact]
    public void The_title_bar_menu_and_the_tray_menu_both_offer_the_three_levels()
    {
        var (titleBarMenu, trayMenu) = StaTestRunner.Run(() =>
        {
            var titleBar = new TitleBar { ShowWindowMenu = true };
            titleBar.SetWindowLayer(WindowLayers.Overlay);
            var tray = TrayService.BuildMenu(WindowLayers.Overlay, hotkeyShortcutText: null);
            return (LayerEntries(titleBar.WindowMenu), LayerEntries(tray));
        });

        foreach (var entries in new[] { titleBarMenu, trayMenu })
        {
            Assert.Equal(["Normal", "OnTop", "Overlay"], entries.All);
            Assert.Equal(WindowLayers.Overlay, entries.Checked);
        }
    }

    private static string CheckedTags(MenuItem parent) =>
        string.Join(",", parent.Items.Cast<MenuItem>().Where(i => i.IsChecked && i.Tag is string).Select(i => (string)i.Tag));

    private static (string[] All, string Checked) LayerEntries(ContextMenu menu)
    {
        var parent = menu.Items.OfType<MenuItem>().Single(item => item.Items.OfType<MenuItem>().Count(i => i.Tag is string) == 3);
        return (parent.Items.Cast<MenuItem>().Where(i => i.Tag is string).Select(i => (string)i.Tag).ToArray(), CheckedTags(parent));
    }

    private sealed record MenuResult(
        string CheckedAfterSelect, string? RaisedBySelect, string? Picked, string CheckedAfterPick, string ParentHeader, string[] ChildHeaders);
}
