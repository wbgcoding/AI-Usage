using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.Storage;
using AiUsage.ViewModels;
using AiUsage.Views;
using Xunit;

namespace AiUsage.Tests;

/// <summary>How the real <see cref="SettingsWindow"/> takes input: keyboard steps on the retention
/// slider, a half-typed account name when the window closes, text with an underscore in a check
/// list. Built and laid out off screen on an STA thread (never shown).</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class SettingsWindowInputTests
{
    [Fact]
    public void The_retention_slider_steps_from_rung_to_rung_on_the_keyboard()
    {
        RunOnSta((window, viewModel) =>
        {
            Lay(window);
            var slider = FindLogical<Slider>(window, s => s.Maximum == 3650);
            viewModel.HistoryRetentionDays = 365;

            Slider.IncreaseSmall.Execute(null, slider);
            Assert.Equal(730, viewModel.HistoryRetentionDays);

            Slider.DecreaseSmall.Execute(null, slider);
            Slider.DecreaseSmall.Execute(null, slider);
            Assert.Equal(180, viewModel.HistoryRetentionDays);

            Slider.IncreaseLarge.Execute(null, slider);
            Assert.Equal(365, viewModel.HistoryRetentionDays);

            // The same rungs the view model snaps to, so the two lists cannot drift apart.
            Assert.Equal(SettingsRanges.RetentionRungsDays.Select(rung => (double)rung), slider.Ticks);
        });
    }

    [Fact]
    public void An_account_name_typed_just_before_the_window_closes_is_kept()
    {
        RunOnSta((window, viewModel) =>
        {
            viewModel.SelectedCategory = "Providers";
            Lay(window);
            var tile = viewModel.Main.Tiles[0];
            var box = FindVisual<TextBox>((UIElement)window.Content, b => b.Name == "AccountNameBox" && ReferenceEquals(b.DataContext, tile));
            Assert.Equal("", tile.AccountName);

            // Typed, never left: Esc and Alt+F4 close the window with the box still focused.
            FocusManager.SetFocusedElement(window, box);
            box.Text = "Work";
            Assert.Equal("", tile.AccountName);

            window.Close();

            Assert.Equal("Work", tile.AccountName);
        });
    }

    private static T FindVisual<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T hit && match(hit))
                return hit;
            try
            {
                return FindVisual(child, match);
            }
            catch (InvalidOperationException)
            {
                // Not under this child; keep looking.
            }
        }
        throw new InvalidOperationException($"No {typeof(T).Name} found.");
    }

    // The bindings only attach once the window content has been laid out.
    private static void Lay(SettingsWindow window)
    {
        var root = (UIElement)window.Content;
        root.Measure(new Size(560, 900));
        root.Arrange(new Rect(0, 0, 560, 900));
        root.UpdateLayout();
    }

    private static T FindLogical<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            if (child is T hit && match(hit))
                return hit;
            try
            {
                return FindLogical(child, match);
            }
            catch (InvalidOperationException)
            {
                // Not under this child; keep looking.
            }
        }
        throw new InvalidOperationException($"No {typeof(T).Name} found.");
    }

    private static void RunOnSta(Action<SettingsWindow, SettingsViewModel> check)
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

                    var settingsStore = new SettingsStore(TestPaths.CreateDirectory("settings-window-input"));
                    var settings = new AppSettings();
                    var mainViewModel = new MainViewModel(settingsStore, settings);
                    var settingsViewModel = new SettingsViewModel(mainViewModel, settings, settingsStore,
                        isAutostartEnabled: () => false,
                        enableAutostart: _ => true,
                        disableAutostart: () => true,
                        applyLanguage: _ => { },
                        loadThemeDictionary: LoadFromProductionAssembly,
                        fetchLatestRelease: _ => Task.FromResult<UpdateCheck.Release?>(null));

                    check(new SettingsWindow(settingsViewModel), settingsViewModel);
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
            throw new TimeoutException("SettingsWindow input check did not finish");
        if (failure is not null)
            throw new InvalidOperationException("SettingsWindow input check failed.", failure);
    }

    private static ResourceDictionary LoadFromProductionAssembly(Uri relativeUri) =>
        new() { Source = new Uri("pack://application:,,,/AI-Usage;component/" + relativeUri.OriginalString, UriKind.Absolute) };

    private static void ResetApplicationCurrent() =>
        typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
}
