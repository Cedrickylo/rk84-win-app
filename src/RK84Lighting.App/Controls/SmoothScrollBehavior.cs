using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace RK84Lighting.App.Controls;

/// <summary>
/// Modern Windows 11 / WinUI 3-style scrolling behavior for WPF ScrollViewer:
/// - Touchscreen: uses WPF's native WM_POINTER PanningMode="VerticalOnly" + inertia,
///   completely suppresses legacy Win7 window-bouncing boundary feedback (HwndPanningFeedback),
///   and replaces it with smooth, strictly-clipped in-content elastic rubber-band overscroll.
/// - Precision Touchpad: detects high-resolution non-120 deltas and applies 1:1 native scrolling without laggy double-smoothing.
/// - Discrete Mouse Wheel: applies crisp, low-CPU eased scrolling (respecting Windows reduced-motion).
/// - Yields cleanly to open ComboBox popups, direct-drag controls (Sliders/Per-Key canvas), and nested ScrollViewers.
/// </summary>
public static class SmoothScrollBehavior
{
    private const double MaxOverscrollVisual = 38.0;
    private const double OverscrollResistance = 2.2;
    private const double OverscrollDampingDivisor = MaxOverscrollVisual * OverscrollResistance;
    private const double MaxInertialBounceVisual = 14.0;

    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(SmoothScrollBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static readonly ConditionalWeakTable<ScrollViewer, SmoothScrollerState> States = new();

    private static readonly EventHandler<ManipulationStartedEventArgs> ManipulationStartedHandler = OnManipulationStarted;
    private static readonly EventHandler<ManipulationDeltaEventArgs> ManipulationDeltaHandler = OnManipulationDelta;
    private static readonly EventHandler<ManipulationInertiaStartingEventArgs> ManipulationInertiaStartingHandler = OnManipulationInertiaStarting;
    private static readonly EventHandler<ManipulationBoundaryFeedbackEventArgs> ManipulationBoundaryFeedbackHandler = OnManipulationBoundaryFeedback;
    private static readonly EventHandler<ManipulationCompletedEventArgs> ManipulationCompletedHandler = OnManipulationCompleted;

    private sealed class SmoothScrollerState
    {
        public double TargetOffset;
        public double CurrentOffset;
        public bool IsAnimating;
        public long LastRenderTick;

        // Modern in-content touch overscroll state
        public UIElement? OverscrollTarget;
        public TranslateTransform? OverscrollTransform;
        public double LastOverpanY;
        public double LastVelocityY;
        public bool IsInertial;
        public bool InertialBounceTriggered;
        public bool IsOverscrollAnimating;
        public int OverscrollAnimToken;
    }

    public static void ResetOverscroll(ScrollViewer? sv)
    {
        if (sv is not null && States.TryGetValue(sv, out var state))
            ResetOverscrollImmediate(state);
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

            States.Remove(sv);
            States.Add(sv, new SmoothScrollerState());

            sv.PreviewMouseWheel += OnPreviewMouseWheel;
            sv.PreviewTouchDown += OnPreviewTouchDown;
            sv.AddHandler(UIElement.ManipulationStartedEvent, ManipulationStartedHandler, handledEventsToo: true);
            sv.AddHandler(UIElement.ManipulationDeltaEvent, ManipulationDeltaHandler, handledEventsToo: true);
            sv.AddHandler(UIElement.ManipulationInertiaStartingEvent, ManipulationInertiaStartingHandler, handledEventsToo: true);
            sv.AddHandler(UIElement.ManipulationBoundaryFeedbackEvent, ManipulationBoundaryFeedbackHandler, handledEventsToo: true);
            sv.AddHandler(UIElement.ManipulationCompletedEvent, ManipulationCompletedHandler, handledEventsToo: true);
            sv.ScrollChanged += OnScrollChanged;
            sv.Unloaded += OnUnloaded;
        }
        else
        {
            sv.PreviewMouseWheel -= OnPreviewMouseWheel;
            sv.PreviewTouchDown -= OnPreviewTouchDown;
            sv.RemoveHandler(UIElement.ManipulationStartedEvent, ManipulationStartedHandler);
            sv.RemoveHandler(UIElement.ManipulationDeltaEvent, ManipulationDeltaHandler);
            sv.RemoveHandler(UIElement.ManipulationInertiaStartingEvent, ManipulationInertiaStartingHandler);
            sv.RemoveHandler(UIElement.ManipulationBoundaryFeedbackEvent, ManipulationBoundaryFeedbackHandler);
            sv.RemoveHandler(UIElement.ManipulationCompletedEvent, ManipulationCompletedHandler);
            sv.ScrollChanged -= OnScrollChanged;
            sv.Unloaded -= OnUnloaded;

            StopAnimation(sv);
            if (States.TryGetValue(sv, out var state))
                ResetOverscrollImmediate(state);
            States.Remove(sv);
        }
    }

    private static void OnPreviewTouchDown(object? sender, TouchEventArgs e)
    {
        // Let direct-drag controls (Sliders, ScrollBar thumbs, interactive Per-Key keyboard canvas)
        // receive immediate touch drag input instead of being captured by ScrollViewer vertical panning.
        if (IsDirectTouchDragControl(e.OriginalSource as DependencyObject))
            e.Handled = true;
    }

    private static bool IsDirectTouchDragControl(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is Slider or Thumb or ScrollBar)
                return true;

            if (current is KeyboardCanvasControl { IsInteractive: true })
                return true;

            var parent = current is Visual ? VisualTreeHelper.GetParent(current) : null;
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private static void OnManipulationStarted(object? sender, ManipulationStartedEventArgs e)
    {
        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        if (!ReferenceEquals(e.ManipulationContainer, sv))
            return;

        // Stop any active mouse-wheel lerp immediately so native touch panning takes over cleanly
        StopAnimation(sv);
        state.IsInertial = false;
        state.InertialBounceTriggered = false;
        state.LastVelocityY = 0;
        state.LastOverpanY = 0;
    }

    private static void OnManipulationDelta(object? sender, ManipulationDeltaEventArgs e)
    {
        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        if (!ReferenceEquals(e.ManipulationContainer, sv))
            return;

        state.LastVelocityY = e.Velocities.LinearVelocity.Y;

        if (e.IsInertial)
        {
            state.IsInertial = true;
            if (state.InertialBounceTriggered)
                e.Complete();
            return;
        }

        // Defensive guard: if ScrollViewer scrolled away from a previously overscrolled boundary,
        // ensure visual overscroll is cleared even if a zero-feedback event was skipped.
        if (Math.Abs(state.LastOverpanY) > 0.1 &&
            ((state.LastOverpanY > 0 && sv.VerticalOffset > 0.5) ||
             (state.LastOverpanY < 0 && sv.VerticalOffset < sv.ScrollableHeight - 0.5)))
        {
            state.LastOverpanY = 0;
            SetVisualOverscroll(sv, state, 0.0);
        }
    }

    private static void OnManipulationInertiaStarting(object? sender, ManipulationInertiaStartingEventArgs e)
    {
        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        if (!ReferenceEquals(e.ManipulationContainer, sv))
            return;

        state.IsInertial = true;
        state.LastVelocityY = e.InitialVelocities.LinearVelocity.Y;

        var currentVisualY = state.OverscrollTransform?.Y ?? 0.0;
        if (Math.Abs(state.LastOverpanY) > 0.25 || Math.Abs(currentVisualY) > 0.25)
        {
            // If user lifted finger while holding past the boundary (or flicked further into the wall),
            // stop dead inertia immediately and spring the content smoothly back to rest.
            if (state.LastOverpanY * e.InitialVelocities.LinearVelocity.Y >= -0.05)
                e.TranslationBehavior.InitialVelocity = new Vector(0, 0);

            state.LastOverpanY = 0;
            state.InertialBounceTriggered = true;
            SpringBackOverscroll(sv, state);
        }
    }

    private static void OnManipulationBoundaryFeedback(object? sender, ManipulationBoundaryFeedbackEventArgs e)
    {
        // Always consume boundary feedback so WPF never invokes legacy Win7 HwndPanningFeedback
        // (BeginPanningFeedback / UpdatePanningFeedback) which physically moves the OS window frame.
        e.Handled = true;

        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        if (!ReferenceEquals(e.ManipulationContainer, sv))
            return;

        // On non-scrollable pages or when Windows Animation Effects are disabled, stop cleanly at the edge
        if (sv.ScrollableHeight <= 0.5 || !SystemParameters.ClientAreaAnimation)
        {
            ResetOverscrollImmediate(state);
            return;
        }

        var totalOverpanY = e.BoundaryFeedback.Translation.Y;

        if (state.IsInertial)
        {
            if (!state.InertialBounceTriggered && Math.Abs(totalOverpanY) > 0.25)
            {
                state.InertialBounceTriggered = true;
                var speed = Math.Abs(state.LastVelocityY);
                if (speed > 0.25)
                {
                    var peak = Math.Sign(totalOverpanY) * Math.Clamp(speed * 7.5, 3.5, MaxInertialBounceVisual);
                    PlayInertialBoundaryBounce(sv, state, peak);
                }
            }
            return;
        }

        state.LastOverpanY = totalOverpanY;
        var visualY = Math.Abs(totalOverpanY) < 0.1 ? 0.0 : DampOverscroll(totalOverpanY);
        SetVisualOverscroll(sv, state, visualY);
    }

    private static void OnManipulationCompleted(object? sender, ManipulationCompletedEventArgs e)
    {
        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        if (!ReferenceEquals(e.ManipulationContainer, sv))
            return;

        state.IsInertial = false;
        state.InertialBounceTriggered = false;
        state.LastOverpanY = 0;

        var currentVisualY = state.OverscrollTransform?.Y ?? 0.0;
        if (!state.IsOverscrollAnimating && Math.Abs(currentVisualY) > 0.1)
            SpringBackOverscroll(sv, state);
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer sv || !States.TryGetValue(sv, out var state))
            return;

        // If layout/content changed and the view is no longer scrollable, clear any residual overscroll immediately
        if (e.ExtentHeightChange != 0 && sv.ScrollableHeight <= 0.5)
            ResetOverscrollImmediate(state);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer sv) return;

        StopAnimation(sv);
        if (States.TryGetValue(sv, out var state))
            ResetOverscrollImmediate(state);
    }

    private static double DampOverscroll(double rawOverpan)
    {
        var abs = Math.Abs(rawOverpan);
        return Math.Sign(rawOverpan) * (abs * MaxOverscrollVisual) / (abs + OverscrollDampingDivisor);
    }

    private static TranslateTransform? EnsureOverscrollTransform(ScrollViewer sv, SmoothScrollerState state)
    {
        if (sv.Content is not UIElement content)
            return null;

        if (ReferenceEquals(state.OverscrollTarget, content) && state.OverscrollTransform is not null)
            return state.OverscrollTransform;

        // Clean up any previous content target if ScrollViewer.Content was swapped
        ResetOverscrollImmediate(state);

        var transform = new TranslateTransform(0, 0);
        var existing = content.RenderTransform;

        if (existing is null || ReferenceEquals(existing, Transform.Identity))
        {
            content.RenderTransform = transform;
        }
        else if (existing is TransformGroup existingGroup && !existingGroup.IsFrozen)
        {
            existingGroup.Children.Add(transform);
        }
        else
        {
            var group = new TransformGroup();
            group.Children.Add(existing);
            group.Children.Add(transform);
            content.RenderTransform = group;
        }

        state.OverscrollTarget = content;
        state.OverscrollTransform = transform;
        return transform;
    }

    private static void SetVisualOverscroll(ScrollViewer sv, SmoothScrollerState state, double visualY)
    {
        var transform = EnsureOverscrollTransform(sv, state);
        if (transform is null) return;

        if (state.IsOverscrollAnimating)
        {
            state.OverscrollAnimToken++;
            state.IsOverscrollAnimating = false;
            transform.BeginAnimation(TranslateTransform.YProperty, null);
        }

        transform.Y = visualY;
    }

    private static void SpringBackOverscroll(ScrollViewer sv, SmoothScrollerState state)
    {
        var transform = state.OverscrollTransform;
        if (transform is null) return;

        var currentY = transform.Y;
        if (Math.Abs(currentY) < 0.1 || !SystemParameters.ClientAreaAnimation || !sv.IsLoaded)
        {
            ResetOverscrollImmediate(state);
            return;
        }

        var token = ++state.OverscrollAnimToken;
        state.IsOverscrollAnimating = true;

        var anim = new DoubleAnimation(currentY, 0.0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut }
        };
        anim.Completed += (_, _) =>
        {
            if (state.OverscrollAnimToken != token) return;
            state.IsOverscrollAnimating = false;
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0.0;
        };

        transform.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private static void PlayInertialBoundaryBounce(ScrollViewer sv, SmoothScrollerState state, double peakY)
    {
        var transform = EnsureOverscrollTransform(sv, state);
        if (transform is null) return;

        if (!SystemParameters.ClientAreaAnimation || !sv.IsLoaded)
        {
            ResetOverscrollImmediate(state);
            return;
        }

        var token = ++state.OverscrollAnimToken;
        state.IsOverscrollAnimating = true;

        var anim = new DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(
            peakY,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(65)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        anim.KeyFrames.Add(new EasingDoubleKeyFrame(
            0.0,
            KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(275)),
            new ExponentialEase { Exponent = 4.5, EasingMode = EasingMode.EaseOut }));

        anim.Completed += (_, _) =>
        {
            if (state.OverscrollAnimToken != token) return;
            state.IsOverscrollAnimating = false;
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0.0;
        };

        transform.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    private static void ResetOverscrollImmediate(SmoothScrollerState state)
    {
        state.OverscrollAnimToken++;
        state.IsOverscrollAnimating = false;
        state.LastOverpanY = 0;
        state.IsInertial = false;
        state.InertialBounceTriggered = false;

        if (state.OverscrollTransform is not null)
        {
            state.OverscrollTransform.BeginAnimation(TranslateTransform.YProperty, null);
            state.OverscrollTransform.Y = 0.0;
        }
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

        // Clear any lingering touch overscroll immediately when wheel/touchpad scrolling begins
        if (state.IsOverscrollAnimating || Math.Abs(state.OverscrollTransform?.Y ?? 0.0) > 0.1)
            ResetOverscrollImmediate(state);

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
