using System.Runtime.InteropServices;

namespace AiUsage.Services;

/// <summary>Marks the calling thread as background work for the Windows scheduler (efficiency mode,
/// "EcoQoS"): it then runs on the efficient cores at a low clock instead of competing with the
/// foreground. Used by the statistics index threads, which read every session log once and would
/// otherwise burn CPU time right after start.</summary>
internal static class EcoQos
{
    private const int ThreadPowerThrottling = 3;
    private const uint CurrentVersion = 1;
    private const uint ExecutionSpeed = 1;
    private static int _failureLogged;

    /// <summary>The managed mirror of THREAD_POWER_THROTTLING_STATE.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ThreadPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    /// <summary>Size of the state the system call receives; Windows rejects any other length.</summary>
    internal static int StateSize => Marshal.SizeOf<ThreadPowerThrottlingState>();

    /// <summary>Puts the calling thread into efficiency mode. A refusal (older Windows, policy) is
    /// ignored and logged once.</summary>
    internal static void EnterForCurrentThread()
    {
        try
        {
            var state = new ThreadPowerThrottlingState
            {
                Version = CurrentVersion,
                ControlMask = ExecutionSpeed,
                StateMask = ExecutionSpeed,
            };
            if (SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, ref state, (uint)StateSize))
                return;

            LogFailureOnce($"Win32 error {Marshal.GetLastWin32Error()}");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            LogFailureOnce(ex.GetType().Name);
        }
    }

    private static void LogFailureOnce(string reason)
    {
        if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
            LogService.Shared.LogInfo($"Efficiency mode for the index threads not available ({reason}).");
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadInformation(IntPtr thread, int informationClass, ref ThreadPowerThrottlingState information, uint informationSize);
}
