using AiUsage.Models;

namespace AiUsage.Services;

/// <summary>What the overlay window level implies for the window's transparency. The widget is fully
/// opaque, except in the overlay: there it keeps a fixed transparency, because the point of an overlay
/// is to see what sits behind it. Pure.</summary>
public static class ClickThroughPolicy
{
    /// <summary>The fixed transparency of the overlay.</summary>
    public const int OverlayOpacityPercent = 85;

    /// <summary>The window opacity for a window level: <see cref="OverlayOpacityPercent"/> in the overlay,
    /// fully opaque otherwise.</summary>
    public static int OpacityFor(string windowLayer) =>
        windowLayer == WindowLayers.Overlay ? OverlayOpacityPercent : 100;
}
