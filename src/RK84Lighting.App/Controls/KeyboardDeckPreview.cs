using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using RK84Lighting.App.ViewModels;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace RK84Lighting.App.Controls;

/// <summary>
/// Ultra-lightweight single-element GPU-drawn 84-key RK84 live preview with cached DirectWrite text layouts.
/// </summary>
public sealed class KeyboardDeckPreview : FrameworkElement
{
    private const double LogicalWidth = 864.0;
    private const double LogicalHeight = 340.0;
    private const double UnitSize = 52.0;
    private const double KeyGap = 4.0;
    private const double DeckPad = 16.0;

    private static readonly SolidColorBrush OuterFill = Freeze(new SolidColorBrush(MediaColor.FromRgb(21, 23, 28)));
    private static readonly Pen OuterPen = FreezePen(MediaColor.FromRgb(41, 45, 54), 1.0);
    private static readonly SolidColorBrush PlateFill = Freeze(new SolidColorBrush(MediaColor.FromRgb(14, 16, 20)));
    private static readonly Pen PlatePen = FreezePen(MediaColor.FromRgb(31, 34, 42), 1.0);
    private static readonly SolidColorBrush OffKeyFill = Freeze(new SolidColorBrush(MediaColor.FromRgb(28, 31, 38)));
    private static readonly Pen OffKeyPen = FreezePen(MediaColor.FromRgb(44, 48, 58), 1.0);
    private static readonly SolidColorBrush OffLedFill = Freeze(new SolidColorBrush(MediaColor.FromRgb(38, 42, 52)));
    private static readonly SolidColorBrush OffTextBrush = Freeze(new SolidColorBrush(MediaColor.FromRgb(126, 134, 150)));
    private static readonly Typeface LegendTypeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);

    private readonly List<(KeyCapViewModel Key, PropertyChangedEventHandler Handler)> _subs = new();
    private readonly Dictionary<(string Label, bool Lit), FormattedText> _textCache = new();
    private double _cachedDpi = -1;
    private bool _renderPending;

    public static readonly DependencyProperty KeyCapsProperty = DependencyProperty.Register(
        nameof(KeyCaps),
        typeof(ObservableCollection<KeyCapViewModel>),
        typeof(KeyboardDeckPreview),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnKeyCapsChanged));

    public ObservableCollection<KeyCapViewModel>? KeyCaps
    {
        get => (ObservableCollection<KeyCapViewModel>?)GetValue(KeyCapsProperty);
        set => SetValue(KeyCapsProperty, value);
    }

    public KeyboardDeckPreview()
    {
        SnapsToDevicePixels = true;
        Loaded += (_, _) => AttachSubscriptions();
        Unloaded += (_, _) => DetachSubscriptions();
    }

    private static SolidColorBrush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
    private static Pen FreezePen(MediaColor c, double thickness)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        var p = new Pen(b, thickness);
        p.Freeze();
        return p;
    }

    private static void OnKeyCapsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is KeyboardDeckPreview preview)
        {
            preview.AttachSubscriptions();
            preview.InvalidateVisual();
        }
    }

    private void AttachSubscriptions()
    {
        DetachSubscriptions();
        if (KeyCaps is null) return;

        foreach (var kc in KeyCaps)
        {
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (args.PropertyName == nameof(KeyCapViewModel.Color))
                    ScheduleRedraw();
            };
            kc.PropertyChanged += handler;
            _subs.Add((kc, handler));
        }
    }

    private void DetachSubscriptions()
    {
        foreach (var (key, handler) in _subs)
            key.PropertyChanged -= handler;
        _subs.Clear();
    }

    private void ScheduleRedraw()
    {
        if (_renderPending) return;
        _renderPending = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, () =>
        {
            _renderPending = false;
            InvalidateVisual();
        });
    }

    private FormattedText GetCachedText(string label, bool lit, double dpi)
    {
        if (Math.Abs(_cachedDpi - dpi) > 0.01)
        {
            _textCache.Clear();
            _cachedDpi = dpi;
        }

        var key = (label, lit);
        if (!_textCache.TryGetValue(key, out var ft))
        {
            var fontSize = label.Length > 3 ? 10.0 : 11.5;
            ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                LegendTypeface,
                fontSize,
                lit ? MediaBrushes.White : OffTextBrush,
                dpi);
            _textCache[key] = ft;
        }

        return ft;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? LogicalWidth : availableSize.Width;
        var h = w * (LogicalHeight / LogicalWidth);
        return new Size(w, Math.Min(h, double.IsInfinity(availableSize.Height) ? h : availableSize.Height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        var scale = Math.Min(ActualWidth / LogicalWidth, ActualHeight / LogicalHeight);
        var offsetX = (ActualWidth - LogicalWidth * scale) / 2.0;
        var offsetY = (ActualHeight - LogicalHeight * scale) / 2.0;

        dc.PushTransform(new TranslateTransform(offsetX, offsetY));
        dc.PushTransform(new ScaleTransform(scale, scale));

        dc.DrawRoundedRectangle(OuterFill, OuterPen, new Rect(0, 0, LogicalWidth, LogicalHeight), 12, 12);
        dc.DrawRoundedRectangle(PlateFill, PlatePen, new Rect(10, 10, LogicalWidth - 20, LogicalHeight - 20), 8, 8);

        var caps = KeyCaps;
        if (caps is not null)
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

            // Reuse brushes within a single frame when keys share the same color (e.g. Steady/Windows Sync = 1 brush instead of 84!)
            Dictionary<uint, (SolidColorBrush Bg, Pen Pen, SolidColorBrush Led)>? frameCache = null;

            foreach (var kc in caps)
            {
                var x = DeckPad + kc.X * UnitSize;
                var y = DeckPad + kc.Row * UnitSize;
                var w = kc.Width * UnitSize - KeyGap;
                var h = UnitSize - KeyGap;
                var rect = new Rect(x, y, w, h);

                Brush keyBg;
                Pen keyPen;
                Brush ledBrush;

                if (kc.IsLit)
                {
                    var c = kc.Color;
                    var packed = ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
                    frameCache ??= new Dictionary<uint, (SolidColorBrush, Pen, SolidColorBrush)>(8);
                    if (!frameCache.TryGetValue(packed, out var entry))
                    {
                        var bg = Freeze(new SolidColorBrush(MediaColor.FromRgb(
                            (byte)Math.Clamp(26 + c.R / 8, 26, 72),
                            (byte)Math.Clamp(28 + c.G / 8, 28, 74),
                            (byte)Math.Clamp(34 + c.B / 8, 34, 80))));
                        var pen = FreezePen(MediaColor.FromArgb(190, c.R, c.G, c.B), 1.0);
                        var led = Freeze(new SolidColorBrush(MediaColor.FromRgb(c.R, c.G, c.B)));
                        entry = (bg, pen, led);
                        frameCache[packed] = entry;
                    }

                    keyBg = entry.Bg;
                    keyPen = entry.Pen;
                    ledBrush = entry.Led;
                }
                else
                {
                    keyBg = OffKeyFill;
                    keyPen = OffKeyPen;
                    ledBrush = OffLedFill;
                }

                dc.DrawRoundedRectangle(keyBg, keyPen, rect, 6, 6);
                dc.DrawRoundedRectangle(ledBrush, null, new Rect(x + 7, y + h - 7, Math.Max(4, w - 14), 3), 1.5, 1.5);

                var ft = GetCachedText(kc.Label, kc.IsLit, dpi);
                var tx = x + (w - ft.Width) / 2.0;
                var ty = y + (h - 5 - ft.Height) / 2.0;
                dc.DrawText(ft, new Point(tx, ty));
            }
        }

        dc.Pop();
        dc.Pop();
    }
}
