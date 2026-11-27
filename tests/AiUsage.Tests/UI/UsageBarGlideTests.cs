using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AiUsage.Models;
using AiUsage.Services;
using AiUsage.ViewModels;
using AiUsage.Views.Controls;
using Xunit;

namespace AiUsage.Tests;

/// <summary>A usage bar's fill glides to a new value over a short ease-out, and jumps when Windows
/// animations are off, in high contrast, and before the bar was first laid out.</summary>
[Collection(SharedStateTestsCollection.Name)]
[Trait("Layer", "UI")]
public class UsageBarGlideTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static UsageWindow Window(double usedPercent) =>
        new("Window_FiveHour", WindowKind.FiveHour, usedPercent, Now.AddHours(2), 300);

    private static (UsageBar Bar, UsageRowViewModel Row) LaidOutBar(bool motion)
    {
        var row = new UsageRowViewModel(Window(20), Now);
        var bar = new UsageBar { MotionAllowed = () => motion, DataContext = row };
        bar.Measure(new Size(300, 100));
        bar.Arrange(new Rect(0, 0, 300, bar.DesiredSize.Height));
        bar.UpdateLayout();
        return (bar, row);
    }

    private static ProgressBar ProgressBarOf(UsageBar bar) =>
        Descendants(bar).OfType<ProgressBar>().Single();

    [Fact]
    public void With_animations_off_the_fill_is_at_the_new_value_at_once()
    {
        var shown = StaTestRunner.Run(() =>
        {
            var (bar, row) = LaidOutBar(motion: false);
            row.Update(Window(70), Now, TileDensity.Full, null);
            return (bar.ShownPercent, ProgressBarOf(bar).Value, Running: bar.GlideClock is not null);
        });

        Assert.Equal((70.0, 70.0, false), shown);
    }

    [Fact]
    public void With_animations_on_the_fill_glides_and_reaches_the_new_value_after_the_duration()
    {
        var steps = StaTestRunner.Run(() =>
        {
            var (bar, row) = LaidOutBar(motion: true);
            var before = bar.ShownPercent;
            row.Update(Window(70), Now, TileDensity.Full, null);
            // The render loop starts the clock on its next frame; the test moves it by hand instead.
            var clock = bar.GlideClock!;
            clock.Controller!.SeekAlignedToLastTick(TimeSpan.Zero, TimeSeekOrigin.BeginTime);
            var atStart = bar.ShownPercent;
            clock.Controller.SeekAlignedToLastTick(TimeSpan.FromMilliseconds(150), TimeSeekOrigin.BeginTime);
            var halfway = bar.ShownPercent;
            clock.Controller.SeekAlignedToLastTick(UsageBar.GlideDuration, TimeSeekOrigin.BeginTime);
            var atEnd = bar.ShownPercent;
            var baseValue = (double)bar.GetAnimationBaseValue(UsageBar.ShownPercentProperty);
            return (before, atStart, halfway, atEnd, baseValue, ProgressBar: ProgressBarOf(bar).Value);
        });

        Assert.Equal(20.0, steps.before);
        Assert.Equal(20.0, steps.atStart, 3);
        // Quadratic ease-out: three quarters of the way at half the time.
        Assert.Equal(20.0 + 50.0 * 0.75, steps.halfway, 3);
        Assert.Equal(70.0, steps.atEnd, 3);
        Assert.Equal(70.0, steps.baseValue);
        Assert.Equal(70.0, steps.ProgressBar, 3);
    }

    [Fact]
    public void The_first_value_before_any_layout_is_set_at_once()
    {
        var shown = StaTestRunner.Run(() =>
        {
            var (bar, _) = LaidOutBar(motion: true);
            return (bar.ShownPercent, ProgressBarOf(bar).Value, Running: bar.GlideClock is not null);
        });

        Assert.Equal((20.0, 20.0, false), shown);
    }

    [Fact]
    public void The_percent_text_changes_at_once_while_the_fill_glides()
    {
        var text = StaTestRunner.Run(() =>
        {
            var (bar, row) = LaidOutBar(motion: true);
            row.Update(Window(70), Now, TileDensity.Full, null);
            return (Running: bar.GlideClock is not null, Texts: string.Join("|", Descendants(bar).OfType<TextBlock>().Select(block => block.Text)));
        });

        Assert.True(text.Running);
        Assert.Contains("70", text.Texts);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }
}
