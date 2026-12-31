using System.Diagnostics;
using System.Threading;
using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Engine;
using RK84Lighting.Core.Ipc;

namespace RK84Lighting.App.Services;

/// <summary>
/// Isolated headless background service process (--service).
/// Runs exclusively on pure Win32 + RK84Lighting.Core with ZERO WPF/DirectX/GPU load.
/// If the Settings UI process crashes, this process keeps running uninterrupted.
/// If this process encounters an unexpected crash, it logs and self-recovers cleanly.
/// </summary>
public static class ServiceProcessHost
{
    private const int MaxRecoveryRestarts = 3;

    public static int Run(string[] args)
    {
        var recoveryAttempt = ParseRecoveryAttempt(args);
        var startedAtUtc = DateTime.UtcNow;

        using var serviceMutex = new Mutex(true, IpcConstants.ServiceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
            return 0;

        NativeTrayService? tray = null;
        Rk84BackgroundEngine? engine = null;
        GlobalHotkeyRegistrar? hotkeys = null;
        IpcPipeServer? ipcServer = null;
        EventWaitHandle? readyEvent = null;
        var cleanExit = false;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                ProcessLauncher.LogCrash("Service", "UnhandledException", ex);

            try { engine?.FlushDiskSave(); } catch { }
            try { tray?.Dispose(); } catch { }

            if (!cleanExit)
                TryScheduleSelfRecovery(startedAtUtc, recoveryAttempt);
        };

        try
        {
            tray = new NativeTrayService();
            engine = new Rk84BackgroundEngine(tray.Post);
            hotkeys = new GlobalHotkeyRegistrar();
            ipcServer = new IpcPipeServer(IpcConstants.PipeName);

            tray.StateProvider = () => (
                engine.IsConnected,
                engine.ActiveModelName,
                engine.LightingEnabled,
                engine.EnableWindowsSync,
                engine.Brightness,
                engine.KeyBlockerFeatureEnabled,
                engine.IsKeyBlockerLocked,
                engine.AvailableUpdateVersion);

            tray.ApplyNativeMenuTheme(engine.ThemePreference);

            hotkeys.Attach(tray.HostHandle);
            if (engine.GlobalHotkeysEnabled)
                hotkeys.SetEnabled(true);
            if (engine.KeyBlockerFeatureEnabled)
                hotkeys.SetKeyBlockerHotkeyEnabled(true);

            engine.HotkeysEnabledChanged += enabled => tray.Post(() => hotkeys.SetEnabled(enabled));
            engine.KeyBlockerHotkeyChanged += enabled => tray.Post(() => hotkeys.SetKeyBlockerHotkeyEnabled(enabled));
            engine.ThemePreferenceChanged += pref => tray.Post(() => tray.ApplyNativeMenuTheme(pref));
            engine.TrayStateChanged += () => tray.Post(() => tray.UpdateState(engine.IsConnected, engine.TrayTooltip));
            engine.SnapshotUpdated += snap => ipcServer.SendSnapshot(snap);
            engine.UpdateAvailableNotificationRequested += release => tray.Post(() =>
                tray.ShowUpdateNotification(
                    release.Version,
                    "Click to view release notes and update automatically."));
            engine.ShutdownRequested += () =>
            {
                cleanExit = true;
                ProcessLauncher.SignalUiShutdown();
                tray.RequestQuit();
            };

            tray.HidDeviceChanged += () => engine.NotifyUsbDeviceChanged();
            tray.HotkeyPressed += id =>
            {
                if (Enum.IsDefined(typeof(HotkeyAction), id))
                    engine.HandleGlobalHotkey((HotkeyAction)id);
            };
            tray.OpenRequested += () => ProcessLauncher.OpenOrActivateUi();
            tray.OpenUpdateRequested += () => ProcessLauncher.OpenOrActivateUi(showUpdate: true);
            tray.ToggleLightingRequested += () => engine.ToggleLighting();
            tray.ToggleWindowsSyncRequested += () => engine.ToggleWindowsSync();
            tray.ToggleKeyBlockerRequested += () => engine.ToggleKeyBlockerLock();
            tray.BrightnessSelected += level => engine.SetQuickBrightness(level);
            tray.ExitRequested += () =>
            {
                cleanExit = true;
                ProcessLauncher.SignalUiShutdown();
                tray.RequestQuit();
            };

            ipcServer.ClientConnected += () => tray.Post(() => engine.SetUiClientAttached(true));
            ipcServer.ClientDisconnected += () => tray.Post(() => engine.SetUiClientAttached(false));
            ipcServer.CommandReceived += cmd => tray.Post(() => engine.HandleIpcCommand(cmd));

            engine.Start();
            tray.UpdateState(engine.IsConnected, engine.TrayTooltip);
            ipcServer.Start();

            readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, IpcConstants.ServiceReadyEventName);
            readyEvent.Set();

            // Pure Win32 GetMessageW loop (0% idle CPU, 0% GPU)
            tray.RunMessageLoop();

            cleanExit = true;
            return 0;
        }
        catch (Exception ex)
        {
            ProcessLauncher.LogCrash("Service", "Run", ex);
            if (!cleanExit)
                TryScheduleSelfRecovery(startedAtUtc, recoveryAttempt);
            return 1;
        }
        finally
        {
            try { readyEvent?.Reset(); } catch { }
            try { readyEvent?.Dispose(); } catch { }
            try { ipcServer?.Dispose(); } catch { }
            try { hotkeys?.Dispose(); } catch { }
            try { engine?.Dispose(); } catch { }
            try { tray?.Dispose(); } catch { }
            try { serviceMutex.ReleaseMutex(); } catch { }
        }
    }

    private static int ParseRecoveryAttempt(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--recovery", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[i + 1], out var n))
            {
                return n;
            }
        }
        return 0;
    }

    private static void TryScheduleSelfRecovery(DateTime startedAtUtc, int currentAttempt)
    {
        // Reset counter if the service ran stably for at least 60 seconds
        var nextAttempt = (DateTime.UtcNow - startedAtUtc).TotalSeconds >= 60 ? 1 : currentAttempt + 1;
        if (nextAttempt > MaxRecoveryRestarts) return;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--service --recovery {nextAttempt}",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch { }
    }
}
