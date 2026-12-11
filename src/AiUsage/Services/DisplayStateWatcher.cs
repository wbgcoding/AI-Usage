using System.Runtime.InteropServices;

namespace AiUsage.Services;

/// <summary>Follows whether the display is switched on (the power plan's screen-off timeout, the lid, a monitor
/// that sleeps). Windows reports it as a power setting notification to a window handle; the owner passes the
/// window messages to <see cref="TryHandle"/>.</summary>
internal sealed class DisplayStateWatcher : IDisposable
{
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtPowerSettingChange = 0x8013;
    private const int DeviceNotifyWindowHandle = 0;

    // GUID_CONSOLE_DISPLAY_STATE: 0 = off, 1 = on, 2 = dimmed.
    private static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    private IntPtr _registration;

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    /// <summary>Starts the notifications for the window with <paramref name="hwnd"/>. A refusal is harmless: the
    /// display then simply counts as on.</summary>
    public void Register(IntPtr hwnd)
    {
        if (_registration != IntPtr.Zero)
            return;

        var guid = ConsoleDisplayState;
        _registration = RegisterPowerSettingNotification(hwnd, ref guid, DeviceNotifyWindowHandle);
    }

    /// <summary>Whether a display state value means the screen shows something: only off (0) does not.</summary>
    internal static bool IsOn(byte state) => state != 0;

    /// <summary>Reads a window message; true with the new state when it is a display state change.</summary>
    public static bool TryHandle(int msg, IntPtr wParam, IntPtr lParam, out bool displayOn)
    {
        displayOn = true;
        if (msg != WmPowerBroadcast || wParam.ToInt64() != PbtPowerSettingChange || lParam == IntPtr.Zero)
            return false;

        var setting = Marshal.PtrToStructure<PowerBroadcastSetting>(lParam);
        if (setting.PowerSetting != ConsoleDisplayState || setting.DataLength < 1)
            return false;

        displayOn = IsOn(setting.Data);
        return true;
    }

    public void Dispose()
    {
        if (_registration == IntPtr.Zero)
            return;

        _ = UnregisterPowerSettingNotification(_registration);
        _registration = IntPtr.Zero;
    }
}
