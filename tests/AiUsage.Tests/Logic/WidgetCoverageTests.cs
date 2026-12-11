using AiUsage.Services;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class WidgetCoverageTests
{
    private static readonly ScreenBox Widget = new(100, 100, 400, 500);

    [Fact]
    public void Nothing_in_front_leaves_the_widget_uncovered() =>
        Assert.False(WidgetCoverage.IsCovered(Widget, []));

    [Fact]
    public void One_window_over_everything_covers_it() =>
        Assert.True(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 0, 1920, 1080)]));

    [Fact]
    public void A_window_exactly_the_size_of_the_widget_covers_it() =>
        Assert.True(WidgetCoverage.IsCovered(Widget, [Widget]));

    [Fact]
    public void A_window_over_one_part_does_not_cover_it() =>
        Assert.False(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 0, 250, 1080)]));

    [Fact]
    public void Two_windows_that_together_span_it_cover_it() =>
        Assert.True(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 0, 250, 1080), new ScreenBox(250, 0, 1920, 1080)]));

    [Fact]
    public void Two_overlapping_windows_cover_it_too() =>
        Assert.True(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 0, 300, 1080), new ScreenBox(200, 0, 1920, 1080)]));

    [Fact]
    public void A_gap_between_two_windows_leaves_it_uncovered() =>
        Assert.False(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 0, 250, 1080), new ScreenBox(252, 0, 1920, 1080)]));

    [Fact]
    public void Four_windows_with_a_hole_in_the_middle_leave_it_uncovered()
    {
        ScreenBox[] frame =
        [
            new(100, 100, 400, 250), new(100, 350, 400, 500),
            new(100, 250, 200, 350), new(300, 250, 400, 350),
        ];

        Assert.False(WidgetCoverage.IsCovered(Widget, frame));
    }

    [Fact]
    public void Four_windows_that_close_the_hole_cover_it()
    {
        ScreenBox[] tiles =
        [
            new(100, 100, 400, 250), new(100, 350, 400, 500),
            new(100, 250, 200, 350), new(200, 250, 400, 350),
        ];

        Assert.True(WidgetCoverage.IsCovered(Widget, tiles));
    }

    [Fact]
    public void A_window_beside_the_widget_changes_nothing() =>
        Assert.False(WidgetCoverage.IsCovered(Widget, [new ScreenBox(400, 100, 900, 500)]));

    [Fact]
    public void A_window_that_only_touches_an_edge_does_not_count() =>
        Assert.False(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 500, 1920, 1080)]));

    [Fact]
    public void A_widget_without_area_is_never_covered()
    {
        Assert.False(WidgetCoverage.IsCovered(new ScreenBox(10, 10, 10, 50), [new ScreenBox(0, 0, 1920, 1080)]));
        Assert.False(WidgetCoverage.IsCovered(new ScreenBox(50, 50, 20, 20), [new ScreenBox(0, 0, 1920, 1080)]));
    }

    [Fact]
    public void Empty_blockers_are_ignored() =>
        Assert.False(WidgetCoverage.IsCovered(Widget, [new ScreenBox(0, 0, 0, 0), new ScreenBox(500, 500, 400, 400)]));

    [Fact]
    public void A_deflated_target_ignores_a_thin_uncovered_rim()
    {
        // The window stops two pixels short of every side: the rim is invisible chrome, not content.
        var window = new ScreenBox(102, 102, 398, 498);

        Assert.False(WidgetCoverage.IsCovered(Widget, [window]));
        Assert.True(WidgetCoverage.IsCovered(Widget.Deflate(2), [window]));
    }

    [Fact]
    public void Deflating_past_the_size_gives_an_empty_box() =>
        Assert.True(new ScreenBox(0, 0, 3, 3).Deflate(2).IsEmpty);

    [Fact]
    public void Intersects_needs_a_shared_area()
    {
        Assert.True(Widget.Intersects(new ScreenBox(399, 499, 600, 600)));
        Assert.False(Widget.Intersects(new ScreenBox(400, 100, 600, 500)));
        Assert.False(Widget.Intersects(new ScreenBox(0, 0, 0, 0)));
    }
}
