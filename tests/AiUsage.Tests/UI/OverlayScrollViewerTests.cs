using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Xml.Linq;
using AiUsage.Services;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// The widget's scroll bar used to take its width from the tile list. Content whose height follows
/// its width (the day grid's cells shrink with the width it reports after each layout) then got
/// shorter under the bar, fitted, lost the bar, widened, grew and needed the bar again: the bar and
/// the window height pumped back and forth without end. These tests rebuild that loop with the
/// stock ScrollViewer and prove the widget's overlay style keeps one content width, so it cannot loop.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class OverlayScrollViewerTests
{
    private const double ViewportWidth = 305;
    private const double ViewportHeight = 200;
    private const int FlipLimit = 20;
    private static readonly TimeSpan SettleTime = TimeSpan.FromMilliseconds(600);

    [Fact]
    public void The_stock_scroll_viewer_loops_on_width_fed_content()
    {
        var run = Run(useOverlayStyle: false);

        Assert.True(run.BarFlips >= FlipLimit, $"the repro needs the stock bar to keep flipping, saw {run.BarFlips} flips");
    }

    [Fact]
    public void The_overlay_scroll_viewer_keeps_the_content_width_and_settles()
    {
        var run = Run(useOverlayStyle: true);

        Assert.Equal(0, run.BarFlips);
        Assert.True(run.BarVisible, "content taller than the viewport still shows its bar");
        Assert.Equal(ViewportWidth, run.ContentWidth, 3);
    }

    [Fact]
    public void The_widget_tile_list_uses_the_overlay_style()
    {
        var xaml = XDocument.Parse(SourceScan.Read("src", "AiUsage", "Views", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var scroll = xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "ContentScroll");

        Assert.Equal("{StaticResource OverlayScrollViewer}", (string?)scroll.Attribute("Style"));
        Assert.Null(scroll.Attribute("VerticalScrollBarVisibility"));
    }

    private sealed record Result(int BarFlips, bool BarVisible, double ContentWidth);

    private static Result Run(bool useOverlayStyle)
    {
        Result? result = null;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try
            {
                result = Drive(useOverlayStyle);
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
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "the scroll viewer test did not finish");
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return result!;
    }

    private static Result Drive(bool useOverlayStyle)
    {
        using var appGate = TestApplication.BeginNew();
        var app = TestApplication.Create();
        app.InitializeComponent();
        try
        {
            ThemeService.Apply(AppTheme.Dark, Application.Current!.Resources.MergedDictionaries, LoadFromProductionAssembly, () => false);

            var block = new WidthFedBlock();
            var scroll = new ScrollViewer
            {
                Content = block,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            if (useOverlayStyle)
                scroll.Style = (Style)Application.Current.FindResource("OverlayScrollViewer");

            // The loop never drains the dispatcher's layout and data-bind work, so the run is cut off
            // by a timer that outranks both, or once the bar has flipped often enough to prove it.
            var frame = new DispatcherFrame();
            var flips = 0;
            var last = (Visibility?)null;
            scroll.LayoutUpdated += (_, _) =>
            {
                var now = scroll.ComputedVerticalScrollBarVisibility;
                if (last is { } previous && previous != now && ++flips >= FlipLimit)
                    frame.Continue = false;
                last = now;
            };
            var stop = new DispatcherTimer(SettleTime, DispatcherPriority.Send, (_, _) => frame.Continue = false, Dispatcher.CurrentDispatcher);

            scroll.Measure(new Size(ViewportWidth, ViewportHeight));
            scroll.Arrange(new Rect(0, 0, ViewportWidth, ViewportHeight));
            Dispatcher.PushFrame(frame);
            stop.Stop();

            return new Result(flips, scroll.ComputedVerticalScrollBarVisibility == Visibility.Visible, block.ActualWidth);
        }
        finally
        {
            Application.Current?.Shutdown();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
            typeof(Application).GetField("_appInstance", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
        }
    }

    private static ResourceDictionary LoadFromProductionAssembly(Uri relativeUri) =>
        new() { Source = new Uri("pack://application:,,,/AI-Usage;component/" + relativeUri.OriginalString, UriKind.Absolute) };

    /// <summary>Taller when wider, like the day grid: it learns its width from its own SizeChanged
    /// and gets it one dispatcher round later. Wide enough (300 and up) it outgrows the viewport,
    /// narrower it fits.</summary>
    private sealed class WidthFedBlock : FrameworkElement
    {
        private double _fedWidth = 400;

        public WidthFedBlock() =>
            SizeChanged += (_, e) =>
            {
                var width = e.NewSize.Width;
                Dispatcher.BeginInvoke(DispatcherPriority.DataBind, () =>
                {
                    if (_fedWidth == width)
                        return;
                    _fedWidth = width;
                    InvalidateMeasure();
                });
            };

        protected override Size MeasureOverride(Size availableSize) =>
            new(0, _fedWidth >= 300 ? ViewportHeight + 20 : ViewportHeight - 20);
    }
}
