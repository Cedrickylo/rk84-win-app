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

        // Show Fluent vertical scrollbar permanently and auto-size/position ComboBox dropdowns (max 13 items, Top vs Bottom)
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.ComboBox),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is System.Windows.Controls.ComboBox cb)
                {
                    System.Windows.Controls.ScrollViewer.SetVerticalScrollBarVisibility(
                        cb, System.Windows.Controls.ScrollBarVisibility.Auto);
                    cb.PreviewMouseLeftButtonDown -= OnComboBoxBeforeOpen;
                    cb.PreviewMouseLeftButtonDown += OnComboBoxBeforeOpen;
                    cb.PreviewKeyDown -= OnComboBoxBeforeOpen;
                    cb.PreviewKeyDown += OnComboBoxBeforeOpen;
                    cb.DropDownOpened -= OnComboBoxDropDownOpened;
                    cb.DropDownOpened += OnComboBoxDropDownOpened;
                }
            }));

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

    private const int MaxDropdownItems = 13;
    private const double EstimatedComboItemHeight = 35.0;
    private const double DropdownChromePadding = 12.0;

    private static void OnComboBoxBeforeOpen(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.ComboBox cb && !cb.IsDropDownOpen)
            ConfigureComboBoxDropdownPlacement(cb);
    }

    private static void ConfigureComboBoxDropdownPlacement(System.Windows.Controls.ComboBox cb)
    {
        var itemCount = Math.Max(1, cb.Items.Count);
        var desiredMaxHeight = Math.Min(itemCount, MaxDropdownItems) * EstimatedComboItemHeight + DropdownChromePadding;

        var win = Window.GetWindow(cb);
        var placeTop = false;
        var finalHeight = desiredMaxHeight;

        if (win is not null && win.ActualHeight > 0 && cb.IsLoaded)
        {
            var topLeft = cb.TranslatePoint(new Point(0, 0), win);
            const double titleBarMargin = 42.0;
            const double bottomEdgeMargin = 12.0;

            var spaceAbove = Math.Max(0.0, topLeft.Y - titleBarMargin);
            var spaceBelow = Math.Max(0.0, (win.ActualHeight - bottomEdgeMargin) - (topLeft.Y + cb.ActualHeight));

            if (spaceBelow >= desiredMaxHeight)
            {
                placeTop = false;
                finalHeight = desiredMaxHeight;
            }
            else if (spaceAbove > spaceBelow)
            {
                placeTop = true;
                finalHeight = Math.Max(EstimatedComboItemHeight + DropdownChromePadding, Math.Min(desiredMaxHeight, spaceAbove));
            }
            else
            {
                placeTop = false;
                finalHeight = Math.Max(EstimatedComboItemHeight + DropdownChromePadding, Math.Min(desiredMaxHeight, spaceBelow));
            }
        }

        cb.MaxDropDownHeight = finalHeight;
        var placement = placeTop
            ? System.Windows.Controls.Primitives.PlacementMode.Top
            : System.Windows.Controls.Primitives.PlacementMode.Bottom;
        cb.SetValue(System.Windows.Controls.Primitives.Popup.PlacementProperty, placement);

        if (cb.Template?.FindName("Popup", cb) is System.Windows.Controls.Primitives.Popup popup)
        {
            popup.Placement = placement;
            popup.VerticalOffset = placeTop ? -1 : 1;
        }
    }

    private static void OnComboBoxDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not System.Windows.Controls.ComboBox cb) return;

        ConfigureComboBoxDropdownPlacement(cb);

        // Wait one dispatcher frame so the Popup visual tree is realized, then pin its DynamicScrollBar visible
        cb.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (cb.Template?.FindName("Popup", cb) is System.Windows.Controls.Primitives.Popup popup &&
                popup.Child is DependencyObject root)
            {
                PinDropdownScrollBarVisible(root);
            }
        });
    }

    private static void PinDropdownScrollBarVisible(DependencyObject node)
    {
        if (node is DynamicScrollViewer dsv)
        {
            dsv.Timeout = int.MaxValue;
            dsv.IsScrollingVertically = true;
        }
        else if (node is DynamicScrollBar dsb)
        {
            dsb.Timeout = int.MaxValue;
            dsb.IsScrolling = true;
            dsb.IsInteracted = true;
        }

        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            PinDropdownScrollBarVisible(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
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
