using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Runtime.InteropServices;

namespace RK84Lighting.App.Services;

/// <summary>
/// 100% pure Win32 tray host + native Windows 11 Dark/Light popup menu (TrackPopupMenuEx + uxtheme #135/#136),
/// live connected/disconnected icon switching, WM_HOTKEY host, USB HID device arrival/removal watcher,
/// and Win32 message loop (ZERO WPF / DirectX / GPU assemblies loaded!).
/// </summary>
public sealed class NativeTrayService : IDisposable
{
    private const int WM_NULL = 0x0000;
    private const int WM_DESTROY = 0x0002;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_DEVICECHANGE = 0x0219;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 42;
    private const int WM_APP = 0x8000;
    private const int WM_APP_INVOKE = WM_APP + 1;
    private const int NIN_SELECT = WM_USER + 0;
    private const int NIN_KEYSELECT = WM_USER + 1;
    private const int NIN_BALLOONUSERCLICK = WM_USER + 5;

    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
    private const int DBT_DEVNODES_CHANGED = 0x0007;
    private const int DBT_DEVTYP_DEVICEINTERFACE = 0x00000005;
    private const uint DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;

    private static readonly Guid GuidDevinterfaceHid = new("4D1E55B2-F16F-11CF-88CB-001111000030");

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;
    private const uint NIF_SHOWTIP = 0x00000080;

    private const uint NIIF_USER = 0x00000004;
    private const uint NIIF_LARGE_ICON = 0x00000020;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIM_SETVERSION = 0x00000004;
    private const uint NOTIFYICON_VERSION_4 = 4;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_GRAYED = 0x00000001;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_UNCHECKED = 0x00000000;
    private const uint MF_POPUP = 0x00000010;
    private const uint MF_BYCOMMAND = 0x00000000;

    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_VERNEGANIMATION = 0x2000;

    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;

    private const int CMD_STATUS = 1000;
    private const int CMD_OPEN = 1001;
    private const int CMD_TOGGLE_LIGHT = 1002;
    private const int CMD_TOGGLE_SYNC = 1003;
    private const int CMD_TOGGLE_KEYBLOCK = 1004;
    private const int CMD_OPEN_UPDATE = 1005;
    private const int CMD_BRIGHT_BASE = 1100; // 1100..1105
    private const int CMD_EXIT = 1099;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEV_BROADCAST_DEVICEINTERFACE
    {
        public int dbcc_size;
        public int dbcc_devicetype;
        public int dbcc_reserved;
        public Guid dbcc_classguid;
        public short dbcc_name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TPMPARAMS
    {
        public uint cbSize;
        public RECT rcExclude;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
    private static extern int SetPreferredAppMode(int preferredAppMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true)]
    private static extern void FlushMenuThemes();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER identifier, out RECT iconLocation);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] presbits,
        uint dwResSize,
        bool fIcon,
        uint dwVer,
        int cxDesired,
        int cyDesired,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterDeviceNotification(IntPtr hRecipient, ref DEV_BROADCAST_DEVICEINTERFACE notificationFilter, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterDeviceNotification(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CheckMenuRadioItem(IntPtr hMenu, uint first, uint last, uint check, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, ref TPMPARAMS lptpm);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private readonly string _className;
    private readonly IntPtr _hInstance;
    private readonly WndProcDelegate _wndProcDelegate;
    private readonly uint _taskbarCreatedMsg;
    private readonly ConcurrentQueue<Action> _invokeQueue = new();
    private IntPtr _hwnd;
    private IntPtr _devNotifyHandle;
    private IntPtr _hIconConnected;
    private IntPtr _hIconDisconnected;
    private bool _isConnected;
    private bool _added;
    private bool _disposed;
    private string _tooltip = "RK84 Lighting";
    private int _preferredAppMode = 1; // 1 = AllowDark

    public IntPtr HostHandle => _hwnd;

    public Func<(bool IsConnected, string ModelName, bool LightingEnabled, bool WindowsSyncEnabled, int Brightness, bool KeyBlockerFeatureEnabled, bool KeyBlockerLocked, string? AvailableUpdateVersion)>? StateProvider { get; set; }

    public event Action? OpenRequested;
    public event Action? OpenUpdateRequested;
    public event Action? ToggleLightingRequested;
    public event Action? ToggleWindowsSyncRequested;
    public event Action? ToggleKeyBlockerRequested;
    public event Action<int>? BrightnessSelected;
    public event Action<int>? HotkeyPressed;
    public event Action? HidDeviceChanged;
    public event Action? ExitRequested;

    public NativeTrayService()
    {
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        _hInstance = GetModuleHandle(null);
        _className = $"RK84Lighting_TrayHost_{Environment.ProcessId}";
        _wndProcDelegate = WndProc;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = _hInstance,
            lpszClassName = _className
        };

        RegisterClassEx(ref wc);

        // Top-level hidden zero-size window (required for WM_DEVICECHANGE broadcasts and TaskbarCreated)
        _hwnd = CreateWindowEx(
            0,
            _className,
            "RK84Lighting_TrayHost",
            0,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            _hInstance,
            IntPtr.Zero);

        LoadIcons();
        RegisterHidDeviceNotifications();
        ApplyNativeMenuTheme("System");
        AddTrayIcon();
    }

    /// <summary>
    /// Marshals an action onto the pure Win32 message-loop thread with zero busy waiting.
    /// </summary>
    public void Post(Action action)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _invokeQueue.Enqueue(action);
        PostMessage(_hwnd, WM_APP_INVOKE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// Runs the native Win32 GetMessage loop (0% idle CPU kernel wait) until RequestQuit() is called.
    /// </summary>
    public void RunMessageLoop()
    {
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    public void RequestQuit()
    {
        Post(() => PostQuitMessage(0));
    }

    public void ApplyNativeMenuTheme(string preference)
    {
        _preferredAppMode = preference switch
        {
            "Dark" => 2,
            "Light" => 3,
            _ => 1
        };
        try
        {
            SetPreferredAppMode(_preferredAppMode);
            FlushMenuThemes();
        }
        catch { }
    }

    public void UpdateState(bool isConnected, string tooltip)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        var trimmed = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        var iconChanged = _isConnected != isConnected;
        var tipChanged = !string.Equals(_tooltip, trimmed, StringComparison.Ordinal);

        _isConnected = isConnected;
        _tooltip = trimmed;

        if (!_added || (!iconChanged && !tipChanged)) return;

        var data = CreateNotifyIconData();
        data.uFlags = NIF_TIP | NIF_SHOWTIP | (iconChanged ? NIF_ICON : 0u);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    /// <summary>
    /// Displays a native Windows 11 Notification Center toast via Shell_NotifyIcon (NIF_INFO)
    /// with zero WinRT or extra package overhead in the headless service process.
    /// </summary>
    public void ShowUpdateNotification(string version, string summary)
    {
        if (_disposed || _hwnd == IntPtr.Zero || !_added) return;

        var title = $"RK84 Lighting v{version} available";
        if (title.Length > 63) title = title[..63];

        var body = string.IsNullOrWhiteSpace(summary)
            ? "Click to view release notes and update automatically."
            : summary.Trim();
        if (body.Length > 255) body = body[..252] + "...";

        var data = CreateNotifyIconData();
        data.uFlags = NIF_INFO;
        data.szInfoTitle = title;
        data.szInfo = body;
        data.dwInfoFlags = NIIF_USER | NIIF_LARGE_ICON;
        data.hBalloonIcon = _hIconConnected;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void LoadIcons()
    {
        var cx = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        var cy = Math.Max(16, GetSystemMetrics(SM_CYSMICON));

        _hIconConnected = LoadIconFromBamlResource("assets/app.ico", cx, cy);
        if (_hIconConnected == IntPtr.Zero)
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                var smallIcons = new IntPtr[1];
                if (ExtractIconEx(exePath, 0, null, smallIcons, 1) > 0)
                    _hIconConnected = smallIcons[0];
            }
        }

        _hIconDisconnected = LoadIconFromBamlResource("assets/app_disconnected.ico", cx, cy);
        if (_hIconDisconnected == IntPtr.Zero)
            _hIconDisconnected = _hIconConnected;
    }

    /// <summary>
    /// Reads the ICO directly from the assembly's existing RK84Lighting.g.resources manifest
    /// without loading WPF or duplicating icon bytes in storage.
    /// </summary>
    private static IntPtr LoadIconFromBamlResource(string resourceKey, int desiredWidth, int desiredHeight)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var resStream = asm.GetManifestResourceStream("RK84Lighting.g.resources");
            if (resStream is null) return IntPtr.Zero;

            using var reader = new ResourceReader(resStream);
            byte[]? bytes = null;
            foreach (DictionaryEntry entry in reader)
            {
                if (entry.Key is string key && string.Equals(key, resourceKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (entry.Value is Stream s)
                    {
                        using var ms = new MemoryStream();
                        s.CopyTo(ms);
                        bytes = ms.ToArray();
                    }
                    break;
                }
            }

            if (bytes is null || bytes.Length < 22) return IntPtr.Zero;

            var count = BitConverter.ToUInt16(bytes, 4);
            var bestOffset = 0;
            var bestSize = 0;
            var bestScore = int.MaxValue;

            for (var i = 0; i < count; i++)
            {
                var entryPos = 6 + i * 16;
                if (entryPos + 16 > bytes.Length) break;

                int w = bytes[entryPos];
                if (w == 0) w = 256;
                var imgSize = BitConverter.ToInt32(bytes, entryPos + 8);
                var imgOffset = BitConverter.ToInt32(bytes, entryPos + 12);
                if (imgOffset <= 0 || imgOffset + imgSize > bytes.Length) continue;

                var score = w >= desiredWidth ? (w - desiredWidth) : (1000 + (desiredWidth - w));
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = imgOffset;
                    bestSize = imgSize;
                }
            }

            if (bestSize <= 0) return IntPtr.Zero;

            var frame = new byte[bestSize];
            Buffer.BlockCopy(bytes, bestOffset, frame, 0, bestSize);
            return CreateIconFromResourceEx(frame, (uint)frame.Length, true, 0x00030000, desiredWidth, desiredHeight, 0);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private void RegisterHidDeviceNotifications()
    {
        if (_hwnd == IntPtr.Zero) return;
        var filter = new DEV_BROADCAST_DEVICEINTERFACE
        {
            dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
            dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
            dbcc_classguid = GuidDevinterfaceHid
        };
        _devNotifyHandle = RegisterDeviceNotification(_hwnd, ref filter, DEVICE_NOTIFY_WINDOW_HANDLE);
    }

    private void AddTrayIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        var data = CreateNotifyIconData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        if (Shell_NotifyIcon(NIM_ADD, ref data))
        {
            _added = true;
            data.uTimeoutOrVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }
    }

    private NOTIFYICONDATA CreateNotifyIconData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _isConnected ? _hIconConnected : _hIconDisconnected,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_APP_INVOKE)
        {
            while (_invokeQueue.TryDequeue(out var action))
            {
                try { action(); } catch { }
            }
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            _added = false;
            AddTrayIcon();
            return IntPtr.Zero;
        }

        if (msg == WM_DEVICECHANGE)
        {
            var evt = wParam.ToInt32();
            if (evt is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE or DBT_DEVNODES_CHANGED)
                HidDeviceChanged?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WM_HOTKEY)
        {
            HotkeyPressed?.Invoke(wParam.ToInt32());
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            var eventId = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            switch (eventId)
            {
                case WM_LBUTTONUP:
                case WM_LBUTTONDBLCLK:
                case NIN_SELECT:
                case NIN_KEYSELECT:
                    OpenRequested?.Invoke();
                    return IntPtr.Zero;
                case NIN_BALLOONUSERCLICK:
                    OpenUpdateRequested?.Invoke();
                    return IntPtr.Zero;
                case WM_RBUTTONUP:
                case WM_CONTEXTMENU:
                    ShowNativeContextMenu();
                    return IntPtr.Zero;
            }
        }

        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowNativeContextMenu()
    {
        try
        {
            SetPreferredAppMode(_preferredAppMode);
            FlushMenuThemes();
        }
        catch { }

        var (isConnected, modelName, lightingOn, syncOn, brightness, keyBlockEnabled, keyBlockLocked, availableUpdateVersion) =
            StateProvider?.Invoke() ?? (false, "RK84", true, false, 5, true, false, null);

        var hMenu = CreatePopupMenu();
        var hBrightnessSub = CreatePopupMenu();
        if (hMenu == IntPtr.Zero || hBrightnessSub == IntPtr.Zero)
        {
            if (hBrightnessSub != IntPtr.Zero) DestroyMenu(hBrightnessSub);
            if (hMenu != IntPtr.Zero) DestroyMenu(hMenu);
            return;
        }

        try
        {
            var labels = new[] { "Off (0%)", "20%", "40%", "60%", "80%", "100%" };
            for (var i = 0; i <= 5; i++)
                AppendMenu(hBrightnessSub, MF_STRING, (nuint)(CMD_BRIGHT_BASE + i), labels[i]);

            var activeBright = lightingOn ? Math.Clamp(brightness, 0, 5) : 0;
            CheckMenuRadioItem(hBrightnessSub, CMD_BRIGHT_BASE, CMD_BRIGHT_BASE + 5, (uint)(CMD_BRIGHT_BASE + activeBright), MF_BYCOMMAND);

            var statusLabel = isConnected
                ? $"{modelName} · Connected"
                : "RK84 · Not connected (Standby)";
            AppendMenu(hMenu, MF_STRING | MF_GRAYED, CMD_STATUS, statusLabel);
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);

            AppendMenu(hMenu, MF_STRING, CMD_OPEN, "Open RK84 Lighting");
            SetMenuDefaultItem(hMenu, CMD_OPEN, 0);
            if (!string.IsNullOrWhiteSpace(availableUpdateVersion))
                AppendMenu(hMenu, MF_STRING, CMD_OPEN_UPDATE, $"Update available (v{availableUpdateVersion})…");
            AppendMenu(hMenu, MF_SEPARATOR, 0, null);

            var lightDisabledFlag = isConnected ? 0u : MF_GRAYED;
            AppendMenu(hMenu, MF_STRING | lightDisabledFlag | (isConnected && lightingOn ? MF_CHECKED : MF_UNCHECKED), CMD_TOGGLE_LIGHT, "Keyboard lighting");
            AppendMenu(hMenu, MF_STRING | lightDisabledFlag | (syncOn ? MF_CHECKED : MF_UNCHECKED), CMD_TOGGLE_SYNC, "Windows Sync");
            AppendMenu(hMenu, MF_POPUP | lightDisabledFlag, (nuint)hBrightnessSub.ToInt64(), "Brightness");

            if (keyBlockEnabled)
            {
                AppendMenu(hMenu, MF_SEPARATOR, 0, null);
                AppendMenu(hMenu, MF_STRING | (keyBlockLocked ? MF_CHECKED : MF_UNCHECKED), CMD_TOGGLE_KEYBLOCK, "Block selected keys\tCtrl+Alt+F10");
            }

            AppendMenu(hMenu, MF_SEPARATOR, 0, null);
            AppendMenu(hMenu, MF_STRING, CMD_EXIT, "Exit");

            var id = new NOTIFYICONIDENTIFIER
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
                hWnd = _hwnd,
                uID = 1
            };

            SetForegroundWindow(_hwnd);

            int cmd;
            const uint flags = TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_LEFTALIGN | TPM_BOTTOMALIGN | TPM_VERNEGANIMATION;
            if (Shell_NotifyIconGetRect(ref id, out var iconRect) == 0 && (iconRect.Right > iconRect.Left))
            {
                var tpm = new TPMPARAMS
                {
                    cbSize = (uint)Marshal.SizeOf<TPMPARAMS>(),
                    rcExclude = iconRect
                };
                cmd = TrackPopupMenuEx(hMenu, flags, iconRect.Left, iconRect.Top, _hwnd, ref tpm);
            }
            else
            {
                GetCursorPos(out var pt);
                cmd = TrackPopupMenuEx(hMenu, flags, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            }

            PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd == CMD_OPEN)
                OpenRequested?.Invoke();
            else if (cmd == CMD_OPEN_UPDATE)
                OpenUpdateRequested?.Invoke();
            else if (cmd == CMD_TOGGLE_LIGHT && isConnected)
                ToggleLightingRequested?.Invoke();
            else if (cmd == CMD_TOGGLE_SYNC && isConnected)
                ToggleWindowsSyncRequested?.Invoke();
            else if (cmd == CMD_TOGGLE_KEYBLOCK)
                ToggleKeyBlockerRequested?.Invoke();
            else if (cmd >= CMD_BRIGHT_BASE && cmd <= CMD_BRIGHT_BASE + 5 && isConnected)
                BrightnessSelected?.Invoke(cmd - CMD_BRIGHT_BASE);
            else if (cmd == CMD_EXIT)
                ExitRequested?.Invoke();
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_devNotifyHandle != IntPtr.Zero)
        {
            UnregisterDeviceNotification(_devNotifyHandle);
            _devNotifyHandle = IntPtr.Zero;
        }

        if (_added && _hwnd != IntPtr.Zero)
        {
            var data = CreateNotifyIconData();
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }

        if (_hIconDisconnected != IntPtr.Zero && _hIconDisconnected != _hIconConnected)
            DestroyIcon(_hIconDisconnected);
        if (_hIconConnected != IntPtr.Zero)
            DestroyIcon(_hIconConnected);

        _hIconConnected = IntPtr.Zero;
        _hIconDisconnected = IntPtr.Zero;

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        UnregisterClass(_className, _hInstance);
    }
}
