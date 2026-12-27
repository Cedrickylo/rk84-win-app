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
using Wpf.Ui.Controls;
using MediaColor = System.Windows.Media.Color;

namespace RK84Lighting.App;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private readonly Dictionary<string, UserControl> _pageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _postOpenGcTimer;
    private HwndSource? _hwndSource;
    private bool _switchingNav;
    private bool _pillInitialized;
    private string _currentSection = "Home";
    private bool _currentIsDark = true;
    private bool _currentUseMica = true;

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

        SelectAndMountInitialSection(_currentSection);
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

    public void ApplyNativeAppearance(bool isDark, bool useMica)
    {
        _currentIsDark = isDark;
        _currentUseMica = useMica;
        WindowBackdropType = useMica ? WindowBackdropType.Mica : WindowBackdropType.None;

        Background = useMica
            ? Brushes.Transparent
            : new SolidColorBrush(isDark ? MediaColor.FromRgb(32, 32, 32) : MediaColor.FromRgb(243, 243, 243));

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            NativeWindowHelper.ApplyNativeBackdropAndTransitions(hwnd, isDark, useMica);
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
        NativeWindowHelper.ApplyNativeBackdropAndTransitions(hwnd, _currentIsDark, _currentUseMica);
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

    protected override void OnClosed(EventArgs e)
    {
        _postOpenGcTimer.Stop();
        _viewModel.NavigateRequested -= NavigateToSection;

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
        UserControl view;
        if (string.Equals(section, "PerKey", StringComparison.OrdinalIgnoreCase))
        {
            _viewModel.EnsurePerKeyEditorInitialized();
            view = new PerKeyView();
        }
        else if (!_pageCache.TryGetValue(section, out view!))
        {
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
