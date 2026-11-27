using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AiUsage.Views.Controls;
using Xunit;

namespace AiUsage.Tests;

[Trait("Layer", "UI")]
public class HalfWidthWrapPanelTests
{
    private static T OnSta<T>(Func<T> work)
    {
        T? result = default;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            using var wpf = WpfGate.Shared();
            try { result = work(); }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(10)), "did not finish");
        if (failure is not null)
            throw failure;
        return result!;
    }

    [Theory]
    [InlineData(150, 400, 196d)]
    [InlineData(196, 400, 196d)]
    [InlineData(197, 400, null)]
    [InlineData(150, double.PositiveInfinity, 150d)]
    public void A_column_is_half_the_row_while_the_widest_child_fits_it(double widest, double available, double? expected)
    {
        Assert.Equal(expected, HalfWidthWrapPanel.ColumnWidth([100, widest], available, 8));
    }

    // Lays the panel out at the given width and returns the cell each shown child got.
    private static List<(double X, double Y, double Width)> Layout(double width, double secondWidth, bool secondShown)
    {
        var panel = new HalfWidthWrapPanel();
        panel.Children.Add(new Border { Width = 100, Height = 20 });
        panel.Children.Add(new Border { Width = secondWidth, Height = 20, Visibility = secondShown ? Visibility.Visible : Visibility.Collapsed });
        panel.Measure(new Size(width, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
        return panel.Children.Cast<Border>()
            .Where(child => child.Visibility == Visibility.Visible)
            .Select(child => LayoutInformation.GetLayoutSlot(child))
            .Select(slot => (slot.X, slot.Y, slot.Width))
            .ToList();
    }

    [Fact]
    public void Two_children_that_fit_share_one_row_in_equal_halves()
    {
        var cells = OnSta(() => Layout(400, 150, secondShown: true));

        Assert.Equal([(0d, 0d, 196d), (204d, 0d, 196d)], cells);
    }

    [Fact]
    public void A_child_too_wide_for_its_half_puts_each_on_its_own_row()
    {
        var cells = OnSta(() => Layout(300, 200, secondShown: true));

        Assert.Equal([(0d, 0d, 300d), (0d, 24d, 300d)], cells);
    }

    [Fact]
    public void A_collapsed_child_leaves_the_other_alone_in_the_left_half()
    {
        var cells = OnSta(() => Layout(400, 150, secondShown: false));

        Assert.Equal([(0d, 0d, 196d)], cells);
    }
}
