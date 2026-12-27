using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RK84Lighting.Core.Automation;

/// <summary>
/// Manages Windows 11 EcoQoS (Efficiency Mode) and working-set trimming so the app enters
/// an ultra-low-power standby state when the RK84 is disconnected.
/// </summary>
public static class ProcessPowerHelper
{
    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    private const uint NORMAL_PRIORITY_CLASS = 0x00000020;
    private const uint IDLE_PRIORITY_CLASS = 0x00000040;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Enables or disables Windows 11 Efficiency Mode (EcoQoS) and optional idle priority class / working-set trim.
    /// </summary>
    public static void SetEcoStandby(bool enableEcoMode, bool trimWorkingSet = false, bool idlePriority = true)
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = enableEcoMode ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u
            };

            SetProcessInformation(
                proc.Handle,
                ProcessPowerThrottling,
                ref state,
                Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());

            SetPriorityClass(
                proc.Handle,
                (enableEcoMode && idlePriority) ? IDLE_PRIORITY_CLASS : NORMAL_PRIORITY_CLASS);

            if (trimWorkingSet)
            {
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                K32EmptyWorkingSet(proc.Handle);
            }
        }
        catch
        {
            // Safe no-op on OS builds without EcoQoS support
        }
    }
}
