using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class ClickThroughPolicyTests
{
    [Fact]
    public void The_overlay_keeps_one_fixed_transparency_and_every_other_level_is_fully_opaque()
    {
        Assert.Equal(85, ClickThroughPolicy.OverlayOpacityPercent);
        Assert.Equal(85, ClickThroughPolicy.OpacityFor(WindowLayers.Overlay));
        Assert.Equal(100, ClickThroughPolicy.OpacityFor(WindowLayers.Normal));
        Assert.Equal(100, ClickThroughPolicy.OpacityFor(WindowLayers.OnTop));
    }
}
