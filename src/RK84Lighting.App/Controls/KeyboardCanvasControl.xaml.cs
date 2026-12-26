using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RK84Lighting.App.ViewModels;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace RK84Lighting.App.Controls;

public partial class KeyboardCanvasControl : UserControl
{
    private const double UnitSize = 52.0;
    private const double KeyGap = 4.0;

    private static readonly SolidColorBrush OffBgBrush = CreateFrozenBrush(28, 31, 38);
    private static readonly SolidColorBrush OffBorderBrush = CreateFrozenBrush(44, 48, 58);
    private static readonly SolidColorBrush OffLedBrush = CreateFrozenBrush(38, 42, 52);
    private static readonly SolidColorBrush OffLegendBrush = CreateFrozenBrush(126, 134, 150);

    private readonly List<(KeyCapViewModel Key, PropertyChangedEventHandler Handler)> _subscriptions = new();
    private bool _isDragging;

    public static readonly DependencyProperty KeyCapsProperty = DependencyProperty.Register(
        nameof(KeyCaps),
        typeof(ObservableCollection<KeyCapViewModel>),
        typeof(KeyboardCanvasControl),
        new PropertyMetadata(null, OnKeyCapsChanged));

    public static readonly DependencyProperty IsInteractiveProperty = DependencyProperty.Register(
        nameof(IsInteractive),
        typeof(bool),
        typeof(KeyboardCanvasControl),
        new PropertyMetadata(true, OnKeyCapsChanged));

    public ObservableCollection<KeyCapViewModel>? KeyCaps
    {
        get => (ObservableCollection<KeyCapViewModel>?)GetValue(KeyCapsProperty);
        set => SetValue(KeyCapsProperty, value);
    }

    public bool IsInteractive
    {
        get => (bool)GetValue(IsInteractiveProperty);
        set => SetValue(IsInteractiveProperty, value);
    }

    public event Action<KeyCapViewModel>? KeyInteracted;

    public KeyboardCanvasControl()
    {
        InitializeComponent();
        Unloaded += OnControlUnloaded;
        Loaded += OnControlLoaded;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(MediaColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (KeyCanvas.Children.Count == 0 && KeyCaps is not null)
            RebuildCanvas();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        ClearSubscriptions();
        KeyCanvas.Children.Clear();
    }

    private void ClearSubscriptions()
    {
        foreach (var (key, handler) in _subscriptions)
            key.PropertyChanged -= handler;
        _subscriptions.Clear();
    }

    private static void OnKeyCapsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is KeyboardCanvasControl ctrl)
            ctrl.RebuildCanvas();
    }

    private void RebuildCanvas()
    {
        ClearSubscriptions();
        KeyCanvas.Children.Clear();
        if (KeyCaps is null) return;

        var interactive = IsInteractive;

        foreach (var kc in KeyCaps)
        {
            var left = kc.X * UnitSize + 4;
            var top = kc.Row * UnitSize + 4;
            var width = kc.Width * UnitSize - KeyGap;
            var height = UnitSize - KeyGap;

            // Allocate 3 mutable brushes once per keycap and mutate .Color in place (zero GC churn)
            var dynBg = new SolidColorBrush();
            var dynBorder = new SolidColorBrush();
            var dynLed = new SolidColorBrush();

            var ledStrip = new Border
            {
                Height = 3,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(7, 0, 7, 4),
                IsHitTestVisible = false
            };

            var legend = new TextBlock
            {
                Text = kc.Label,
                FontSize = kc.Label.Length > 3 ? 10 : 11.5,
                FontWeight = FontWeights.Medium,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 5),
                IsHitTestVisible = false
            };

            var innerGrid = new Grid();
            innerGrid.Children.Add(legend);
            innerGrid.Children.Add(ledStrip);

            var keyBorder = new Border
            {
                Width = width,
                Height = height,
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Cursor = interactive ? Cursors.Hand : Cursors.Arrow,
                Child = innerGrid,
                ToolTip = interactive ? $"{kc.Label} (index {kc.BufferIndex})" : kc.Label
            };

            void ApplyVisuals()
            {
                var c = kc.Color;
                if (kc.IsLit)
                {
                    dynBg.Color = MediaColor.FromRgb(
                        (byte)Math.Clamp(26 + c.R / 8, 26, 72),
                        (byte)Math.Clamp(28 + c.G / 8, 28, 74),
                        (byte)Math.Clamp(34 + c.B / 8, 34, 80));
                    dynBorder.Color = MediaColor.FromArgb(190, c.R, c.G, c.B);
                    dynLed.Color = MediaColor.FromRgb(c.R, c.G, c.B);

                    if (!ReferenceEquals(keyBorder.Background, dynBg)) keyBorder.Background = dynBg;
                    if (!ReferenceEquals(keyBorder.BorderBrush, dynBorder)) keyBorder.BorderBrush = dynBorder;
                    if (!ReferenceEquals(ledStrip.Background, dynLed)) ledStrip.Background = dynLed;
                    legend.Foreground = MediaBrushes.White;
                }
                else
                {
                    keyBorder.Background = OffBgBrush;
                    keyBorder.BorderBrush = OffBorderBrush;
                    ledStrip.Background = OffLedBrush;
                    legend.Foreground = OffLegendBrush;
                }
            }

            ApplyVisuals();

            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName == nameof(KeyCapViewModel.Color))
                    Dispatcher.Invoke(ApplyVisuals);
            };
            kc.PropertyChanged += handler;
            _subscriptions.Add((kc, handler));

            if (interactive)
            {
                keyBorder.MouseLeftButtonDown += (_, args) =>
                {
                    _isDragging = true;
                    KeyInteracted?.Invoke(kc);
                    args.Handled = true;
                };

                keyBorder.MouseEnter += (_, _) =>
                {
                    if (_isDragging && Mouse.LeftButton == MouseButtonState.Pressed)
                        KeyInteracted?.Invoke(kc);
                    else
                        keyBorder.Opacity = 0.86;
                };

                keyBorder.MouseLeave += (_, _) => keyBorder.Opacity = 1.0;
            }

            Canvas.SetLeft(keyBorder, left);
            Canvas.SetTop(keyBorder, top);
            KeyCanvas.Children.Add(keyBorder);
        }
    }

    private void KeyCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _isDragging = false;
    private void KeyCanvas_MouseLeave(object sender, MouseEventArgs e) => _isDragging = false;
}
