using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using RK84Lighting.App.Services;
using RK84Lighting.App.ViewModels;
using RK84Lighting.Core.Automation;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace RK84Lighting.App;

public partial class App : Application
{
    private const string SingleInstanceMutexName = "Local\\RK84Lighting_SingleInstance_Mutex";
    private const string ActivateSignalName = "Local\\RK84Lighting_Activate_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateSignal;
    private CancellationTokenSource? _signalCts;
    private NativeTrayService? _trayService;
    private GlobalHotkeyRegistrar? _hotkeys;
    private DispatcherTimer? _usbRefreshDebounce;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("AppDomainUnhandledException", ex);
        };

        // Single-instance guard: if already running in tray, wake and focus existing window
        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var existingSignal = EventWaitHandle.OpenExisting(ActivateSignalName);
                existingSignal.Set();
            }
            catch
            {
                // Ignore if existing instance has not initialized signal yet
            }
            Shutdown(0);
            return;
        }

        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSignalName);
        _signalCts = new CancellationTokenSource();
        StartActivateListener(_signalCts.Token);

        try
        {
            _viewModel = new MainViewModel();
            _trayService = new NativeTrayService
            {
                StateProvider = () => (
                    _viewModel.IsConnected,
                    _viewModel.ActiveDevice?.ModelName ?? "RK84",
                    _viewModel.LightingEnabled,
                    _viewModel.EnableWindowsSync,
                    _viewModel.Brightness,
                    _viewModel.KeyBlockerFeatureEnabled,
                    _viewModel.IsKeyBlockerLocked)
            };

            // Always-on HID plug/unplug watcher attached to tray host (wakes immediately from standby on USB reconnect)
            _usbRefreshDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
            _usbRefreshDebounce.Tick += (_, _) =>
            {
                _usbRefreshDebounce.Stop();
                _viewModel.RefreshDevices(autoApplyOnFind: true);
            };
            _trayService.HidDeviceChanged += () => Dispatcher.Invoke(() =>
            {
                _usbRefreshDebounce.Stop();
                _usbRefreshDebounce.Start();
            });

            // Attach global hotkeys to the always-alive tray host window so shortcuts work even when started minimized
            _hotkeys = new GlobalHotkeyRegistrar();
            _hotkeys.Attach(_trayService.HostHandle);
            if (_viewModel.GlobalHotkeysEnabled)
                _hotkeys.SetEnabled(true);
            if (_viewModel.KeyBlockerFeatureEnabled)
                _hotkeys.SetKeyBlockerHotkeyEnabled(true);

            _viewModel.HotkeysEnabledChanged += enabled => _hotkeys.SetEnabled(enabled);
            _viewModel.KeyBlockerHotkeyChanged += enabled => _hotkeys.SetKeyBlockerHotkeyEnabled(enabled);
            _viewModel.PowerStandbyChanged += (enterEco, trimMem) => ProcessPowerHelper.SetEcoStandby(enterEco, trimMem);

            _trayService.HotkeyPressed += id =>
            {
                if (Enum.IsDefined(typeof(HotkeyAction), id))
                    Dispatcher.Invoke(() => _viewModel.HandleGlobalHotkey((HotkeyAction)id));
            };
            _trayService.OpenRequested += () => Dispatcher.Invoke(ShowMainWindow);
            _trayService.ToggleLightingRequested += () => Dispatcher.Invoke(() => _viewModel.ToggleLighting());
            _trayService.ToggleWindowsSyncRequested += () => Dispatcher.Invoke(() => _viewModel.ToggleWindowsSync());
            _trayService.ToggleKeyBlockerRequested += () => Dispatcher.Invoke(() => _viewModel.ToggleKeyBlockerLock());
            _trayService.BrightnessSelected += lvl => Dispatcher.Invoke(() => _viewModel.SetQuickBrightness(lvl.ToString()));
            _trayService.ExitRequested += () => Dispatcher.Invoke(ShutdownApp);

            _viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(MainViewModel.TrayTooltip) or nameof(MainViewModel.IsConnected))
                    _trayService.UpdateState(_viewModel.IsConnected, _viewModel.TrayTooltip);
            };
            _trayService.UpdateState(_viewModel.IsConnected, _viewModel.TrayTooltip);

            _viewModel.ThemeChangeRequested += ApplyTheme;
            // Apply theme BEFORE creating MainWindow to avoid rebuilding WPF-UI dictionaries twice
            ApplyTheme(_viewModel.CurrentThemePreference);

            _mainWindow = new MainWindow(_viewModel);

            var startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
            if (startMinimized)
            {
                _mainWindow.TrimInitialMinimized();
            }
            else
            {
                ShowMainWindow();
            }

            // Apply initial EcoQoS standby state if launched while RK84 is unplugged
            if (!_viewModel.IsConnected)
                ProcessPowerHelper.SetEcoStandby(true, trimWorkingSet: startMinimized);
        }
        catch (Exception ex)
        {
            LogCrash("OnStartup", ex);
            Shutdown(1);
        }
    }

    private void StartActivateListener(CancellationToken ct)
    {
        Task.Run(() =>
        {
            var handles = new[] { _activateSignal!, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                    Dispatcher.Invoke(ShowMainWindow);
                else
                    break;
            }
        }, ct);
    }

    private void ApplyTheme(string preference)
    {
        var target = preference switch
        {
            "Dark" => ApplicationTheme.Dark,
            "Light" => ApplicationTheme.Light,
            _ => RK84Lighting.Core.WindowsSync.DynamicLightingMapper.ReadAppsUseLightTheme()
                ? ApplicationTheme.Light
                : ApplicationTheme.Dark
        };

        ApplicationThemeManager.Apply(target, WindowBackdropType.Mica, updateAccent: true);
        _trayService?.ApplyNativeMenuTheme(preference);
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.PrepareForShow();
        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
    }

    public void ShutdownApp()
    {
        _signalCts?.Cancel();
        _usbRefreshDebounce?.Stop();
        _hotkeys?.Dispose();
        _mainWindow?.AllowClose();
        _mainWindow?.Close();
        _trayService?.Dispose();
        _viewModel?.Dispose();
        _activateSignal?.Dispose();
        _instanceMutex?.ReleaseMutex();
        _instanceMutex?.Dispose();
        Shutdown();
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RK84Lighting");
            Directory.CreateDirectory(dir);
            File.AppendAllText(
                Path.Combine(dir, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {source}: {ex}{Environment.NewLine}");
        }
        catch
        {
            // Ignore logging failures
        }
    }
}
