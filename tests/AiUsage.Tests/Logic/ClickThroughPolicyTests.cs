using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class ClickThroughPolicyTests
{
    [Fact]
    public void Switching_click_through_off_leaves_the_window_level_and_makes_it_opaque()
    {
        var resolved = ClickThroughPolicy.Resolve(clickThrough: false, windowLayer: WindowLayers.Normal);

        Assert.Equal(WindowLayers.Normal, resolved.WindowLayer);
        Assert.Equal(100, resolved.OpacityPercent);
    }

    [Theory]
    [InlineData(WindowLayers.Normal)]
    [InlineData(WindowLayers.OnTop)]
    [InlineData(WindowLayers.Desktop)]
    public void Switching_click_through_on_forces_the_on_top_level_and_the_overlay_opacity(string layer)
    {
        var resolved = ClickThroughPolicy.Resolve(clickThrough: true, windowLayer: layer);

        Assert.True(resolved.ClickThrough);
        Assert.Equal(WindowLayers.OnTop, resolved.WindowLayer);
        Assert.Equal(ClickThroughPolicy.OverlayOpacityPercent, resolved.OpacityPercent);
    }

    [Fact]
    public void The_overlay_keeps_one_fixed_transparency_and_every_other_mode_is_fully_opaque()
    {
        Assert.Equal(85, ClickThroughPolicy.OverlayOpacityPercent);
        Assert.Equal(85, ClickThroughPolicy.OpacityFor(true));
        Assert.Equal(100, ClickThroughPolicy.OpacityFor(false));
    }

    [Fact]
    public void Switching_off_after_on_returns_to_the_given_level_fully_opaque()
    {
        var on = ClickThroughPolicy.Resolve(clickThrough: true, windowLayer: WindowLayers.Normal);
        var off = ClickThroughPolicy.Resolve(clickThrough: false, windowLayer: WindowLayers.Normal);

        Assert.Equal(WindowLayers.OnTop, on.WindowLayer);
        Assert.Equal(WindowLayers.Normal, off.WindowLayer);
        Assert.Equal(100, off.OpacityPercent);
    }
}
