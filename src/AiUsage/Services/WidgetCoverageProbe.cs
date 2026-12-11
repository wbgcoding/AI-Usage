using System.Runtime.InteropServices;

namespace AiUsage.Services;

/// <summary>Asks Windows whether other windows hide the widget: walks the windows above it in the z-order and
/// hands their rectangles to <see cref="WidgetCoverage"/>. Reads window handles and rectangles only, never a
/// pixel, and costs a few dozen cheap calls, so it can run every few seconds. When unsure (a window that
/// may be see-through) it answers "not covered": reading a bit too often is the safe mistake.</summary>
internal static class WidgetCoverageProbe
{
    private const uint GwHwndPrev = 3;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int DwmwaCloaked = 14;
    private const uint LwaAlpha = 2;
    private const byte MinOpaqueAlpha = 200;
    private const int MaxWindowsWalked = 600;

    /// <summary>How many pixels of the widget's edge may peek out before it counts as visible.</summary>
    private const int EdgeTolerance = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out Win32.NativeRect value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

    /// <summary>True when the widget is not on screen at all (hidden, minimized, on another virtual desktop) or
    /// the windows above it cover all of it.</summary>
    public static bool IsHidden(IntPtr widget)
    {
        if (!Win32.IsWindowVisible(widget) || Win32.IsIconic(widget) || IsCloaked(widget))
            return true;
        if (!TryBounds(widget, out var rect))
            return false;

        var target = new ScreenBox(rect.Left, rect.Top, rect.Right, rect.Bottom).Deflate(EdgeTolerance);
        if (target.IsEmpty)
            return false;

        var ownProcess = (uint)Environment.ProcessId;
        var blockers = new List<ScreenBox>();
        var window = widget;
        for (var walked = 0; walked < MaxWindowsWalked; walked++)
        {
            window = Win32.GetWindow(window, GwHwndPrev);
            if (window == IntPtr.Zero)
                break;
            if (!TryBlockerBox(window, target, ownProcess, out var box))
                continue;
            blockers.Add(box);
        }

        return WidgetCoverage.IsCovered(target, blockers);
    }

    private static bool TryBlockerBox(IntPtr window, ScreenBox target, uint ownProcess, out ScreenBox box)
    {
        box = default;
        if (!Win32.IsWindowVisible(window) || Win32.IsIconic(window))
            return false;
        if (!TryBounds(window, out var rect))
            return false;
        box = new ScreenBox(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (!box.Intersects(target))
            return false;
        if (IsCloaked(window))
            return false;

        // The app's own windows (Settings, the stats window) mean it is in use.
        _ = Win32.GetWindowThreadProcessId(window, out var process);
        if (process == ownProcess)
            return false;

        var style = Win32.GetWindowLongPtr(window, Win32.GwlExStyle).ToInt64();
        if ((style & Win32.WsExTransparent) != 0)
            return false; // an overlay the mouse passes through
        if ((style & Win32.WsExLayered) != 0
            && !(Win32.GetLayeredWindowAttributes(window, out _, out var alpha, out var flags)
                 && flags == LwaAlpha && alpha >= MinOpaqueAlpha))
            return false; // may be see-through

        return true;
    }

    private static bool IsCloaked(IntPtr window) =>
        DwmGetWindowAttribute(window, DwmwaCloaked, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static bool TryBounds(IntPtr window, out Win32.NativeRect rect)
    {
        if (DwmGetWindowAttribute(window, DwmwaExtendedFrameBounds, out rect, Marshal.SizeOf<Win32.NativeRect>()) == 0)
            return true;
        return Win32.GetWindowRect(window, out rect);
    }
}
