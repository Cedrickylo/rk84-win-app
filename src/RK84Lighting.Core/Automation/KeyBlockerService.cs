using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RK84Lighting.Core.Automation;

public sealed record BlockableKeyOption(int VirtualKeyCode, string Label, string Description);

/// <summary>
/// Lightweight user-mode keyboard filter (WH_KEYBOARD_LL) that blocks selected regular key presses
/// (e.g. Home, End, PgUp, PgDn on the RK84 right column) while leaving hardware Fn+Key firmware combos untouched.
/// The hook is only installed while actively locked and immediately unhooked when unlocked.
/// </summary>
public sealed class KeyBlockerService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const uint LLKHF_INJECTED = 0x00000010;

    public const int VK_HOME = 0x24;
    public const int VK_END = 0x23;
    public const int VK_PRIOR = 0x21;  // Page Up
    public const int VK_NEXT = 0x22;   // Page Down
    public const int VK_DELETE = 0x2E;
    public const int VK_INSERT = 0x2D;
    public const int VK_SNAPSHOT = 0x2C; // Print Screen
    public const int VK_PAUSE = 0x13;
    public const int VK_LWIN = 0x5B;
    public const int VK_CAPITAL = 0x14;

    public static IReadOnlyList<BlockableKeyOption> SupportedKeys { get; } = new BlockableKeyOption[]
    {
        new(VK_HOME,     "Home",     "Right column (next to Backspace)"),
        new(VK_END,      "End",      "Right column (next to Backslash)"),
        new(VK_PRIOR,    "PgUp",     "Right column (next to Enter)"),
        new(VK_NEXT,     "PgDn",     "Right column (next to Up arrow)"),
        new(VK_DELETE,   "Del",      "Top-right corner"),
        new(VK_SNAPSHOT, "PrtSc",    "Top row"),
        new(VK_PAUSE,    "Pause",    "Top row"),
        new(VK_INSERT,   "Insert",   "Insert key"),
        new(VK_LWIN,     "Win",      "Left Windows key"),
        new(VK_CAPITAL,  "Caps",     "Caps Lock key"),
    };

    public static int[] DefaultBlockedVirtualKeys { get; } =
    {
        VK_HOME, VK_END, VK_PRIOR, VK_NEXT
    };

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private readonly LowLevelKeyboardProc _proc;
    private readonly object _lock = new();
    private HashSet<int> _blockedKeys = new(DefaultBlockedVirtualKeys);
    private IntPtr _hookId = IntPtr.Zero;
    private bool _disposed;

    public bool IsHookActive => _hookId != IntPtr.Zero;

    public KeyBlockerService()
    {
        // Keep delegate rooted for the lifetime of the service so GC never collects the native callback
        _proc = HookCallback;
    }

    public void SetBlockedKeys(IEnumerable<int> virtualKeyCodes)
    {
        lock (_lock)
        {
            _blockedKeys = new HashSet<int>(virtualKeyCodes);
        }
    }

    public void SetActive(bool active)
    {
        if (_disposed) return;

        if (active && _hookId == IntPtr.Zero)
        {
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            var hMod = curModule is not null ? GetModuleHandle(curModule.ModuleName) : IntPtr.Zero;
            _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, hMod, 0);
        }
        else if (!active && _hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = wParam.ToInt32();
            if (msg is WM_KEYDOWN or WM_KEYUP or WM_SYSKEYDOWN or WM_SYSKEYUP)
            {
                var data = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if ((data.flags & LLKHF_INJECTED) == 0)
                {
                    bool blocked;
                    lock (_lock)
                    {
                        blocked = _blockedKeys.Contains((int)data.vkCode);
                    }

                    if (blocked)
                        return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }
}
