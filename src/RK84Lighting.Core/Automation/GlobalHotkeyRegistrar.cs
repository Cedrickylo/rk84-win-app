using System.Runtime.InteropServices;

namespace RK84Lighting.Core.Automation;

public enum HotkeyAction
{
    ToggleLighting = 9001,
    BrightnessUp = 9002,
    BrightnessDown = 9003,
    CycleProfile = 9004,
    ToggleKeyBlocker = 9005
}

/// <summary>
/// Registers native Win32 global hotkeys (Ctrl+Alt+F12, PageUp, PageDown, F11) on an HWND without hooks.
/// </summary>
public sealed class GlobalHotkeyRegistrar : IDisposable
{
    public const int WM_HOTKEY = 0x0312;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;

    private const uint VK_F10 = 0x79;
    private const uint VK_F11 = 0x7A;
    private const uint VK_F12 = 0x7B;
    private const uint VK_PRIOR = 0x21; // Page Up
    private const uint VK_NEXT = 0x22;  // Page Down

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private IntPtr _hwnd;
    private bool _lightingHotkeysRegistered;
    private bool _keyBlockerHotkeyRegistered;

    public void Attach(IntPtr hwnd) => _hwnd = hwnd;

    public bool SetEnabled(bool enable)
    {
        if (_hwnd == IntPtr.Zero) return false;

        if (!enable)
        {
            UnregisterLightingHotkeys();
            return true;
        }

        if (_lightingHotkeysRegistered) return true;

        var mods = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        var ok1 = RegisterHotKey(_hwnd, (int)HotkeyAction.ToggleLighting, mods, VK_F12);
        var ok2 = RegisterHotKey(_hwnd, (int)HotkeyAction.BrightnessUp, mods, VK_PRIOR);
        var ok3 = RegisterHotKey(_hwnd, (int)HotkeyAction.BrightnessDown, mods, VK_NEXT);
        var ok4 = RegisterHotKey(_hwnd, (int)HotkeyAction.CycleProfile, mods, VK_F11);

        _lightingHotkeysRegistered = ok1 || ok2 || ok3 || ok4;
        return _lightingHotkeysRegistered;
    }

    public bool SetKeyBlockerHotkeyEnabled(bool enable)
    {
        if (_hwnd == IntPtr.Zero) return false;

        if (!enable)
        {
            if (_keyBlockerHotkeyRegistered)
            {
                UnregisterHotKey(_hwnd, (int)HotkeyAction.ToggleKeyBlocker);
                _keyBlockerHotkeyRegistered = false;
            }
            return true;
        }

        if (_keyBlockerHotkeyRegistered) return true;

        var mods = MOD_CONTROL | MOD_ALT | MOD_NOREPEAT;
        _keyBlockerHotkeyRegistered = RegisterHotKey(_hwnd, (int)HotkeyAction.ToggleKeyBlocker, mods, VK_F10);
        return _keyBlockerHotkeyRegistered;
    }

    private void UnregisterLightingHotkeys()
    {
        if (!_lightingHotkeysRegistered || _hwnd == IntPtr.Zero) return;
        UnregisterHotKey(_hwnd, (int)HotkeyAction.ToggleLighting);
        UnregisterHotKey(_hwnd, (int)HotkeyAction.BrightnessUp);
        UnregisterHotKey(_hwnd, (int)HotkeyAction.BrightnessDown);
        UnregisterHotKey(_hwnd, (int)HotkeyAction.CycleProfile);
        _lightingHotkeysRegistered = false;
    }

    public void UnregisterAll()
    {
        UnregisterLightingHotkeys();
        SetKeyBlockerHotkeyEnabled(false);
    }

    public void Dispose() => UnregisterAll();
}
