using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RK84Lighting.App.ViewModels;
using RK84Lighting.App.Views;
using Wpf.Ui.Controls;

namespace RK84Lighting.App;

public partial class MainWindow : FluentWindow
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _trayTrimTimer;
    private bool _allowClose;
    private bool _switchingNav;
    private string _currentSection = "Home";

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        _viewModel.NavigateRequested += NavigateToSection;

        _trayTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _trayTrimTimer.Tick += (_, _) =>
        {
            _trayTrimTimer.Stop();
            if (!IsVisible)
                TrimBackgroundMemory();
        };

        // Mount initial Home page lazily
        MountSection("Home", animate: false);
    }

    public void AllowClose() => _allowClose = true;

    public void PrepareForShow()
    {
        _trayTrimTimer.Stop();
        _viewModel.SetWindowVisible(true);
        if (PageHost.Content is null)
            MountSection(_currentSection, animate: false);
    }

    public void HideToTray()
    {
        Hide();
        // Unmount the active WPF visual tree while hidden so tray mode uses minimal RAM
        PageHost.Content = null;
        _viewModel.SetWindowVisible(false);
        _trayTrimTimer.Stop();
        _trayTrimTimer.Start();
    }

    public void TrimInitialMinimized()
    {
        PageHost.Content = null;
        _viewModel.SetWindowVisible(false);
        _trayTrimTimer.Stop();
        _trayTrimTimer.Start();
    }

    private static void TrimBackgroundMemory()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            using var proc = Process.GetCurrentProcess();
            K32EmptyWorkingSet(proc.Handle);
        }
        catch
        {
            // Safe fallback if OS rejects working-set trim
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose && _viewModel.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        _trayTrimTimer.Stop();
        base.OnClosing(e);
    }

    public void NavigateToSection(string section)
    {
        if (PageHost is null) return;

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

            MountSection(section, animate: true);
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
        }
        finally
        {
            _switchingNav = false;
        }
    }

    private void MountSection(string section, bool animate)
    {
        if (PageHost is null) return;
        _currentSection = section;

        // Only keep the active view mounted in memory
        PageHost.Content = section switch
        {
            "Lighting"    => new LightingView(),
            "PerKey"      => new PerKeyView(),
            "WindowsSync" => new WindowsSyncView(),
            "Automation"  => new AutomationView(),
            "Profiles"    => new ProfilesView(),
            "Settings"    => new SettingsView(),
            _             => new HomeView()
        };

        MainScrollViewer.ScrollToVerticalOffset(0);
        if (animate)
            PlayPageEntranceTransition();
    }

    private void PlayPageEntranceTransition()
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = ease
        };
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = ease
        };

        PageSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
        PageHost.BeginAnimation(OpacityProperty, fade);
    }
}
