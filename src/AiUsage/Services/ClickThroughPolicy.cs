using AiUsage.Models;

namespace AiUsage.Services;

/// <summary>The corrected (ClickThrough, WindowLayer, OpacityPercent) triple after switching
/// click-through on or off. ClickThrough itself is always echoed back unchanged - it is the input
/// that decides the other two, never something this policy itself would flip.</summary>
public readonly record struct ClickThroughResolution(bool ClickThrough, string WindowLayer, int OpacityPercent);

/// <summary>What switching click-through on or off implies for the window. The widget is fully
/// opaque, except in the click-through overlay: there it keeps a fixed transparency, because the point
/// of an overlay is to see what sits behind it. Pure.</summary>
public static class ClickThroughPolicy
{
    /// <summary>The fixed transparency of the click-through overlay.</summary>
    public const int OverlayOpacityPercent = 85;

    /// <summary>The window opacity for a mode: <see cref="OverlayOpacityPercent"/> while click-through is
    /// on, fully opaque otherwise.</summary>
    public static int OpacityFor(bool clickThrough) => clickThrough ? OverlayOpacityPercent : 100;

    /// <summary>Click-through implies the "on top" window level (an overlay hidden behind other windows is
    /// pointless) and the overlay opacity; off leaves the level as it is and the window opaque.</summary>
    public static ClickThroughResolution Resolve(bool clickThrough, string windowLayer) =>
        clickThrough
            ? new ClickThroughResolution(true, WindowLayers.OnTop, OverlayOpacityPercent)
            : new ClickThroughResolution(false, windowLayer, OpacityFor(false));
}
