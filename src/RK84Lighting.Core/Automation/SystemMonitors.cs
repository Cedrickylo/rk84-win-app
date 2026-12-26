using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RK84Lighting.Core.Automation;

public static class LockKeyMonitor
{
    private const int VK_CAPITAL = 0x14;
    private const int VK_SCROLL = 0x91;

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int nVirtKey);

    public static bool IsCapsLockOn() => (GetKeyState(VK_CAPITAL) & 0x0001) != 0;
    public static bool IsScrollLockOn() => (GetKeyState(VK_SCROLL) & 0x0001) != 0;
}

public static class IdleTimeMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static TimeSpan GetSystemIdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;

        var currentTicks = unchecked((uint)Environment.TickCount);
        var elapsedMs = unchecked(currentTicks - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }
}

public static class ForegroundAppMonitor
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    public static string? GetActiveProcessName()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return null;

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return null;

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}

public static class NightScheduleEvaluator
{
    /// <summary>
    /// Evaluates whether the given local time falls within [startHour, endHour).
    /// Supports both overnight windows (e.g. 22 -> 7) and same-day windows (e.g. 9 -> 17).
    /// </summary>
    public static bool IsWithinSchedule(TimeSpan localTime, int startHour, int endHour)
    {
        var start = Math.Clamp(startHour, 0, 23);
        var end = Math.Clamp(endHour, 0, 23);
        if (start == end) return false;

        var hour = localTime.Hours;
        if (start < end)
            return hour >= start && hour < end;

        // Overnight span (e.g. 22..23 or 0..6)
        return hour >= start || hour < end;
    }
}
