using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using RK84Lighting.App.Controls;
using RK84Lighting.App.Services;
using RK84Lighting.App.ViewModels;
using RK84Lighting.Core.Storage;
using Wpf.Ui.Controls;
using MediaColor = System.Windows.Media.Color;

namespace RK84Lighting.App.Views;

public partial class UpdateDialog : FluentWindow
{
    private static readonly SolidColorBrush DarkFallbackBrush = CreateFrozenBrush(32, 32, 32);
    private static readonly SolidColorBrush LightFallbackBrush = CreateFrozenBrush(243, 243, 243);

    private readonly MainViewModel _viewModel;
    private bool _currentIsDark = true;
    private AppBackdropPreference _currentBackdrop = AppBackdropPreference.Mica;
    private bool _wasSkipped;

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public UpdateDialog(MainViewModel viewModel, bool isDark, AppBackdropPreference backdrop)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _currentIsDark = isDark;
        _currentBackdrop = backdrop;
        DataContext = viewModel;

        // Pre-configure native backdrop before OnSourceInitialized so FluentWindow initializes without an opaque flash
        ApplyPreSourceBackdrop(isDark, backdrop);

        var touchEnabled = NativeWindowHelper.IsWindowsTouchIndicatorEnabled();
        Stylus.SetIsTapFeedbackEnabled(this, touchEnabled);
        Stylus.SetIsTouchFeedbackEnabled(this, touchEnabled);
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);

        RenderReleaseNotes();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private static AppBackdropPreference ResolveDialogBackdrop(AppBackdropPreference ownerBackdrop)
    {
        // Native Windows 11 transient dialogs/flyouts use DWMSBT_TRANSIENTWINDOW (Acrylic) so the anchored
        // dialog naturally blurs MainWindow behind it when transparency is active; fall back cleanly to Solid
        // whenever Solid, Energy Saver, Transparency Off, or High Contrast is active.
        if (SystemParameters.HighContrast || ownerBackdrop == AppBackdropPreference.None)
            return AppBackdropPreference.None;

        return AppBackdropPreference.Acrylic;
    }

    private void ApplyPreSourceBackdrop(bool isDark, AppBackdropPreference ownerBackdrop)
    {
        var effectiveBackdrop = ResolveDialogBackdrop(ownerBackdrop);
        if (SystemParameters.HighContrast)
        {
            BackdropFallbackLayer.Opacity = 0.0;
            BackdropFallbackLayer.Background = null;
            ClearValue(BackgroundProperty);
            WindowBackdropType = WindowBackdropType.None;
            return;
        }

        Background = Brushes.Transparent;
        BackdropFallbackLayer.Background = isDark ? DarkFallbackBrush : LightFallbackBrush;
        BackdropFallbackLayer.Opacity = effectiveBackdrop == AppBackdropPreference.None ? 1.0 : 0.0;
        WindowBackdropType = effectiveBackdrop == AppBackdropPreference.Acrylic
            ? WindowBackdropType.Acrylic
            : WindowBackdropType.None;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeWindowHelper.ApplyTouchFeedbackSetting(hwnd, NativeWindowHelper.IsWindowsTouchIndicatorEnabled());
            if (HwndSource.FromHwnd(hwnd) is HwndSource hwndSource)
                CooperativeTouchMouseService.Attach(hwndSource);
        }

        ApplyNativeAppearance(_currentIsDark, _currentBackdrop);
    }

    public void ApplyNativeAppearance(bool isDark, AppBackdropPreference backdrop)
    {
        _currentIsDark = isDark;
        _currentBackdrop = backdrop;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (SystemParameters.HighContrast)
        {
            BackdropFallbackLayer.Opacity = 0.0;
            BackdropFallbackLayer.Background = null;
            ClearValue(BackgroundProperty);
            WindowBackdropType = WindowBackdropType.None;
            if (hwnd != IntPtr.Zero)
                NativeWindowHelper.ApplyNativeBackdropAndTransitions(hwnd, isDark, AppBackdropPreference.None);
            return;
        }

        var effectiveBackdrop = ResolveDialogBackdrop(backdrop);

        Background = Brushes.Transparent;
        BackdropFallbackLayer.Background = isDark ? DarkFallbackBrush : LightFallbackBrush;
        BackdropFallbackLayer.Opacity = effectiveBackdrop == AppBackdropPreference.None ? 1.0 : 0.0;

        WindowBackdropType = effectiveBackdrop == AppBackdropPreference.Acrylic
            ? WindowBackdropType.Acrylic
            : WindowBackdropType.None;

        if (hwnd != IntPtr.Zero)
        {
            if (effectiveBackdrop != AppBackdropPreference.None)
            {
                // Ensure the WPF HWND composition target is transparent and DWM glass extends across the
                // entire client area so Windows 11 renders the hardware Acrylic backdrop even on ResizeMode=NoResize.
                if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is HwndTarget target)
                    target.BackgroundColor = Colors.Transparent;
                NativeWindowHelper.ExtendGlassFrameIntoClientArea(hwnd);
            }

            NativeWindowHelper.ApplyNativeBackdropAndTransitions(hwnd, isDark, effectiveBackdrop);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.AvailableRelease))
            RenderReleaseNotes();
    }

    private void RenderReleaseNotes()
    {
        MarkdownNotesRenderer.Populate(ReleaseNotesContainer, _viewModel.AvailableRelease?.ReleaseNotesMarkdown);
    }

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsUpdateDownloadActive) return;
        _wasSkipped = true;
        _viewModel.SkipUpdateVersionCommand.Execute(null);
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.IsUpdateDownloadActive)
            _viewModel.DismissUpdateBannerCommand.Execute(null);
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Cancel any active download cleanly if the user closes the window via the title bar X button
        if (_viewModel.IsUpdateDownloadActive && _viewModel.CanCancelUpdateDownload)
            _viewModel.CancelUpdateDownloadCommand.Execute(null);
        else if (!_wasSkipped && _viewModel.ShowUpdateBanner)
            _viewModel.DismissUpdateBannerCommand.Execute(null);

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnClosed(e);
    }
}
