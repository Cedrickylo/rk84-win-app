using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace RK84Lighting.Core.WindowsSync;

/// <summary>
/// Event-driven watcher for Windows 11 Dynamic Lighting registry changes, System Accent Color,
/// Light/Dark theme changes, and Lock/Unlock &amp; Sleep/Wake events.
/// Uses Win32 RegNotifyChangeKeyValue — zero polling and zero CPU usage when idle.
/// </summary>
public sealed class WindowsSyncWatcher : IDisposable
{
    private const uint KEY_NOTIFY = 0x0010;
    private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x00000004;
    private const uint REG_NOTIFY_CHANGE_NAME = 0x00000001;
    private static readonly IntPtr HKEY_CURRENT_USER = new(unchecked((int)0x80000001));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyEx(
        IntPtr hKey,
        string subKey,
        uint ulOptions,
        uint samDesired,
        out IntPtr hkResult);

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(
        IntPtr hKey,
        [MarshalAs(UnmanagedType.Bool)] bool bWatchSubtree,
        uint dwNotifyFilter,
        IntPtr hEvent,
        [MarshalAs(UnmanagedType.Bool)] bool fAsynchronous);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);

    private CancellationTokenSource? _cts;
    private readonly List<Task> _watchTasks = new();
    private bool _started;
    private bool _disposed;

    public event EventHandler<DynamicLightingSnapshot>? LightingOrAccentChanged;
    public event EventHandler<bool>? SessionLockedChanged;
    public event EventHandler<bool>? SystemSuspendedChanged;

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;
        _cts = new CancellationTokenSource();

        _watchTasks.Add(StartRegistryWatch(DynamicLightingMapper.LightingSubKey, _cts.Token));
        _watchTasks.Add(StartRegistryWatch(DynamicLightingMapper.DwmSubKey, _cts.Token));
        _watchTasks.Add(StartRegistryWatch(DynamicLightingMapper.PersonalizeSubKey, _cts.Token));

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private Task StartRegistryWatch(string subKey, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            if (RegOpenKeyEx(HKEY_CURRENT_USER, subKey, 0, KEY_NOTIFY, out var hKey) != 0)
                return;

            try
            {
                using var regEvent = new AutoResetEvent(false);
                var waitHandles = new[] { regEvent, ct.WaitHandle };

                while (!ct.IsCancellationRequested)
                {
                    var result = RegNotifyChangeKeyValue(
                        hKey,
                        bWatchSubtree: false,
                        REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_CHANGE_NAME,
                        regEvent.SafeWaitHandle.DangerousGetHandle(),
                        fAsynchronous: true);

                    if (result != 0)
                        break;

                    var signaled = WaitHandle.WaitAny(waitHandles);
                    if (signaled == 1 || ct.IsCancellationRequested)
                        break;

                    // Small coalesce window because Windows writes multiple values in a single UI change
                    if (ct.WaitHandle.WaitOne(120))
                        break;

                    try
                    {
                        var snapshot = DynamicLightingMapper.ReadCurrentSnapshot();
                        LightingOrAccentChanged?.Invoke(this, snapshot);
                    }
                    catch
                    {
                        // Never crash watcher loop
                    }
                }
            }
            finally
            {
                RegCloseKey(hKey);
            }
        }, ct);
    }

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
            SessionLockedChanged?.Invoke(this, true);
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
            SessionLockedChanged?.Invoke(this, false);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
            SystemSuspendedChanged?.Invoke(this, true);
        else if (e.Mode == PowerModes.Resume)
            SystemSuspendedChanged?.Invoke(this, false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_started)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }

        _cts?.Cancel();
        try
        {
            Task.WaitAll(_watchTasks.ToArray(), TimeSpan.FromSeconds(1));
        }
        catch
        {
            // Ignore cancellation timeouts on shutdown
        }
        _cts?.Dispose();
    }
}
