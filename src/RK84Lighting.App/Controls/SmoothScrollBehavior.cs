using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace RK84Lighting.App.Controls;

/// <summary>
/// Lightweight native-friendly scrolling behavior for WPF ScrollViewer:
/// - Touchscreen: uses WPF's native PanningMode="VerticalOnly" manipulation + inertia with zero custom touch code.
/// - Precision Touchpad: detects high-resolution non-120 deltas and applies 1:1 native scrolling without laggy double-smoothing.
/// - Discrete Mouse Wheel: applies crisp, low-CPU eased scrolling (respecting Windows reduced-motion).
/// - Yields cleanly to open ComboBox popups and nested ScrollViewers.
/// </summary>
public static class SmoothScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(SmoothScrollBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static readonly Dictionary<ScrollViewer, SmoothScrollerState> States = new();

    private sealed class SmoothScrollerState
    {
        public double TargetOffset;
        public double CurrentOffset;
        public bool IsAnimating;
        public long LastRenderTick;
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer sv) return;

        if ((bool)e.NewValue)
        {
            // Enable native Windows 11 single-finger touchscreen panning & inertia
            sv.PanningMode = PanningMode.VerticalOnly;
            sv.PanningDeceleration = 0.0012;
            sv.PanningRatio = 1.0;

            States[sv] = new SmoothScrollerState();
            sv.PreviewMouseWheel += OnPreviewMouseWheel;
            sv.ManipulationStarted += OnManipulationStarted;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.ManipulationStarted -= OnManipulationStarted;
            sv.Unloaded -= OnUnloaded;
            StopAnimation(sv);
            States.Remove(sv);
        }
    }

    private static void OnManipulationStarted(object? sender, ManipulationStartedEventArgs e)
    {
        // Stop any active mouse-wheel lerp immediately so native touch panning takes over cleanly
        if (sender is ScrollViewer sv)
            StopAnimation(sv);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is ScrollViewer sv)
            StopAnimation(sv);
    }

    private static bool ShouldYieldToInnerControl(DependencyObject? source, ScrollViewer outer)
    {
        if (Mouse.Captured is ComboBox { IsDropDownOpen: true } or Popup)
            return true;

        var current = source;
        while (current is not null && !ReferenceEquals(current, outer))
        {
            if (current is ComboBoxItem or Popup)
                return true;

            if (current is ComboBox { IsDropDownOpen: true })
                return true;

            if (current is ScrollViewer inner && inner.ScrollableHeight > 0)
                return true;

            var parent = current is Visual ? VisualTreeHelper.GetParent(current) : null;
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        if (ShouldYieldToInnerControl(e.OriginalSource as DependencyObject, sv))
            return;

        // Windows 11 Precision Touchpads emit high-frequency fractional deltas (not multiples of 120)
        // with native OS inertia — apply 1:1 directly so touchpad scrolling feels crisp and native.
        var isPrecisionTouchpad = Math.Abs(e.Delta) % 120 != 0;
        if (isPrecisionTouchpad || !SystemParameters.ClientAreaAnimation)
        {
            StopAnimation(sv);
            var next = Math.Clamp(sv.VerticalOffset - e.Delta * 0.55, 0, sv.ScrollableHeight);
            sv.ScrollToVerticalOffset(next);
            e.Handled = true;
            return;
        }

        e.Handled = true;

        if (!state.IsAnimating)
        {
            state.CurrentOffset = sv.VerticalOffset;
            state.TargetOffset = sv.VerticalOffset;
        }

        var step = -e.Delta * 0.65;
        state.TargetOffset = Math.Clamp(state.TargetOffset + step, 0, sv.ScrollableHeight);

        if (!state.IsAnimating)
        {
            state.IsAnimating = true;
            state.LastRenderTick = Environment.TickCount64;
            CompositionTarget.Rendering += OnRender;
        }

        void OnRender(object? s, EventArgs args)
        {
            if (!state.IsAnimating || !sv.IsLoaded)
            {
                CompositionTarget.Rendering -= OnRender;
                state.IsAnimating = false;
                return;
            }

            var now = Environment.TickCount64;
            var dt = Math.Clamp((now - state.LastRenderTick) / 1000.0, 0.001, 0.05);
            state.LastRenderTick = now;

            var alpha = 1.0 - Math.Exp(-16.0 * dt);
            state.CurrentOffset += (state.TargetOffset - state.CurrentOffset) * alpha;

            if (Math.Abs(state.TargetOffset - state.CurrentOffset) < 0.35)
            {
                state.CurrentOffset = state.TargetOffset;
                sv.ScrollToVerticalOffset(state.CurrentOffset);
                state.IsAnimating = false;
                CompositionTarget.Rendering -= OnRender;
            }
            else
            {
                sv.ScrollToVerticalOffset(state.CurrentOffset);
            }
        }
    }

    private static void StopAnimation(ScrollViewer sv)
    {
        if (States.TryGetValue(sv, out var state))
            state.IsAnimating = false;
    }
}
