using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>Layout checks on the real <see cref="SettingsWindow"/>, built and measured off screen
/// on an STA thread (never shown).</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class SettingsWindowLayoutTests
{
    [Fact]
    public void Scrolling_the_content_leaves_the_category_list_where_it_is()
    {
        RunOnSta(window =>
        {
            var root = (UIElement)window.Content;
            root.Measure(new Size(560, 300));
            root.Arrange(new Rect(0, 0, 560, 300));
            root.UpdateLayout();

            var before = window.CategoryList.TranslatePoint(new Point(0, 0), root);
            Assert.True(window.ContentScroll.ScrollableHeight > 0, "the content must be taller than the viewport for this check");

            window.ContentScroll.ScrollToEnd();
            root.UpdateLayout();

            Assert.True(window.ContentScroll.VerticalOffset > 0);
            var after = window.CategoryList.TranslatePoint(new Point(0, 0), root);
            Assert.Equal(before, after);
        });
    }

    [Fact]
    public void Escape_in_the_hotkey_box_closes_the_window_without_reaching_the_box()
    {
        RunOnSta(window =>
        {
            Lay(window, 560);
            var closed = false;
            window.Closed += (_, _) => closed = true;
            using var source = new System.Windows.Interop.HwndSource(0, 0, 0, 0, 0, "escape-test", IntPtr.Zero);
            var args = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Escape)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent,
            };

            window.HotkeyCaptureBox.RaiseEvent(args);

            Assert.True(closed);
            Assert.True(args.Handled);
            Assert.False(((SettingsViewModel)window.DataContext).Main.HotkeyNeedsModifier);
        });
    }

    private static UIElement Lay(SettingsWindow window, double width)
    {
        var root = (UIElement)window.Content;
        root.Measure(new Size(width, 900));
        root.Arrange(new Rect(0, 0, width, 900));
        root.UpdateLayout();
        return root;
    }

    [Fact]
    public void Theme_size_and_Mica_share_one_row()
    {
        RunOnSta(window =>
        {
            // Mica is hidden for the test theme; show it so its place can be measured.
            window.MicaCheck.Visibility = Visibility.Visible;
            var root = Lay(window, 560);

            var themes = window.ThemeSwatches.TranslatePoint(new Point(0, 0), root);
            var zoom = window.ZoomCombo.TranslatePoint(new Point(0, 0), root);
            var mica = window.MicaCheck.TranslatePoint(new Point(0, 0), root);
            Assert.True(zoom.X >= themes.X + window.ThemeSwatches.ActualWidth, "The size picker must sit right of the theme swatches");
            Assert.True(mica.X >= zoom.X + window.ZoomCombo.ActualWidth, "Mica must sit right of the size picker");
            Assert.True(zoom.Y < themes.Y + window.ThemeSwatches.ActualHeight, "The size picker must share the theme row");
            Assert.True(mica.Y < zoom.Y + window.ZoomCombo.ActualHeight && mica.Y + window.MicaCheck.ActualHeight > zoom.Y,
                "Mica must sit level with the size picker");
        });
    }

    [Fact]
    public void At_the_default_width_all_theme_swatches_fit_one_line()
    {
        RunOnSta(window =>
        {
            window.MicaCheck.Visibility = Visibility.Visible;
            var root = Lay(window, 560);
            var first = (FrameworkElement)window.ThemeSwatches.ItemContainerGenerator.ContainerFromIndex(0);
            var last = (FrameworkElement)window.ThemeSwatches.ItemContainerGenerator.ContainerFromIndex(window.ThemeSwatches.Items.Count - 1);
            var widths = string.Join("/", Enumerable.Range(0, window.ThemeSwatches.Items.Count).Select(i => ((FrameworkElement)window.ThemeSwatches.ItemContainerGenerator.ContainerFromIndex(i)).ActualWidth.ToString("0")));
            Assert.True(Math.Abs(first.TranslatePoint(new Point(0, 0), root).Y - last.TranslatePoint(new Point(0, 0), root).Y) < 1, $"panel {window.ThemeSwatches.ActualWidth:0}, swatches {widths}, zoom {window.ZoomCombo.ActualWidth:0}, mica {window.MicaCheck.ActualWidth:0}");
        });
    }

    [Fact]
    public void Without_Mica_the_size_picker_keeps_its_place()
    {
        RunOnSta(window =>
        {
            var root = Lay(window, 560);
            var shown = window.ZoomCombo.TranslatePoint(new Point(0, 0), root);

            window.MicaCheck.Visibility = Visibility.Visible;
            var root2 = Lay(window, 560);

            Assert.Equal(shown, window.ZoomCombo.TranslatePoint(new Point(0, 0), root2));
        });
    }

    [Fact]
    public void The_taskbar_button_row_sits_directly_under_the_window_level_row_and_lists_three_rules()
    {
        RunOnSta(window =>
        {
            var root = Lay(window, 560);

            var level = window.WindowLayerCombo.TranslatePoint(new Point(0, 0), root);
            var taskbar = window.TaskbarButtonCombo.TranslatePoint(new Point(0, 0), root);
            var fullscreen = window.HideOnFullscreenCheck.TranslatePoint(new Point(0, 0), root);
            Assert.True(taskbar.Y > level.Y + window.WindowLayerCombo.ActualHeight, "The taskbar button row must sit below the window level");
            Assert.True(taskbar.Y < fullscreen.Y, "The taskbar button row must come before the full-screen option");
            Assert.Equal(3, window.TaskbarButtonCombo.Items.Count);
            Assert.Equal("Auto", ((AiUsage.ViewModels.Choice<string>)window.TaskbarButtonCombo.SelectedItem).Value);
        });
    }

    [Fact]
    public void Arrangement_density_and_order_share_one_row_left_to_right()
    {
        RunOnSta(window =>
        {
            var root = Lay(window, 560);
            var layout = window.LayoutCombo.TranslatePoint(new Point(0, 0), root);
            var density = window.DensityCombo.TranslatePoint(new Point(0, 0), root);
            var order = window.TileOrderCombo.TranslatePoint(new Point(0, 0), root);

            Assert.Equal(layout.Y, density.Y, 0.5);
            Assert.Equal(layout.Y, order.Y, 0.5);
            Assert.True(layout.X < density.X && density.X < order.X, "order must be Arrangement, density, order");
            AssertInsideViewport(window, window.TileOrderCombo);
        });
    }

    /// <summary>The narrowest window wraps the row rather than cutting a picker's value short
    /// ("Automatisch" needs more than a third of it).</summary>
    [Fact]
    public void The_tile_pickers_keep_their_values_whole_in_the_narrowest_window()
    {
        RunOnSta(window =>
        {
            Lay(window, 480);
            foreach (var combo in new[] { window.LayoutCombo, window.DensityCombo, window.TileOrderCombo })
            {
                combo.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(combo.ActualWidth + 0.5 >= combo.DesiredSize.Width,
                    $"{combo.Name} has {combo.ActualWidth}, needs {combo.DesiredSize.Width}");
                AssertInsideViewport(window, combo);
            }
        });
    }

    private static void AssertInsideViewport(SettingsWindow window, FrameworkElement element)
    {
        var viewport = window.ContentScroll.ViewportWidth;
        var right = element.TranslatePoint(new Point(element.ActualWidth, 0), window.ContentScroll).X;
        Assert.True(right <= viewport + 0.5, $"{element.Name} reaches {right}, viewport {viewport}");
    }

    [Fact]
    public void The_tray_popup_account_list_sits_right_of_the_tray_icon_picker()
    {
        RunOnSta(window =>
        {
            var root = Lay(window, 560);
            var icon = window.TrayProviderCombo.TranslatePoint(new Point(0, 0), root);
            var accounts = window.TrayPopupAccountsList.TranslatePoint(new Point(0, 0), root);

            Assert.Equal(icon.Y, accounts.Y, 0.5);
            Assert.True(accounts.X > icon.X + window.TrayProviderCombo.ActualWidth, "account list must sit right of the icon picker");
        });
    }

    [Fact]
    public void Each_provider_row_shows_name_status_and_sign_in_on_one_line_and_the_columns_line_up()
    {
        RunOnSta(window =>
        {
            ((SettingsViewModel)window.DataContext).SelectedCategory = "Providers";
            var tiles = ((SettingsViewModel)window.DataContext).Main.Tiles;
            foreach (var width in new[] { 560d, 480d })
            {
                Lay(window, width);
                var statusX = new List<double>();
                var viewport = window.ContentScroll.ViewportWidth;
                for (var i = 0; i < tiles.Count; i++)
                {
                    var block = (FrameworkElement)window.ProviderSettingsList.ItemContainerGenerator.ContainerFromIndex(i);
                    if (block.ActualWidth <= 0)
                        continue;

                    var name = TextBlocks(block).First(t => t.Text == tiles[i].HeaderDisplayName);
                    var status = TextBlocks(block).First(t => t.Text == tiles[i].SettingsRowText);
                    var nameBox = name.TranslatePoint(new Point(0, 0), window.ContentScroll);
                    var statusBox = status.TranslatePoint(new Point(0, 0), window.ContentScroll);

                    Assert.True(statusBox.X >= nameBox.X + name.ActualWidth, $"{tiles[i].ProviderId}: status must sit right of the name at {width}");
                    Assert.True(statusBox.Y < nameBox.Y + name.ActualHeight && statusBox.Y + status.ActualHeight > nameBox.Y,
                        $"{tiles[i].ProviderId}: status must share the name's line at {width}");
                    Assert.True(statusBox.X + status.ActualWidth <= viewport + 0.5, $"{tiles[i].ProviderId}: status reaches past the viewport at {width}");
                    statusX.Add(statusBox.X);
                }

                Assert.NotEmpty(statusX);
                Assert.All(statusX, x => Assert.Equal(statusX[0], x, 0.5));
            }
        });
    }

    private static IEnumerable<TextBlock> TextBlocks(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock text)
                yield return text;
            foreach (var inner in TextBlocks(child))
                yield return inner;
        }
    }

    [Fact]
    public void The_fullscreen_label_stays_on_one_line_at_the_default_width_and_wraps_without_clipping_at_the_minimum()
    {
        RunOnSta(window =>
        {
            var root = Lay(window, 560);
            var label = (TextBlock)window.HideOnFullscreenCheck.Content;
            var oneLine = label.FontFamily.LineSpacing * label.FontSize;
            Assert.True(label.ActualHeight <= oneLine * 1.3, $"label height {label.ActualHeight} vs one line {oneLine}");

            root = Lay(window, 480);
            var viewport = window.ContentScroll.ViewportWidth;
            var box = window.HideOnFullscreenCheck;
            var right = box.TranslatePoint(new Point(box.ActualWidth, 0), window.ContentScroll).X;
            Assert.True(right <= viewport + 0.5, $"{box.Name} reaches {right} but the viewport is {viewport}");
            Assert.True(box.ActualWidth >= 90, $"{box.Name} is only {box.ActualWidth} wide");
        });
    }

    private static void RunOnSta(Action<SettingsWindow> check)
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                using var appGate = TestApplication.BeginNew();
                var app = TestApplication.Create();
                app.InitializeComponent();
                try
                {
                    ThemeService.Apply(AppTheme.Nebula, Application.Current!.Resources.MergedDictionaries, LoadFromProductionAssembly, () => false);

                    var settingsStore = new SettingsStore(TestPaths.CreateDirectory("settings-window-layout"));
                    var settings = new AppSettings();
                    var mainViewModel = new MainViewModel(settingsStore, settings);
                    var settingsViewModel = new SettingsViewModel(mainViewModel, settings, settingsStore,
                        isAutostartEnabled: () => false,
                        enableAutostart: _ => true,
                        disableAutostart: () => true,
                        applyLanguage: _ => { },
                        loadThemeDictionary: LoadFromProductionAssembly,
                        fetchLatestRelease: _ => Task.FromResult<UpdateCheck.Release?>(null));

                    check(new SettingsWindow(settingsViewModel));
                }
                finally
                {
                    Application.Current?.Shutdown();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                    ResetApplicationCurrent();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
        };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();

        if (!worker.Join(TimeSpan.FromSeconds(60)))
            throw new TimeoutException("SettingsWindow layout walk did not finish");
        if (failure is not null)
            throw new InvalidOperationException("SettingsWindow layout walk failed.", failure);
    }

    private static ResourceDictionary LoadFromProductionAssembly(Uri relativeUri) =>
        new() { Source = new Uri("pack://application:,,,/AI-Usage;component/" + relativeUri.OriginalString, UriKind.Absolute) };

    private static void ResetApplicationCurrent() =>
        typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
}
