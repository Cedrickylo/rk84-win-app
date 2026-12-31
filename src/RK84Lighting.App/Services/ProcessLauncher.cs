using System.Diagnostics;
using System.IO;
using System.Threading;
using RK84Lighting.Core.Ipc;

namespace RK84Lighting.App.Services;

/// <summary>
/// Pure Win32/.NET process coordination between the headless Service process (--service)
/// and the isolated Settings UI process (--ui). Zero WPF dependencies.
/// </summary>
public static class ProcessLauncher
{
    public const string UiShutdownEventName = "Local\\RK84Lighting_UI_Shutdown_v1";

    public static bool IsServiceRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(IpcConstants.ServiceMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch { }

        return false;
    }

    public static bool TrySignalUiActivate()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(IpcConstants.UiActivateEventName, out var evt))
            {
                using (evt)
                {
                    evt.Set();
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public static bool TrySignalUiShowUpdate()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(IpcConstants.UiShowUpdateEventName, out var evt))
            {
                using (evt)
                {
                    evt.Set();
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public static void SignalUiShutdown()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(UiShutdownEventName, out var evt))
            {
                using (evt)
                    evt.Set();
            }
        }
        catch { }
    }

    public static void EnsureServiceRunning(int waitReadyMs = 1500)
    {
        if (IsServiceRunning()) return;

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        using var readyEvent = new EventWaitHandle(false, EventResetMode.ManualReset, IpcConstants.ServiceReadyEventName);
        readyEvent.Reset();

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--service",
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            return;
        }

        if (waitReadyMs > 0)
        {
            try { readyEvent.WaitOne(waitReadyMs); } catch { }
        }
    }

    public static void OpenOrActivateUi(bool showUpdate = false)
    {
        if (showUpdate)
        {
            if (TrySignalUiShowUpdate())
                return;
        }
        else if (TrySignalUiActivate())
        {
            return;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = showUpdate ? "--ui --show-update" : "--ui",
                UseShellExecute = false
            });
        }
        catch { }
    }

    public static void LogCrash(string processRole, string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RK84Lighting");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{processRole}] {source}: {ex}{Environment.NewLine}");
        }
        catch { }
    }
}
