using System.Runtime.InteropServices;
using Microsoft.Win32;
using RK84Lighting.Core.Storage;

namespace RK84Lighting.App.Services;

/// <summary>
/// Direct Windows 11 DWM &amp; User32 window helper for hardware-accelerated Mica / solid fallback,
/// genuine native DWM open/close transitions, and Windows 11 native WM_POINTER touch feedback control.
/// </summary>
public static class NativeWindowHelper
{
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;

    // Suppresses legacy tablet press-and-hold ring, tap feedback circles, barrel feedback, flicks, and forced touch UI
    public const int TabletDisableTouchFeedbackFlags =
        0x00000001 | // TABLET_DISABLE_PRESSANDHOLD
        0x00000008 | // TABLET_DISABLE_PENTAPFEEDBACK
        0x00000010 | // TABLET_DISABLE_PENBARRELFEEDBACK
        0x00000200 | // TABLET_DISABLE_TOUCHUIFORCEOFF
        0x00010000;  // TABLET_DISABLE_FLICKS

    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2;       // Windows 11 hardware Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3;  // Windows 11 hardware Acrylic
    private const int DWMSBT_TABBEDWINDOW = 4;     // Windows 11 hardware Mica Alt (Tabbed)
    private const int DWMWCP_ROUND = 2;

    private const uint SPI_GETCONTACTVISUALIZATION = 0x2018;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private const int SW_RESTORE = 9;

    [StructLayout(LayoutKind.Sequential)]
    public struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int LeftWidth;
        public int RightWidth;
        public int TopHeight;
        public int BottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    // FEEDBACK_TYPE enum values (user32.dll SetWindowFeedbackSetting)
    private static readonly uint[] TouchFeedbackTypes =
    {
        1,  // FEEDBACK_TOUCH_CONTACTVISUALIZATION
        2,  // FEEDBACK_PEN_BARRELVISUALIZATION
        3,  // FEEDBACK_PEN_TAP
        4,  // FEEDBACK_PEN_DOUBLETAP
        5,  // FEEDBACK_PEN_PRESSANDHOLD
        6,  // FEEDBACK_PEN_RIGHTTAP
        7,  // FEEDBACK_TOUCH_TAP
        8,  // FEEDBACK_TOUCH_DOUBLETAP
        9,  // FEEDBACK_TOUCH_PRESSANDHOLD
        10, // FEEDBACK_TOUCH_RIGHTTAP
        11  // FEEDBACK_GESTURE_PRESSANDTAP
    };

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, out uint pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowFeedbackSetting(
        IntPtr hwnd,
        uint feedback,
        uint dwFlags,
        uint size,
        ref int configuration);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowFeedbackSetting(
        IntPtr hwnd,
        uint feedback,
        uint dwFlags,
        uint size,
        IntPtr configuration);

    /// <summary>
    /// Reads live whether Windows itself has touch contact visualization enabled
    /// (Settings -> Accessibility -> Mouse pointer and touch -> Touch indicator).
    /// </summary>
    public static bool IsWindowsTouchIndicatorEnabled()
    {
        try
        {
            if (SystemParametersInfo(SPI_GETCONTACTVISUALIZATION, 0, out var contactVis, 0))
                return contactVis != 0;
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Cursors", writable: false);
            if (key?.GetValue("ContactVisualization") is int contactVal)
                return contactVal != 0;
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Syncs Win32 window touch/tap feedback circles with the user's Windows touch indicator setting.
    /// When disabled in Windows, explicitly turns off all OS touch/tap/press-and-hold indicators for this HWND;
    /// when enabled in Windows, resets to the OS default configuration.
    /// </summary>
    public static void ApplyTouchFeedbackSetting(IntPtr hwnd, bool enableFeedback)
    {
        if (hwnd == IntPtr.Zero) return;

        foreach (var fb in TouchFeedbackTypes)
        {
            try
            {
                if (enableFeedback)
                {
                    SetWindowFeedbackSetting(hwnd, fb, 0, 0, IntPtr.Zero);
                }
                else
                {
                    var off = 0;
                    SetWindowFeedbackSetting(hwnd, fb, 0, sizeof(int), ref off);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Configures native Windows 11 rounded corners, dark/light immersive titlebar,
    /// DWM open/close transitions, and the requested hardware backdrop (Mica, Mica Alt, Acrylic, or None).
    /// </summary>
    public static void ApplyNativeBackdropAndTransitions(IntPtr hwnd, bool isDark, AppBackdropPreference backdrop)
    {
        if (hwnd == IntPtr.Zero) return;

        ApplyNativeThemeAndCorners(hwnd, isDark);
        SetSystemBackdropType(hwnd, backdrop);
    }

    /// <summary>
    /// Updates native Windows 11 rounded corners, DWM transitions, and dark/light immersive titlebar
    /// without altering the currently attached DWM system backdrop.
    /// </summary>
    public static void ApplyNativeThemeAndCorners(IntPtr hwnd, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;

        var disableTransitions = 0;
        DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));

        var corners = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));

        var dark = isDark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
    }

    /// <summary>
    /// Attaches or detaches Windows 11 DWM system backdrop (Mica, Mica Alt, Acrylic, or None).
    /// </summary>
    public static void SetSystemBackdropType(IntPtr hwnd, AppBackdropPreference backdrop)
    {
        if (hwnd == IntPtr.Zero) return;

        var dwmBackdrop = backdrop switch
        {
            AppBackdropPreference.Mica    => DWMSBT_MAINWINDOW,
            AppBackdropPreference.MicaAlt => DWMSBT_TABBEDWINDOW,
            AppBackdropPreference.Acrylic => DWMSBT_TRANSIENTWINDOW,
            _                             => DWMSBT_NONE
        };
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref dwmBackdrop, sizeof(int));
    }

    /// <summary>
    /// Extends the DWM glass frame across the entire client area so native Windows 11 backdrops
    /// (Mica / Mica Alt / Acrylic) render cleanly behind transparent WPF content, including non-resizable dialogs.
    /// </summary>
    public static void ExtendGlassFrameIntoClientArea(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        var margins = new MARGINS
        {
            LeftWidth = -1,
            RightWidth = -1,
            TopHeight = -1,
            BottomHeight = -1
        };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    /// <summary>
    /// Returns the active monitor's working area (excluding taskbar) in physical screen pixels.
    /// </summary>
    public static bool TryGetMonitorWorkAreaPixels(IntPtr hwnd, out NativeRect workArea)
    {
        workArea = default;
        if (hwnd == IntPtr.Zero) return false;

        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero) return false;

        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(monitor, ref info))
            return false;

        workArea = info.rcWork;
        return true;
    }

    public static void NativeRestore(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
            ShowWindow(hwnd, SW_RESTORE);
    }

    public static void BringToForeground(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
            SetForegroundWindow(hwnd);
    }
}
