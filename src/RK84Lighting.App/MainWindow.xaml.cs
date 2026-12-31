using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RK84Lighting.App.Controls;
using RK84Lighting.App.Services;
using RK84Lighting.App.ViewModels;
using RK84Lighting.App.Views;
using RK84Lighting.Core.Storage;
using Wpf.Ui.Controls;
using MediaColor = System.Windows.Media.Color;

namespace RK84Lighting.App;

public partial class MainWindow : FluentWindow
{
    private static readonly SolidColorBrush DarkFallbackBrush = CreateFrozenBrush(32, 32, 32);
    private static readonly SolidColorBrush LightFallbackBrush = CreateFrozenBrush(243, 243, 243);

    private readonly MainViewModel _viewModel;
    private readonly Dictionary<string, UserControl> _pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _postOpenGcTimer;
    private DispatcherTimer? _backdropRevealTimer;
    private EventHandler? _backdropRevealHandler;
    private HwndSource? _hwndSource;
    private bool _switchingNav;
    private bool _pillInitialized;
    private string _currentSection = "Home";
    private bool _currentIsDark = true;
    private bool _backdropInitialized;
    private AppBackdropPreference _targetBackdrop = AppBackdropPreference.None;
    private AppBackdropPreference _attachedBackdrop = AppBackdropPreference.None;
    private long _backdropTransitionVersion;
    private bool _isEnergySaverActive;
    private UpdateDialog? _updateDialog;
    private bool _pendingOpenUpdateDialog;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public string CurrentSection => _currentSection;

    public MainWindow(MainViewModel viewModel, string initialSection = "Home")
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _currentSection = string.IsNullOrWhiteSpace(initialSection) ? "Home" : initialSection;

        // Match Windows' own touch indicator setting (hides tap/touch/press-and-hold circles when disabled in Windows)
        SyncTouchFeedbackSettings();

        _viewModel.NavigateRequested += NavigateToSection;
        _viewModel.OpenUpdateDialogRequested += OpenUpdateDialog;
        _viewModel.UpdateSnapshotReady += OnUpdateSnapshotReady;

        // Reclaim temporary startup XAML/BAML buffers cleanly shortly after initial open
        _postOpenGcTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1400) };
        _postOpenGcTimer.Tick += (_, _) =>
        {
            _postOpenGcTimer.Stop();
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        };

        Loaded += (_, _) =>
        {
            // Re-apply after WPF's WM_POINTER HwndPointerInputProvider attaches to the HWND
            SyncTouchFeedbackSettings();
            PositionNavPill(GetSelectedNavItem(), animate: false);
            _postOpenGcTimer.Start();
        };
        SizeChanged += (_, _) => PositionNavPill(GetSelectedNavItem(), animate: false);
        SidebarUpdateButton.IsVisibleChanged += (_, _) =>
            Dispatcher.BeginInvoke(() => PositionNavPill(GetSelectedNavItem(), animate: false));
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;

        SelectAndMountInitialSection(_currentSection);
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            Dispatcher.BeginInvoke(() => ApplyNativeAppearance(_currentIsDark, _targetBackdrop));
        }
    }

    private void SelectAndMountInitialSection(string section)
    {
        _switchingNav = true;
        try
        {
            var matchedPrimary = PrimaryNavList.Items.OfType<ListBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), section, StringComparison.OrdinalIgnoreCase));
            if (matchedPrimary is not null)
            {
                FooterNavList.SelectedIndex = -1;
                PrimaryNavList.SelectedItem = matchedPrimary;
            }
            else
            {
                var matchedFooter = FooterNavList.Items.OfType<ListBoxItem>()
                    .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), section, StringComparison.OrdinalIgnoreCase));
                if (matchedFooter is not null)
                {
                    PrimaryNavList.SelectedIndex = -1;
                    FooterNavList.SelectedItem = matchedFooter;
                }
            }

            MountSection(section, animate: false);
        }
        finally
        {
            _switchingNav = false;
        }
    }

    private void SyncTouchFeedbackSettings()
    {
        var enabledInWindows = NativeWindowHelper.IsWindowsTouchIndicatorEnabled();
        Stylus.SetIsTapFeedbackEnabled(this, enabledInWindows);
        Stylus.SetIsTouchFeedbackEnabled(this, enabledInWindows);
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeWindowHelper.ApplyTouchFeedbackSetting(hwnd, enabledInWindows);
    }

    public void SetEnergySaverActive(bool isEnergySaverActive)
    {
        _isEnergySaverActive = isEnergySaverActive;
        if (isEnergySaverActive)
            TrimInactivePageCache();
    }

    public void TrimInactivePageCache()
    {
        if (_pageCache.Count <= 1) return;

        var keysToRemove = _pageCache.Keys
            .Where(k => !string.Equals(k, _currentSection, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var key in keysToRemove)
            _pageCache.Remove(key);
    }

    public void ApplyNativeAppearance(bool isDark, AppBackdropPreference backdrop)
    {
        _currentIsDark = isDark;
        var hwnd = new WindowInteropHelper(this).Handle;
        _updateDialog?.ApplyNativeAppearance(isDark, backdrop);

        // High Contrast mode: cancel any transition immediately, clear custom brushes, and detach backdrop
        if (SystemParameters.HighContrast)
        {
            CancelPendingBackdropTransition();
            _backdropInitialized = true;
            _targetBackdrop = AppBackdropPreference.None;
            BackdropFallbackLayer.Opacity = 0.0;
            BackdropFallbackLayer.Background = null;
            ClearValue(BackgroundProperty);
            SetSystemBackdropAttached(AppBackdropPreference.None, hwnd);
            if (hwnd != IntPtr.Zero)
                NativeWindowHelper.ApplyNativeThemeAndCorners(hwnd, isDark);
            return;
        }

        // Keep root Window Background transparent; BackdropFallbackLayer (Z-index 0) provides the solid surface
        Background = Brushes.Transparent;
        BackdropFallbackLayer.Background = isDark ? DarkFallbackBrush : LightFallbackBrush;

        if (hwnd != IntPtr.Zero)
            NativeWindowHelper.ApplyNativeThemeAndCorners(hwnd, isDark);

        var wantsTransparency = backdrop != AppBackdropPreference.None;

        // Startup: snap immediately without animating or flashing DWM backdrop
        if (!_backdropInitialized)
        {
            _backdropInitialized = true;
            _targetBackdrop = backdrop;
            _backdropTransitionVersion++;

            BackdropFallbackLayer.BeginAnimation(OpacityProperty, null);
            BackdropFallbackLayer.Opacity = wantsTransparency ? 0.0 : 1.0;
            SetSystemBackdropAttached(backdrop, hwnd);
            return;
        }

        // Deduplicate repeated OS events when target backdrop hasn't changed
        if (_targetBackdrop == backdrop)
            return;

        var hadTransparency = _targetBackdrop != AppBackdropPreference.None;
        _targetBackdrop = backdrop;

        // Switching directly between two transparent materials (e.g. Mica <-> Mica Alt <-> Acrylic)
        if (hadTransparency && wantsTransparency)
        {
            SetSystemBackdropAttached(backdrop, hwnd);
            return;
        }

        var version = CancelPendingBackdropTransition();

        if (!wantsTransparency)
        {
            // Transparent (Mica/Mica Alt/Acrylic) -> Solid:
            // Keep DWM backdrop attached while smoothly fading BackdropFallbackLayer to opaque 1.0 (180ms CubicEase EaseOut),
            // then detach DWM backdrop in Completed so DWM stops composing blur with zero visual pop.
            var currentOpacity = BackdropFallbackLayer.Opacity;
            var anim = new DoubleAnimation(currentOpacity, 1.0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            anim.Completed += (_, _) =>
            {
                if (_backdropTransitionVersion != version) return;
                BackdropFallbackLayer.BeginAnimation(OpacityProperty, null);
                BackdropFallbackLayer.Opacity = 1.0;
                var h = new WindowInteropHelper(this).Handle;
                SetSystemBackdropAttached(AppBackdropPreference.None, h);
            };
            BackdropFallbackLayer.BeginAnimation(OpacityProperty, anim);
        }
        else
        {
            // Solid -> Transparent (Mica/Mica Alt/Acrylic):
            // Re-attach DWM backdrop while BackdropFallbackLayer is still opaque (hiding DWM's initial frame),
            // wait ~32ms so DWM composes the first frame, then crossfade BackdropFallbackLayer to 0.0 (200ms CubicEase EaseOut).
            SetSystemBackdropAttached(backdrop, hwnd);

            _backdropRevealTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
            _backdropRevealTimer.Stop();

            _backdropRevealHandler = (_, _) =>
            {
                _backdropRevealTimer.Stop();
                if (_backdropRevealHandler is not null)
                {
                    _backdropRevealTimer.Tick -= _backdropRevealHandler;
                    _backdropRevealHandler = null;
                }
                if (_backdropTransitionVersion != version) return;

                var currentOpacity = BackdropFallbackLayer.Opacity;
                var anim = new DoubleAnimation(currentOpacity, 0.0, TimeSpan.FromMilliseconds(200))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                anim.Completed += (_, _) =>
                {
                    if (_backdropTransitionVersion != version) return;
                    BackdropFallbackLayer.BeginAnimation(OpacityProperty, null);
                    BackdropFallbackLayer.Opacity = 0.0;
                };
                BackdropFallbackLayer.BeginAnimation(OpacityProperty, anim);
            };
            _backdropRevealTimer.Tick += _backdropRevealHandler;
            _backdropRevealTimer.Start();
        }
    }

    private long CancelPendingBackdropTransition()
    {
        var version = ++_backdropTransitionVersion;
        if (_backdropRevealTimer is not null)
        {
            _backdropRevealTimer.Stop();
            if (_backdropRevealHandler is not null)
            {
                _backdropRevealTimer.Tick -= _backdropRevealHandler;
                _backdropRevealHandler = null;
            }
        }

        // Capture current animated opacity before detaching animation clock so mid-flight reversals are seamless
        var currentOpacity = BackdropFallbackLayer.Opacity;
        BackdropFallbackLayer.BeginAnimation(OpacityProperty, null);
        BackdropFallbackLayer.Opacity = currentOpacity;
        return version;
    }

    private void SetSystemBackdropAttached(AppBackdropPreference backdrop, IntPtr hwnd)
    {
        _attachedBackdrop = backdrop;
        WindowBackdropType = backdrop switch
        {
            AppBackdropPreference.Mica    => WindowBackdropType.Mica,
            AppBackdropPreference.MicaAlt => WindowBackdropType.Tabbed,
            AppBackdropPreference.Acrylic => WindowBackdropType.Acrylic,
            _                             => WindowBackdropType.None
        };
        if (hwnd != IntPtr.Zero)
            NativeWindowHelper.SetSystemBackdropType(hwnd, backdrop);
    }

    protected override void OnManipulationBoundaryFeedback(ManipulationBoundaryFeedbackEventArgs e)
    {
        // Suppress WPF's legacy Win7 HwndPanningFeedback (BeginPanningFeedback/UpdatePanningFeedback)
        // so touch overscrolling never physically moves or bounces the OS window frame.
        e.Handled = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        NativeWindowHelper.ApplyNativeBackdropAndTransitions(hwnd, _currentIsDark, _attachedBackdrop);
        NativeWindowHelper.ApplyTouchFeedbackSetting(hwnd, NativeWindowHelper.IsWindowsTouchIndicatorEnabled());

        _hwndSource = HwndSource.FromHwnd(hwnd);
        if (_hwndSource is not null)
        {
            _hwndSource.AddHook(WndProc);
            CooperativeTouchMouseService.Attach(_hwndSource);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeWindowHelper.WM_TABLET_QUERYSYSTEMGESTURESTATUS &&
            !NativeWindowHelper.IsWindowsTouchIndicatorEnabled())
        {
            handled = true;
            return new IntPtr(NativeWindowHelper.TabletDisableTouchFeedbackFlags);
        }

        if (msg == NativeWindowHelper.WM_SETTINGCHANGE)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, SyncTouchFeedbackSettings);
        }

        return IntPtr.Zero;
    }

    public void RestoreAndActivate()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (WindowState == WindowState.Minimized)
            NativeWindowHelper.NativeRestore(hwnd);

        Activate();
        NativeWindowHelper.BringToForeground(hwnd);
    }

    public void RequestOpenUpdateDialogWhenReady()
    {
        if (_viewModel.HasAvailableUpdate)
        {
            _pendingOpenUpdateDialog = false;
            OpenUpdateDialog();
            return;
        }

        _pendingOpenUpdateDialog = true;
    }

    private void OnUpdateSnapshotReady()
    {
        if (!_pendingOpenUpdateDialog) return;
        _pendingOpenUpdateDialog = false;

        if (_viewModel.HasAvailableUpdate)
            OpenUpdateDialog();
        else
            NavigateToSection("Settings");
    }

    public void OpenUpdateDialog()
    {
        if (!_viewModel.HasAvailableUpdate) return;

        if (_updateDialog is not null)
        {
            if (_updateDialog.WindowState == WindowState.Minimized)
                _updateDialog.WindowState = WindowState.Normal;
            PositionUpdateDialogRelativeToSidebarButton(_updateDialog);
            _updateDialog.Activate();
            return;
        }

        var dialog = new UpdateDialog(_viewModel, _currentIsDark, _targetBackdrop)
        {
            Owner = this
        };
        PositionUpdateDialogRelativeToSidebarButton(dialog);

        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_updateDialog, dialog))
                _updateDialog = null;
        };
        _updateDialog = dialog;
        dialog.ShowDialog();
    }

    private void PositionUpdateDialogRelativeToSidebarButton(UpdateDialog dialog)
    {
        if (!IsLoaded || WindowState == WindowState.Minimized)
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
            return;
        }

        try
        {
            // Ensure the sidebar Update button has an up-to-date layout pass when opened right after an update arrives
            if (SidebarUpdateButton.Visibility == Visibility.Visible &&
                (SidebarUpdateButton.ActualWidth <= 0 || SidebarUpdateButton.ActualHeight <= 0))
            {
                UpdateLayout();
            }

            FrameworkElement? anchor =
                SidebarUpdateButton.IsVisible && SidebarUpdateButton.ActualWidth > 0 && SidebarUpdateButton.ActualHeight > 0
                    ? SidebarUpdateButton
                    : FooterNavList.IsVisible && FooterNavList.ActualWidth > 0 && FooterNavList.ActualHeight > 0
                        ? FooterNavList
                        : SidebarHost;

            if (anchor is null || !anchor.IsLoaded || anchor.ActualWidth <= 0 || anchor.ActualHeight <= 0)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
                return;
            }

            var source = PresentationSource.FromVisual(this);
            var transformFromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;

            var anchorBottomRightPx = anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight));
            var anchorBottomRightDip = transformFromDevice.Transform(anchorBottomRightPx);

            var dialogWidth = double.IsNaN(dialog.Width) || dialog.Width <= 0 ? 560.0 : dialog.Width;
            var dialogHeight = double.IsNaN(dialog.Height) || dialog.Height <= 0 ? 520.0 : dialog.Height;

            const double horizontalGap = 10.0;
            const double screenMargin = 8.0;

            var left = anchorBottomRightDip.X + horizontalGap;
            var top = anchorBottomRightDip.Y - dialogHeight;

            var ownerHwnd = new WindowInteropHelper(this).Handle;
            Rect workAreaDip;
            if (NativeWindowHelper.TryGetMonitorWorkAreaPixels(ownerHwnd, out var workPx))
            {
                var waTopLeft = transformFromDevice.Transform(new Point(workPx.Left, workPx.Top));
                var waBottomRight = transformFromDevice.Transform(new Point(workPx.Right, workPx.Bottom));
                workAreaDip = new Rect(waTopLeft, waBottomRight);
            }
            else
            {
                workAreaDip = SystemParameters.WorkArea;
            }

            if (left + dialogWidth > workAreaDip.Right - screenMargin)
                left = Math.Max(workAreaDip.Left + screenMargin, workAreaDip.Right - dialogWidth - screenMargin);
            if (left < workAreaDip.Left + screenMargin)
                left = workAreaDip.Left + screenMargin;

            if (top + dialogHeight > workAreaDip.Bottom - screenMargin)
                top = workAreaDip.Bottom - dialogHeight - screenMargin;
            if (top < workAreaDip.Top + screenMargin)
                top = workAreaDip.Top + screenMargin;

            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = Math.Round(left);
            dialog.Top = Math.Round(top);
        }
        catch
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _postOpenGcTimer.Stop();
        _backdropRevealTimer?.Stop();
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _viewModel.NavigateRequested -= NavigateToSection;
        _viewModel.OpenUpdateDialogRequested -= OpenUpdateDialog;
        _viewModel.UpdateSnapshotReady -= OnUpdateSnapshotReady;
        try { _updateDialog?.Close(); } catch { }
        _updateDialog = null;

        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        PageHost.Content = null;
        _pageCache.Clear();
        base.OnClosed(e);
    }

    public void NavigateToSection(string section)
    {
        if (PageHost is null) return;

        _switchingNav = true;
        try
        {
            ListBoxItem? targetItem = null;
            var matchedPrimary = PrimaryNavList.Items.OfType<ListBoxItem>()
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), section, StringComparison.OrdinalIgnoreCase));
            if (matchedPrimary is not null)
            {
                FooterNavList.SelectedIndex = -1;
                PrimaryNavList.SelectedItem = matchedPrimary;
                targetItem = matchedPrimary;
            }
            else
            {
                var matchedFooter = FooterNavList.Items.OfType<ListBoxItem>()
                    .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), section, StringComparison.OrdinalIgnoreCase));
                if (matchedFooter is not null)
                {
                    PrimaryNavList.SelectedIndex = -1;
                    FooterNavList.SelectedItem = matchedFooter;
                    targetItem = matchedFooter;
                }
            }

            MountSection(section, animate: true);
            PositionNavPill(targetItem, animate: true);
        }
        finally
        {
            _switchingNav = false;
        }
    }

    private void PrimaryNavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switchingNav || PageHost is null || PrimaryNavList.SelectedItem is not ListBoxItem item) return;
        _switchingNav = true;
        try
        {
            FooterNavList.SelectedIndex = -1;
            MountSection(item.Tag?.ToString() ?? "Home", animate: true);
            PositionNavPill(item, animate: true);
        }
        finally
        {
            _switchingNav = false;
        }
    }

    private void FooterNavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switchingNav || PageHost is null || FooterNavList.SelectedItem is not ListBoxItem item) return;
        _switchingNav = true;
        try
        {
            PrimaryNavList.SelectedIndex = -1;
            MountSection(item.Tag?.ToString() ?? "Settings", animate: true);
            PositionNavPill(item, animate: true);
        }
        finally
        {
            _switchingNav = false;
        }
    }

    private ListBoxItem? GetSelectedNavItem()
        => (PrimaryNavList.SelectedItem as ListBoxItem) ?? (FooterNavList.SelectedItem as ListBoxItem);

    private void PositionNavPill(ListBoxItem? targetItem, bool animate)
    {
        if (targetItem is null || !IsLoaded || !targetItem.IsLoaded || SidebarHost is null)
            return;

        try
        {
            var pt = targetItem.TranslatePoint(new Point(0, (targetItem.ActualHeight - FloatingNavPill.Height) / 2.0), SidebarHost);
            var targetY = pt.Y;

            if (!animate || !_pillInitialized || !SystemParameters.ClientAreaAnimation)
            {
                NavPillTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                NavPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                NavPillTranslate.Y = targetY;
                NavPillScale.ScaleY = 1.0;
                _pillInitialized = true;
                return;
            }

            var ease = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };
            var move = new DoubleAnimation(targetY, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = ease
            };
            NavPillTranslate.BeginAnimation(TranslateTransform.YProperty, move);

            var stretch = new DoubleAnimationUsingKeyFrames();
            stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.4, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(75)), new CubicEase { EasingMode = EasingMode.EaseOut }));
            stretch.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), ease));
            NavPillScale.BeginAnimation(ScaleTransform.ScaleYProperty, stretch);
        }
        catch { }
    }

    private void MountSection(string section, bool animate)
    {
        if (PageHost is null) return;
        _currentSection = section;

        // Reuse already-created views while the window is open (zero XAML re-parsing, near-0% navigation CPU).
        // PerKeyView is not cached permanently if user leaves it so its 84 interactive controls don't linger unnecessarily.
        // During Windows Energy Saver, keep only the active view cached to minimize RAM footprint.
        UserControl view;
        if (string.Equals(section, "PerKey", StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.EnsurePerKeyEditorInitialized();
            view = new PerKeyView();
            if (_isEnergySaverActive)
                _pageCache.Clear();
        }
        else if (!_pageCache.TryGetValue(section, out view!))
        {
            if (_isEnergySaverActive)
                _pageCache.Clear();

            view = section switch
            {
                "Lighting"    => new LightingView(),
                "WindowsSync" => new WindowsSyncView(),
                "Automation"  => new AutomationView(),
                "Profiles"    => new ProfilesView(),
                "Settings"    => new SettingsView(),
                _             => new HomeView()
            };
            _pageCache[section] = view;
        }
        else if (_isEnergySaverActive && _pageCache.Count > 1)
        {
            TrimInactivePageCache();
        }

        PageHost.Content = view;
        SmoothScrollBehavior.ResetOverscroll(MainScrollViewer);
        MainScrollViewer.ScrollToVerticalOffset(0);
        if (animate)
            PlayPageEntranceTransition();
    }

    private void PlayPageEntranceTransition()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation(10, 0, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = ease
        };
        var fade = new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = ease
        };

        PageSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
        PageHost.BeginAnimation(OpacityProperty, fade);
    }
}
