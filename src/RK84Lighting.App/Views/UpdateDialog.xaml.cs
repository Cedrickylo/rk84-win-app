using System.ComponentModel;
using System.Windows;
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

        RenderReleaseNotes();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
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

        Background = Brushes.Transparent;
        BackdropFallbackLayer.Background = isDark ? DarkFallbackBrush : LightFallbackBrush;
        BackdropFallbackLayer.Opacity = backdrop == AppBackdropPreference.None ? 1.0 : 0.0;

        WindowBackdropType = backdrop switch
        {
            AppBackdropPreference.Mica    => WindowBackdropType.Mica,
            AppBackdropPreference.MicaAlt => WindowBackdropType.Tabbed,
            AppBackdropPreference.Acrylic => WindowBackdropType.Acrylic,
            _                             => WindowBackdropType.None
        };

        if (hwnd != IntPtr.Zero)
            NativeWindowHelper.ApplyNativeBackdropAndTransitions(hwnd, isDark, backdrop);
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
        _viewModel.SkipUpdateVersionCommand.Execute(null);
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        // Cancel any active download cleanly if the user closes the window via the title bar X button
        if (_viewModel.IsUpdateDownloadActive && _viewModel.CanCancelUpdateDownload)
            _viewModel.CancelUpdateDownloadCommand.Execute(null);

        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        base.OnClosed(e);
    }
}
