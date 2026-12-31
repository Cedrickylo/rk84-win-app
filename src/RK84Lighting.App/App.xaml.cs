using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RK84Lighting.App.Services;
using RK84Lighting.App.ViewModels;
using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Ipc;
using RK84Lighting.Core.Storage;
using RK84Lighting.Core.WindowsSync;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace RK84Lighting.App;

/// <summary>
/// Isolated Settings UI process (--ui).
/// Connects to the headless Win32 Service process over a local Named Pipe.
/// When the window closes to tray, this entire WPF/GPU process exits cleanly so 100% of UI RAM and VRAM is freed.
/// </summary>
public partial class App : Application
{
    static App()
    {
        AppContext.SetSwitch("Switch.System.Windows.Input.Stylus.EnablePointerSupport", true);
    }

    private readonly IpcPipeClient? _prewarmedIpc;
    private readonly bool _showUpdateOnStartup;
    private readonly EnergySaverMonitor _energySaverMonitor = new();
    private Mutex? _uiMutex;
    private EventWaitHandle? _activateSignal;
    private EventWaitHandle? _showUpdateSignal;
    private EventWaitHandle? _shutdownSignal;
    private CancellationTokenSource? _signalCts;
    private MainViewModel? _viewModel;
    private MainWindow? _mainWindow;
    private bool _isShuttingDown;
    private static bool _isEnergySaverActive;

    public App(IpcPipeClient? prewarmedIpc = null, bool showUpdateOnStartup = false)
    {
        _prewarmedIpc = prewarmedIpc;
        _showUpdateOnStartup = showUpdateOnStartup;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Enable Windows 11 cooperative touch + physical mouse handling across all windows & popups
        CooperativeTouchMouseService.Initialize();

        // Suppress legacy Windows 7 window-shifting boundary feedback (HwndPanningFeedback) on every
        // ScrollViewer (main view, nested views, ListBoxes, and ComboBox dropdowns) so touch overscrolling
        // never moves the OS window frame, matching modern Windows 11 / WinUI 3 behavior.
        EventManager.RegisterClassHandler(
            typeof(System.Windows.Controls.ScrollViewer),
            UIElement.ManipulationBoundaryFeedbackEvent,
            new EventHandler<System.Windows.Input.ManipulationBoundaryFeedbackEventArgs>((_, args) => args.Handled = true));

        // Configure every ComboBox with:
        // - Always-visible Fluent scrollbar when scrollable
        // - Smart Top vs Bottom placement (max 13 items, shrinks only when needed to fit window)
        // - Bottom-to-top slide animation when opening above, top-to-bottom when opening below
        // - Native Windows 11 touchscreen panning & OS-matched touch feedback suppression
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
                    cb.PreviewTouchDown -= OnComboBoxBeforeOpen;
                    cb.PreviewTouchDown += OnComboBoxBeforeOpen;
                    cb.PreviewKeyDown -= OnComboBoxBeforeOpen;
                    cb.PreviewKeyDown += OnComboBoxBeforeOpen;
                    cb.DropDownOpened -= OnComboBoxDropDownOpened;
                    cb.DropDownOpened += OnComboBoxDropDownOpened;
                }
            }));

        DispatcherUnhandledException += (_, args) =>
        {
            ProcessLauncher.LogCrash("UI", "DispatcherUnhandledException", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                ProcessLauncher.LogCrash("UI", "AppDomainUnhandledException", ex);
        };

        // Single UI-process guard: if already open, wake it and exit immediately
        _uiMutex = new Mutex(true, IpcConstants.UiMutexName, out var isFirstUi);
        if (!isFirstUi)
        {
            _prewarmedIpc?.Dispose();
            if (_showUpdateOnStartup)
                ProcessLauncher.TrySignalUiShowUpdate();
            else
                ProcessLauncher.TrySignalUiActivate();
            Shutdown(0);
            return;
        }

        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, IpcConstants.UiActivateEventName);
        _showUpdateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, IpcConstants.UiShowUpdateEventName);
        _shutdownSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ProcessLauncher.UiShutdownEventName);
        _signalCts = new CancellationTokenSource();
        StartSignalListener(_signalCts.Token);

        try
        {
            // Start Windows 11 24H2+ Energy Saver monitoring BEFORE creating MainWindow so startup snaps immediately
            _energySaverMonitor.Start(initialWaitMs: 150);
            _isEnergySaverActive = _energySaverMonitor.IsEnergySaverActive;
            _energySaverMonitor.EnergySaverChanged += active =>
                Dispatcher.BeginInvoke(() => HandleEnergySaverChanged(active));

            _viewModel = new MainViewModel(_prewarmedIpc);
            _viewModel.SetEnergySaverState(_isEnergySaverActive);
            _viewModel.ThemeChangeRequested += ApplyThemeAndBackdrop;
            ApplyThemeAndBackdrop(_viewModel.CurrentThemePreference);

            var win = new MainWindow(_viewModel);
            win.SetEnergySaverActive(_isEnergySaverActive);
            win.Closed += (_, _) =>
            {
                if (_isShuttingDown) return;

                // If user disabled "Minimize to tray on close", also shut down the background service
                if (!_viewModel.MinimizeToTrayOnClose)
                    _viewModel.RequestServiceShutdown();

                ShutdownUiProcess();
            };

            _mainWindow = win;
            SyncMainWindowBackdrop();
            ApplyUiPowerMode(_isEnergySaverActive, trimWorkingSet: false);
            win.Show();
            win.Activate();

            if (_showUpdateOnStartup)
                win.RequestOpenUpdateDialogWhenReady();
        }
        catch (Exception ex)
        {
            ProcessLauncher.LogCrash("UI", "OnStartup", ex);
            Shutdown(1);
        }
    }

    private void StartSignalListener(CancellationToken ct)
    {
        Task.Run(() =>
        {
            var handles = new[] { _activateSignal!, _showUpdateSignal!, _shutdownSignal!, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                var idx = WaitHandle.WaitAny(handles);
                if (idx == 0)
                    Dispatcher.Invoke(() => _mainWindow?.RestoreAndActivate());
                else if (idx == 1)
                    Dispatcher.Invoke(() =>
                    {
                        _mainWindow?.RestoreAndActivate();
                        _mainWindow?.RequestOpenUpdateDialogWhenReady();
                    });
                else if (idx == 2)
                    Dispatcher.Invoke(ShutdownUiProcess);
                else
                    break;
            }
        }, ct);
    }

    private void HandleEnergySaverChanged(bool active)
    {
        if (_isShuttingDown) return;
        _isEnergySaverActive = active;
        _viewModel?.SetEnergySaverState(active);
        _mainWindow?.SetEnergySaverActive(active);
        ApplyThemeAndBackdrop(_viewModel?.CurrentThemePreference ?? "System");
        ApplyUiPowerMode(active, trimWorkingSet: active);
    }

    private static void ApplyUiPowerMode(bool isEnergySaverActive, bool trimWorkingSet)
    {
        ProcessPowerHelper.SetEcoStandby(
            enableEcoMode: isEnergySaverActive,
            trimWorkingSet: trimWorkingSet,
            idlePriority: isEnergySaverActive,
            ignoreTimerResolution: true);
    }

    private (bool IsDark, AppBackdropPreference Backdrop) ResolveThemeAndBackdrop(string preference)
    {
        var isLight = preference switch
        {
            "Dark" => false,
            "Light" => true,
            _ => DynamicLightingMapper.ReadAppsUseLightTheme()
        };

        var userBackdrop = _viewModel?.CurrentBackdropPreference ?? AppBackdropPreference.Mica;
        var winTransparency = DynamicLightingMapper.ReadTransparencyEnabled();
        var allowTransparency = winTransparency && !_isEnergySaverActive && !SystemParameters.HighContrast;
        var effectiveBackdrop = allowTransparency ? userBackdrop : AppBackdropPreference.None;

        return (!isLight, effectiveBackdrop);
    }

    private bool _lastAppliedIsDark = true; // Matches App.xaml initial <ui:ThemesDictionary Theme="Dark" />
    private bool _themeInitialized;

    private void ApplyThemeAndBackdrop(string preference)
    {
        var (isDark, backdrop) = ResolveThemeAndBackdrop(preference);
        var target = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;

        if (!_themeInitialized)
        {
            _themeInitialized = true;
            _lastAppliedIsDark = isDark;
            if (!isDark)
                ApplicationThemeManager.Apply(target, WindowBackdropType.None, updateAccent: true);
            else
                ApplicationAccentColorManager.ApplySystemAccent();
        }
        else if (_lastAppliedIsDark != isDark)
        {
            _lastAppliedIsDark = isDark;
            ApplicationThemeManager.Apply(target, WindowBackdropType.None, updateAccent: true);
        }

        _mainWindow?.ApplyNativeAppearance(isDark, backdrop);
    }

    private void SyncMainWindowBackdrop()
    {
        if (_mainWindow is null) return;
        var (isDark, backdrop) = ResolveThemeAndBackdrop(_viewModel?.CurrentThemePreference ?? "System");
        _mainWindow.ApplyNativeAppearance(isDark, backdrop);
    }

    private void ShutdownUiProcess()
    {
        if (_isShuttingDown) return;
        _isShuttingDown = true;

        try { _signalCts?.Cancel(); } catch { }
        try { _energySaverMonitor.Dispose(); } catch { }
        try { CooperativeTouchMouseService.Shutdown(); } catch { }
        try { _mainWindow?.Close(); } catch { }
        _mainWindow = null;
        try { _viewModel?.Dispose(); } catch { }
        try { _activateSignal?.Dispose(); } catch { }
        try { _showUpdateSignal?.Dispose(); } catch { }
        try { _shutdownSignal?.Dispose(); } catch { }
        try { _uiMutex?.ReleaseMutex(); } catch { }
        try { _uiMutex?.Dispose(); } catch { }
        Shutdown(0);
    }

    private const int MaxDropdownItems = 13;
    private const double EstimatedComboItemHeight = 35.0;
    private const double DropdownChromePadding = 12.0;

    private static void OnComboBoxBeforeOpen(object? sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.ComboBox cb && !cb.IsDropDownOpen)
            ConfigureComboBoxDropdownPlacement(cb);
    }

    private static bool ConfigureComboBoxDropdownPlacement(System.Windows.Controls.ComboBox cb)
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

        return placeTop;
    }

    private static void OnComboBoxDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is not System.Windows.Controls.ComboBox cb) return;

        var placedTop = ConfigureComboBoxDropdownPlacement(cb);

        if (cb.Template?.FindName("Popup", cb) is System.Windows.Controls.Primitives.Popup popup &&
            popup.Child is DependencyObject root)
        {
            if (PresentationSource.FromVisual(popup.Child) is HwndSource popupSource)
            {
                CooperativeTouchMouseService.Attach(popupSource);
                NativeWindowHelper.ApplyTouchFeedbackSetting(
                    popupSource.Handle,
                    NativeWindowHelper.IsWindowsTouchIndicatorEnabled());
            }

            NeutralizeWpfUiDropdownDecorator(root);
            AnimateDropdownDirection(cb, root, placedTop);
            PinDropdownScrollBarVisible(root);
            cb.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (PresentationSource.FromVisual(popup.Child) is HwndSource loadedPopupSource)
                {
                    CooperativeTouchMouseService.Attach(loadedPopupSource);
                    NativeWindowHelper.ApplyTouchFeedbackSetting(
                        loadedPopupSource.Handle,
                        NativeWindowHelper.IsWindowsTouchIndicatorEnabled());
                }
                PinDropdownScrollBarVisible(root);
            });
        }
    }

    private static void NeutralizeWpfUiDropdownDecorator(DependencyObject root)
    {
        if (root is EffectThicknessDecorator decorator)
            decorator.AnimationDelay = TimeSpan.Zero;

        var border = FindDescendantByName<System.Windows.Controls.Border>(root, "DropDownBorder");
        if (border is not null)
        {
            if (_isEnergySaverActive || SystemParameters.HighContrast)
            {
                border.Effect = null;
            }
            else if (border.Effect is System.Windows.Media.Effects.DropShadowEffect dse && dse.BlurRadius > 14)
            {
                var lightShadow = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 12,
                    ShadowDepth = 3,
                    Direction = 270,
                    Opacity = 0.28,
                    Color = Colors.Black
                };
                lightShadow.Freeze();
                border.Effect = lightShadow;
            }
        }
    }

    private static void AnimateDropdownDirection(System.Windows.Controls.ComboBox cb, DependencyObject root, bool placedTop)
    {
        var border = cb.Template?.FindName("DropDownBorder", cb) as System.Windows.Controls.Border
                     ?? FindDescendantByName<System.Windows.Controls.Border>(root, "DropDownBorder");
        if (border is null) return;

        var tt = new TranslateTransform(0, 0);
        border.RenderTransform = tt;

        if (!SystemParameters.ClientAreaAnimation)
        {
            border.Opacity = 1.0;
            return;
        }

        var fromY = placedTop ? 14.0 : -14.0;
        var ease = new ExponentialEase { Exponent = 4, EasingMode = EasingMode.EaseOut };

        tt.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });

        border.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease });
    }

    private static T? FindDescendantByName<T>(DependencyObject node, string name) where T : FrameworkElement
    {
        if (node is T fe && fe.Name == name)
            return fe;

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var found = FindDescendantByName<T>(VisualTreeHelper.GetChild(node, i), name);
            if (found is not null)
                return found;
        }
        return null;
    }

    private static void PinDropdownScrollBarVisible(DependencyObject node)
    {
        if (node is DynamicScrollViewer dsv)
        {
            dsv.Timeout = int.MaxValue;
            dsv.IsScrollingVertically = true;
            dsv.PanningMode = System.Windows.Controls.PanningMode.VerticalOnly;
        }
        else if (node is DynamicScrollBar dsb)
        {
            dsb.Timeout = int.MaxValue;
            dsb.IsScrolling = true;
            dsb.IsInteracted = true;
        }

        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
            PinDropdownScrollBarVisible(VisualTreeHelper.GetChild(node, i));
    }
}
