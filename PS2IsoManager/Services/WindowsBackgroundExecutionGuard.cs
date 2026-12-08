using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PS2IsoManager.Services;

/// <summary>
/// Prevents Windows 11 (22H2 / 24H2 / 25H2+) from applying automatic EcoQoS / Background Power
/// Throttling or Timer Resolution Coalescing to PS2IsoManager when its window loses focus or is
/// minimized while actively streaming PS2 games over UDPFS.
/// </summary>
internal sealed class WindowsBackgroundExecutionGuard : IDisposable
{
    private const int ProcessPowerThrottling = 4;
    private const int ThreadPowerThrottling = 3;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint ExecutionSpeedMask = 0x1;
    private const uint IgnoreTimerResolutionMask = 0x4;

    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PowerThrottlingState processInformation,
        uint processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadInformation(
        IntPtr hThread,
        int threadInformationClass,
        ref PowerThrottlingState threadInformation,
        uint threadInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uMilliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uMilliseconds);

    private readonly ProcessPriorityClass? _previousPriority;
    private readonly bool _timerPeriodSet;
    private bool _disposed;

    public bool ProcessPowerThrottlingOptOutActive { get; }
    public bool HighResolutionTimerActive => _timerPeriodSet;

    public WindowsBackgroundExecutionGuard()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // 1. Explicitly opt the process OUT of Windows 11 EcoQoS and background timer throttling
        ProcessPowerThrottlingOptOutActive = TrySetProcessPowerThrottling(optOut: true);

        // 2. Request 1 ms system timer resolution so Winsock Poll/Select wakes crisply in background
        try
        {
            _timerPeriodSet = timeBeginPeriod(1) == 0;
        }
        catch
        {
            _timerPeriodSet = false;
        }

        // 3. Elevate process priority while serving so foreground games/browsers cannot starve UDPFS
        try
        {
            using Process current = Process.GetCurrentProcess();
            ProcessPriorityClass prev = current.PriorityClass;
            if (prev is ProcessPriorityClass.Normal or ProcessPriorityClass.BelowNormal or ProcessPriorityClass.Idle)
            {
                _previousPriority = prev;
                try
                {
                    current.PriorityClass = ProcessPriorityClass.High;
                }
                catch
                {
                    current.PriorityClass = ProcessPriorityClass.AboveNormal;
                }
            }
        }
        catch
        {
            _previousPriority = null;
        }
    }

    /// <summary>
    /// Must be called on the dedicated UDPFS server thread to opt that thread out of EcoQoS
    /// and keep system execution active while streaming.
    /// </summary>
    public static bool ApplyToCurrentServerThread()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        bool threadOk = false;
        try
        {
            var state = new PowerThrottlingState
            {
                Version = PowerThrottlingCurrentVersion,
                ControlMask = ExecutionSpeedMask,
                StateMask = 0 // Explicitly disable EcoQoS throttling on this thread
            };
            threadOk = SetThreadInformation(
                GetCurrentThread(),
                ThreadPowerThrottling,
                ref state,
                (uint)Marshal.SizeOf<PowerThrottlingState>());
        }
        catch
        {
            threadOk = false;
        }

        try
        {
            SetThreadExecutionState(EsContinuous | EsSystemRequired);
        }
        catch
        {
        }

        return threadOk;
    }

    public static void ClearCurrentServerThread()
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            SetThreadExecutionState(EsContinuous);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (!OperatingSystem.IsWindows())
            return;

        if (_previousPriority.HasValue)
        {
            try
            {
                using Process current = Process.GetCurrentProcess();
                current.PriorityClass = _previousPriority.Value;
            }
            catch
            {
            }
        }

        if (_timerPeriodSet)
        {
            try { timeEndPeriod(1); } catch { }
        }

        if (ProcessPowerThrottlingOptOutActive)
            TrySetProcessPowerThrottling(optOut: false);
    }

    private static bool TrySetProcessPowerThrottling(bool optOut)
    {
        try
        {
            uint size = (uint)Marshal.SizeOf<PowerThrottlingState>();
            var state = new PowerThrottlingState
            {
                Version = PowerThrottlingCurrentVersion,
                // ControlMask = 0 returns control to the OS when stopping the server
                ControlMask = optOut ? (ExecutionSpeedMask | IgnoreTimerResolutionMask) : 0,
                StateMask = 0
            };

            if (SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, size))
                return true;

            if (optOut)
            {
                // Fallback for older Windows 10 builds that predate IgnoreTimerResolutionMask (0x4)
                state.ControlMask = ExecutionSpeedMask;
                state.StateMask = 0;
                return SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref state, size);
            }
        }
        catch
        {
        }

        return false;
    }
}
