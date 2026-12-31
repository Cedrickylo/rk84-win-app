using System.IO;
using System.Runtime;
using System.Runtime.CompilerServices;
using RK84Lighting.App.Services;
using RK84Lighting.Core.Ipc;

namespace RK84Lighting.App;

/// <summary>
/// Dual-process entry point from a single compact binary (RK84Lighting.exe):
/// - "--service" / "--minimized": runs purely headless Win32 background daemon (0% GPU, ~4-8 MB RAM, never loads WPF).
/// - "--ui" / default launch: ensures the background service is running, then launches the isolated Settings UI process.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var isService = HasArg(args, "--service");
        var isMinimized = HasArg(args, "--minimized");
        var isUi = HasArg(args, "--ui");
        var showUpdate = HasArg(args, "--show-update");

        if (isService)
            return ServiceProcessHost.Run(args);

        if (isMinimized)
        {
            // Startup minimized launches ONLY the ultra-light headless Win32 service (zero WPF/GPU)
            return ProcessLauncher.IsServiceRunning() ? 0 : ServiceProcessHost.Run(args);
        }

        // UI mode (or direct user launch): make sure the isolated background service is running first
        if (!isUi || !ProcessLauncher.IsServiceRunning())
            ProcessLauncher.EnsureServiceRunning(waitReadyMs: 1500);

        // If a Settings UI process is already open, wake it without loading WPF in this short-lived launcher!
        if (showUpdate)
        {
            if (ProcessLauncher.TrySignalUiShowUpdate())
                return 0;
        }
        else if (ProcessLauncher.TrySignalUiActivate())
        {
            return 0;
        }

        // Isolated static method call so JIT never loads PresentationFramework/WPF-UI when running --service
        return RunWpfUiProcess(showUpdate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunWpfUiProcess(bool showUpdate)
    {
        // Enable .NET 11 Multicore JIT profile caching inside %AppData%\RK84Lighting (cleaned on uninstall)
        try
        {
            var profileDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RK84Lighting");
            Directory.CreateDirectory(profileDir);
            ProfileOptimization.SetProfileRoot(profileDir);
            ProfileOptimization.StartProfile("ui.jitprofile");
        }
        catch { }

        // Start Named Pipe IPC handshake in parallel while WPF & WPF-UI load
        var prewarmedIpc = new IpcPipeClient(
            IpcConstants.PipeName,
            ensureServiceRunning: () => ProcessLauncher.EnsureServiceRunning(waitReadyMs: 1500));
        prewarmedIpc.Start();

        // Enable native Windows 10/11 WM_POINTER input stack before WPF initializes
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);

        var app = new App(prewarmedIpc, showUpdate);
        app.InitializeComponent();
        return app.Run();
    }

    private static bool HasArg(string[] args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
}
