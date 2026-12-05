using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Xml.Linq;
using Xunit;

namespace AiUsage.Tests;

/// <summary>
/// The automatic window height follows the tile list through the list's own SizeChanged. Inside a
/// ScrollViewer a stretched child is arranged at least as tall as the viewport, so a list that shrank
/// never reported it and the window kept its old height. The list therefore sits at the top.
/// </summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class MainWindowContentShrinkTests
{
    [Fact]
    public void The_scroll_content_of_the_main_window_is_top_aligned()
    {
        var xaml = XDocument.Parse(SourceScan.Read("src", "AiUsage", "Views", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var panel = xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "ScrollContentPanel");

        Assert.Equal("ScrollViewer", panel.Parent?.Name.LocalName);
        Assert.Equal("Top", (string?)panel.Attribute("VerticalAlignment"));
    }

    [Fact]
    public void A_top_aligned_list_reports_shrinking_and_a_stretched_one_does_not()
    {
        Sta(() =>
        {
            Assert.Equal(60, HeightAfterShrinking(VerticalAlignment.Top), 6);
            // The old layout: the list keeps the viewport's 200 px, so no SizeChanged ever says it shrank.
            Assert.Equal(200, HeightAfterShrinking(VerticalAlignment.Stretch), 6);
        });
    }

    private static double HeightAfterShrinking(VerticalAlignment alignment)
    {
        var block = new Rectangle { Height = 200 };
        var list = new StackPanel { VerticalAlignment = alignment };
        list.Children.Add(block);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

        Layout(scroll);
        block.Height = 60;
        Layout(scroll);

        return list.ActualHeight;
    }

    private static void Layout(UIElement element)
    {
        element.Measure(new Size(300, 200));
        element.Arrange(new Rect(0, 0, 300, 200));
        element.UpdateLayout();
    }

    private static void Sta(Action body)
    {
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try
            {
                body();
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
            throw new TimeoutException("Content shrink test did not finish");
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
