using System.Runtime.InteropServices;

namespace AiUsage.Services;

/// <summary>
/// Native window styling this app makes outside WPF's own reach and outside <see
/// cref="WindowOpacity"/>'s own layered alpha: WS_EX_TRANSPARENT makes a window ignore the mouse
/// entirely (the click-through overlay mode), which needs WS_EX_LAYERED alongside it to take
/// effect; DWMWA_WINDOW_CORNER_PREFERENCE rounds the corners of an opaque window, which has no painted
/// rounded card to do it. Pure Win32, never a
/// pixel touched - x64/ARM64 only, so the *Ptr entry points are safe to call directly rather than
/// branching on pointer size.
/// </summary>
internal static class NativeWindowStyle
{
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcRound = 2;

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    /// <summary>The extended style of a window with click-through <paramref name="clickThrough"/> at
    /// <paramref name="percent"/> opacity: the transparent bit follows the flag and the layered bit
    /// follows <see cref="WindowOpacity.RequiredExStyle"/> (click-through needs a layered window), so
    /// both change in one write. Pure.</summary>
    public static long ClickThroughExStyle(long currentExStyle, bool clickThrough, int percent)
    {
        var withFlag = clickThrough ? currentExStyle | Win32.WsExTransparent : currentExStyle & ~Win32.WsExTransparent;
        return WindowOpacity.RequiredExStyle(withFlag, percent);
    }

    /// <summary>Switches click-through on or off with one style write, then sets the alpha of the
    /// current opacity right away; a style change is followed by one redraw. The caller sets
    /// <see cref="WindowOpacity.CurrentPercent"/> first, so the layered bit and the alpha belong to
    /// the final opacity from the start.</summary>
    public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
    {
        var current = Win32.GetWindowLongPtr(hwnd, Win32.GwlExStyle).ToInt64();
        var updated = ClickThroughExStyle(current, clickThrough, WindowOpacity.CurrentPercent);
        if (updated != current)
            Win32.SetWindowLongPtr(hwnd, Win32.GwlExStyle, new IntPtr(updated));

        WindowOpacity.Apply(hwnd, WindowOpacity.CurrentPercent);
        if (updated != current)
            WindowOpacity.Redraw(hwnd);
    }


    /// <summary>The extended style of a window with its taskbar button <paramref name="showButton"/>: the
    /// app-window bit puts the button there, the tool-window bit keeps the window off the taskbar (and
    /// Alt+Tab); the two never stand together. Pure.</summary>
    public static long TaskbarButtonExStyle(long currentExStyle, bool showButton) => showButton
        ? (currentExStyle | Win32.WsExAppWindow) & ~Win32.WsExToolWindow
        : (currentExStyle | Win32.WsExToolWindow) & ~Win32.WsExAppWindow;

    /// <summary>Shows or hides the taskbar button of the window with one style write, on the same native
    /// window (a changed <see cref="Window.ShowInTaskbar"/> makes WPF build a new one, which would lose the
    /// hook, the hotkey and the backdrop). The taskbar only notices the new style when the window is shown
    /// again, so a window that is on screen is hidden and shown without taking the focus. Returns whether
    /// the style changed.</summary>
    public static bool SetTaskbarButton(IntPtr hwnd, bool showButton, bool onScreen)
    {
        var current = Win32.GetWindowLongPtr(hwnd, Win32.GwlExStyle).ToInt64();
        var updated = TaskbarButtonExStyle(current, showButton);
        if (updated == current)
            return false;

        if (onScreen)
            HideNative(hwnd);
        Win32.SetWindowLongPtr(hwnd, Win32.GwlExStyle, new IntPtr(updated));
        if (onScreen)
            ShowNativeNoActivate(hwnd);
        return true;
    }

    private const int SwHide = 0;

    /// <summary>Hides the native window without touching what WPF knows about it, so the shown or
    /// hidden state the person chose, the tray and the saved placement stay as they were.</summary>
    public static void HideNative(IntPtr hwnd) => Win32.ShowWindow(hwnd, SwHide);

    /// <summary>Shows the native window again without taking the focus from whatever is in front.</summary>
    public static void ShowNativeNoActivate(IntPtr hwnd) => Win32.ShowWindow(hwnd, Win32.SwShowNoActivate);

    /// <summary>Asks the window manager to round the window's corners.</summary>
    public static void TrySetRoundedCorners(IntPtr hwnd)
    {
        var preference = DwmwcRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    /// <summary>Sets one integer window attribute through the window manager and returns its HRESULT
    /// (0 on success). Never throws for a failing HRESULT.</summary>
    internal static int SetDwmAttribute(IntPtr hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int));

    private const int DwmwaCloak = 13;

    /// <summary>Keeps a window off the screen while it stays shown for everything else (layout,
    /// rendering, focus), or puts it back. A window cloaked from its creation until its first frame
    /// is drawn appears complete instead of as an empty frame. Returns the HRESULT.</summary>
    internal static int SetCloaked(IntPtr hwnd, bool cloaked) => SetDwmAttribute(hwnd, DwmwaCloak, cloaked ? 1 : 0);

    /// <summary>Extends the window frame over the whole client area (the sheet of glass a system
    /// backdrop is drawn on), or takes the extension away again. Returns the HRESULT.</summary>
    internal static int ExtendFrameIntoClientArea(IntPtr hwnd, bool intoWholeWindow)
    {
        var edge = intoWholeWindow ? -1 : 0;
        var margins = new Margins { Left = edge, Right = edge, Top = edge, Bottom = edge };
        return DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmIsCompositionEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);

    /// <summary>System rounding requires desktop composition, hardware rendering and a round corner preference.</summary>
    public static bool SystemRoundsCorners(bool compositionEnabled, int renderTier, bool preferenceIsRound, bool hardwareAdapter = true) =>
        compositionEnabled && renderTier > 0 && preferenceIsRound && hardwareAdapter;

    /// <summary>Whether a display adapter name is one of the software or virtual-machine adapters that
    /// have no hardware acceleration. WPF still reports a render tier above zero on those (it draws
    /// through the software rasterizer), but the window manager does not round without a GPU.</summary>
    public static bool IsSoftwareAdapterName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && (name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, uint index, ref DisplayDevice displayDevice, uint flags);

    private const int DisplayDeviceAttachedToDesktop = 0x1;

    private static bool HasHardwareAdapter()
    {
        var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>(), DeviceName = "", DeviceString = "", DeviceId = "", DeviceKey = "" };
        for (uint index = 0; index < 16 && EnumDisplayDevices(null, index, ref device, 0); index++)
        {
            if ((device.StateFlags & DisplayDeviceAttachedToDesktop) != 0 && IsSoftwareAdapterName(device.DeviceString))
                return false;
        }

        return true;
    }

    /// <summary>The seam <see cref="WindowChromeNative"/> asks: does Windows round this window? Tests
    /// replace it to drive both outcomes; the default reads the real system state.</summary>
    internal static Func<IntPtr, bool> SystemRoundingProbe { get; set; } = ProbeSystemRounding;

    private static bool ProbeSystemRounding(IntPtr hwnd)
    {
        var compositionEnabled = DwmIsCompositionEnabled(out var enabled) == 0 && enabled;
        var preference = 0;
        var preferenceIsRound = DwmGetWindowAttribute(hwnd, DwmwaWindowCornerPreference, out preference, sizeof(int)) == 0
            && preference == DwmwcRound;
        var renderTier = System.Windows.Media.RenderCapability.Tier >> 16;
        return SystemRoundsCorners(compositionEnabled, renderTier, preferenceIsRound, HasHardwareAdapter());
    }

    /// <summary>The corner radius in device pixels for a chrome radius in DIPs at the window's DPI
    /// scale - the one conversion the window region and the painted chrome share, so the clip and the
    /// rounded border line up to the pixel.</summary>
    public static int RegionRadiusPixels(double radiusDips, double dpiScale) =>
        Math.Max(0, (int)(radiusDips * Math.Max(dpiScale, 0.01) + 0.5));

    /// <summary>Clips the window itself to a rounded rectangle of <paramref name="radiusPixels"/>.
    /// Only the fallback for a machine where Windows does not round the window. Its square corners
    /// would otherwise show around the rounded chrome. Where
    /// the system rounds, a region would switch that rounding and the window shadow off. The system
    /// owns the region handle once it is set.</summary>
    public static void ApplyRoundedRegion(IntPtr hwnd, int radiusPixels)
    {
        if (radiusPixels <= 0 || !Win32.GetWindowRect(hwnd, out var rect))
            return;

        var width = rect.Right - rect.Left;
        var height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
            return;

        // CreateRoundRectRgn leaves out the right and bottom edge, hence the extra pixel.
        var region = CreateRoundRectRgn(0, 0, width + 1, height + 1, radiusPixels * 2, radiusPixels * 2);
        if (region != IntPtr.Zero && SetWindowRgn(hwnd, region, true) == 0)
            DeleteObject(region);
    }

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
