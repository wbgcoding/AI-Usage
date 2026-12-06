using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using AiUsage.Views.Controls;
using Xunit;

namespace AiUsage.Tests;

[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class TitleBarTests
{
    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(true, 800, false)]
    [InlineData(false, 120, false)]
    [InlineData(false, 800, true)]
    public void EyePopupOnlyOpensWhenClosedAndNotJustClosed(bool isOpen, long msSinceClose, bool expectedOpen) =>
        Assert.Equal(expectedOpen, TitleBar.ShouldOpenEyePopup(isOpen, msSinceClose));

    [Fact]
    public void APressInsideThePopupContentIsRecognisedAndOneOutsideIsNot()
    {
        Exception? failure = null;
        (bool Text, bool Run, bool Outside)? result = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                var run = new System.Windows.Documents.Run("Tile density");
                var caption = new System.Windows.Controls.TextBlock(run);
                var root = new System.Windows.Controls.Border { Child = caption };
                var outside = new System.Windows.Controls.TextBlock();
                result = (TitleBar.IsInside(root, caption), TitleBar.IsInside(root, run), TitleBar.IsInside(root, outside));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "STA worker did not finish");

        Assert.Null(failure);
        Assert.Equal((true, true, false), result);
    }

    [Fact]
    public void AClickRightAfterTheCloseStaysClosedAndALaterOneOpens()
    {
        Exception? failure = null;
        (bool Quick, bool Later)? opened = null;

        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                opened = ClickRightAfterAndLongAfterAClose();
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

        if (!worker.Join(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("title bar test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("title bar test failed.", failure);

        // The click that follows the press which closed the popup must not reopen it; a click well
        // after the close (mouse or keyboard, both end in the same Click) opens it again.
        Assert.False(opened!.Value.Quick);
        Assert.True(opened.Value.Later);
    }

    [Fact]
    public void ALanguageSwitchFromAnotherThreadDoesNotThrowIntoATitleBar()
    {
        // The localization service is shared by every test; a bar left over from a test on another
        // STA thread must not turn a later SetLanguage into a cross-thread exception.
        TitleBar? titleBar = null;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                titleBar = CreateTitleBarOnThisThread();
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
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)));
        if (failure is not null)
            throw new InvalidOperationException("title bar setup failed.", failure);

        try
        {
            AiUsage.Services.LocalizationService.Instance.SetLanguage("en");
        }
        finally
        {
            AiUsage.Services.LocalizationService.Instance.SetLanguage("de");
        }

        GC.KeepAlive(titleBar);
    }

    [Fact]
    public void TheRefreshButtonExistsRaisesRefreshAndSpinsWhileARefreshRuns()
    {
        var result = OnSta(bar =>
        {
            var raised = 0;
            bar.RefreshRequested += (_, _) => raised++;
            bar.RefreshButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var glyph = (RefreshGlyph)bar.RefreshButton.Content;
            var idle = glyph.IsSpinning;
            bar.IsRefreshing = true;
            return (System.Windows.Automation.AutomationProperties.GetAutomationId(bar.RefreshButton), raised, idle, glyph.IsSpinning);
        });

        Assert.Equal(("RefreshButton", 1, false, true), result);
    }

    [Fact]
    public void ACollapsedBarHidesTheEyeRefreshAndStatsButtons()
    {
        var result = OnSta(bar =>
        {
            bar.ShowStats = true;
            Visibility[] Read() => [bar.EyeButton.Visibility, bar.RefreshButton.Visibility, bar.StatsButton.Visibility,
                bar.SettingsButton.Visibility, bar.MinimizeButton.Visibility, bar.CloseButton.Visibility];
            var expanded = Read();
            bar.IsCollapsed = true;
            return (expanded, Read());
        });

        Assert.All(result.expanded, v => Assert.Equal(Visibility.Visible, v));
        Assert.Equal([Visibility.Collapsed, Visibility.Collapsed, Visibility.Collapsed, Visibility.Visible, Visibility.Visible, Visibility.Visible], result.Item2);
    }

    [Fact]
    public void TheRefreshButtonFollowsShowRefreshAndNamesItselfWithTheShortcut()
    {
        var result = OnSta(bar =>
        {
            var visibleByDefault = bar.RefreshButton.Visibility;
            bar.ShowShortcutHints = true;
            var tip = (string)bar.RefreshButton.ToolTip;
            var name = System.Windows.Automation.AutomationProperties.GetName(bar.RefreshButton);
            bar.ShowRefresh = false;
            return (visibleByDefault, bar.RefreshButton.Visibility, tip, name);
        });

        Assert.Equal(Visibility.Visible, result.visibleByDefault);
        Assert.Equal(Visibility.Collapsed, result.Item2);
        Assert.Contains("F5", result.tip, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(result.name));
    }

    private sealed class HiddenSource : AiUsage.ViewModels.IHiddenCountSource
    {
        private int hiddenCount;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public int HiddenCount
        {
            get => hiddenCount;
            set
            {
                hiddenCount = value;
                PropertyChanged?.Invoke(this, new(nameof(HiddenCount)));
            }
        }
    }

    [Fact]
    public void TheEyeButtonShowsTheEyeAndCrossesItOutOnceAProviderIsHidden()
    {
        var result = OnSta(bar =>
        {
            var eye = bar.FindResource("Icon.Eye");
            var eyeOff = bar.FindResource("Icon.EyeOff");
            var source = new HiddenSource();
            var icon = (System.Windows.Shapes.Path)bar.EyeButton.Content;

            var noSource = ReferenceEquals(icon.Data, eye);
            bar.EyeSource = source;
            var none = ReferenceEquals(icon.Data, eye);
            source.HiddenCount = 1;
            var one = ReferenceEquals(icon.Data, eyeOff);
            source.HiddenCount = 0;
            return (noSource, none, one, ReferenceEquals(icon.Data, eye));
        });

        Assert.Equal((true, true, true, true), result);
    }

    /// <summary>Runs <paramref name="work"/> on a fresh title bar on its own STA thread.</summary>
    private static T OnSta<T>(Func<TitleBar, T> work)
    {
        T? value = default;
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
                    value = work(new TitleBar());
                }
                finally
                {
                    Application.Current?.Shutdown();
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                    typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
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
        if (!worker.Join(TimeSpan.FromSeconds(30)))
            throw new TimeoutException("title bar test did not finish");
        if (failure is not null)
            throw new InvalidOperationException("title bar test failed.", failure);
        return value!;
    }

    private static TitleBar CreateTitleBarOnThisThread()
    {
        using var appGate = TestApplication.BeginNew();

        var app = TestApplication.Create();
        app.InitializeComponent();
        try
        {
            return new TitleBar();
        }
        finally
        {
            Application.Current?.Shutdown();
            // The dispatcher is left running on purpose: shutting it down drops the weak listener,
            // and the leftover listener is exactly the case under test.
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
        }
    }

    private static (bool Quick, bool Later) ClickRightAfterAndLongAfterAClose()
    {
        using var appGate = TestApplication.BeginNew();

        var app = TestApplication.Create();
        app.InitializeComponent();
        try
        {
            var titleBar = new TitleBar();
            var closedAt = typeof(TitleBar).GetField("_eyeClosedAtTicks", BindingFlags.NonPublic | BindingFlags.Instance)!;

            closedAt.SetValue(titleBar, Environment.TickCount64);
            titleBar.EyeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var quick = Equals(titleBar.EyePopup.ReadLocalValue(Popup.IsOpenProperty), true);

            closedAt.SetValue(titleBar, Environment.TickCount64 - 800);
            titleBar.EyeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return (quick, Equals(titleBar.EyePopup.ReadLocalValue(Popup.IsOpenProperty), true));
        }
        finally
        {
            Application.Current?.Shutdown();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
        }
    }
}
