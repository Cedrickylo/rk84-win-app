using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace RK84Lighting.App.Services;

/// <summary>
/// Makes WPF touch and physical mouse work cooperatively like a native Windows 11 app:
/// - Keeps WPF's modern WM_POINTER stack (HwndPointerInputProvider) active for native touch &amp; ScrollViewer panning/inertia.
/// - Intercepts client-area PT_TOUCH WM_POINTER* messages AFTER HwndPointerInputProvider and BEFORE DefWindowProc
///   so Windows never runs legacy pointer-to-mouse promotion and NEVER moves the OS mouse pointer on touch.
/// - Leaves WM_NCPOINTER* (native titlebar drag, double-tap maximize, snap layouts, edge resize),
///   WM_POINTERACTIVATE (window focus activation), PT_MOUSE, PT_TOUCHPAD, and PT_PEN completely untouched.
/// - Promotes unhandled primary touch taps/drags directly inside WPF's InputManager (without touching the OS cursor)
///   and clears sticky touch-hover cleanly on lift so moving the physical mouse resumes seamlessly right where it was left.
/// </summary>
public static class CooperativeTouchMouseService
{
    private const int WM_ACTIVATEAPP = 0x001C;
    private const int WM_CANCELMODE = 0x001F;
    private const int WM_POINTERUPDATE = 0x0245;
    private const int WM_POINTERDOWN = 0x0246;
    private const int WM_POINTERUP = 0x0247;
    private const int WM_POINTERENTER = 0x0249;
    private const int WM_POINTERLEAVE = 0x024A;
    private const int WM_POINTERCAPTURECHANGED = 0x024C;

    private const uint PT_TOUCH = 2;
    private const uint POINTER_FLAG_PRIMARY = 0x00002000;
    private const uint MI_WP_SIGNATURE_TOUCH = 0xFF515780u;
    private const int VK_LBUTTON = 0x01;

    // WPF RawMouseActions enum bit values
    private const int RMA_Activate = 0x02;
    private const int RMA_Deactivate = 0x04;
    private const int RMA_AbsoluteMove = 0x10;
    private const int RMA_Button1Press = 0x40;
    private const int RMA_Button1Release = 0x80;
    private const int RMA_CancelCapture = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [DllImport("user32.dll")]
    private static extern bool GetPointerType(uint pointerId, out uint pointerType);

    [DllImport("user32.dll")]
    private static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO pointerInfo);

    [DllImport("user32.dll")]
    private static extern bool GetPointerCursorId(uint pointerId, out uint cursorId);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool GetKeyboardState(byte[] lpKeyState);

    [DllImport("user32.dll")]
    private static extern bool SetKeyboardState(byte[] lpKeyState);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    // Cached WPF reflection handles (resolved once per UI process; safe no-op fallback if ever unavailable)
    private static readonly FieldInfo? HwndSourceWrapperField =
        typeof(HwndSource).GetField("_hwndWrapper", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? HwndSourceMouseField =
        typeof(HwndSource).GetField("_mouse", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Type? HwndWrapperType =
        typeof(HwndSource).Assembly.GetType("MS.Win32.HwndWrapper")
        ?? typeof(System.Windows.Threading.DispatcherObject).Assembly.GetType("MS.Win32.HwndWrapper");
    private static readonly Type? HwndWrapperHookType =
        HwndWrapperType?.Assembly.GetType("MS.Win32.HwndWrapperHook");
    private static readonly MethodInfo? AddHookLastMethod =
        HwndWrapperType?.GetMethod("AddHookLast", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly MethodInfo? RemoveHookMethod =
        HwndWrapperType?.GetMethod("RemoveHook", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    private static readonly Type? RawMouseActionsType =
        typeof(MouseDevice).Assembly.GetType("System.Windows.Input.RawMouseActions");
    private static readonly Type? RawMouseInputReportType =
        typeof(MouseDevice).Assembly.GetType("System.Windows.Input.RawMouseInputReport");
    private static readonly ConstructorInfo? RawMouseInputReportCtor =
        RawMouseInputReportType?.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[]
            {
                typeof(InputMode), typeof(int), typeof(PresentationSource),
                RawMouseActionsType!, typeof(int), typeof(int), typeof(int), typeof(IntPtr)
            },
            null);
    private static readonly Type? InputReportEventArgsType =
        typeof(InputManager).Assembly.GetType("System.Windows.Input.InputReportEventArgs");
    private static readonly ConstructorInfo? InputReportEventArgsCtor =
        InputReportEventArgsType?.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            new[] { typeof(InputDevice), typeof(InputManager).Assembly.GetType("System.Windows.Input.InputReport")! },
            null);
    private static readonly FieldInfo? PreviewInputReportEventField =
        typeof(InputManager).GetField("PreviewInputReportEvent", BindingFlags.Static | BindingFlags.NonPublic);
    private static readonly PropertyInfo? MouseCriticalActiveSourceProp =
        typeof(MouseDevice).GetProperty("CriticalActiveSource", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Type? InputProviderInterface =
        typeof(InputManager).Assembly.GetType("System.Windows.Input.IInputProvider");
    private static readonly MethodInfo? NotifyDeactivateMethod =
        InputProviderInterface?.GetMethod("NotifyDeactivate", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private static readonly PropertyInfo? StylusDeviceImplProp =
        typeof(StylusDevice).GetProperty("StylusDeviceImpl", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Type? PointerStylusDeviceType =
        typeof(StylusDevice).Assembly.GetType("System.Windows.Input.StylusPointer.PointerStylusDevice");
    private static readonly PropertyInfo? PointerTouchDeviceProp =
        PointerStylusDeviceType?.GetProperty("TouchDevice", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly Type? StylusTouchDeviceBaseType =
        typeof(StylusDevice).Assembly.GetType("System.Windows.Input.StylusTouchDeviceBase");
    private static readonly PropertyInfo? PromotingToManipulationProp =
        StylusTouchDeviceBaseType?.GetProperty("PromotingToManipulation", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
    private static readonly PropertyInfo? PromotingToOtherProp =
        StylusTouchDeviceBaseType?.GetProperty("PromotingToOther", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    public static bool IsSupported =>
        HwndSourceWrapperField is not null &&
        HwndWrapperHookType is not null &&
        AddHookLastMethod is not null &&
        RawMouseInputReportCtor is not null &&
        InputReportEventArgsCtor is not null &&
        PreviewInputReportEventField is not null;

    private static readonly ConditionalWeakTable<HwndSource, SourceAttachment> Attachments = new();
    private static bool _initialized;

    // UI-thread shared state across MainWindow and any open Popups/ContextMenus/Dialogs
    private static uint? _primaryPointerId;
    private static bool _mouseDownSent;
    private static bool _didActualPan;
    private static POINT _downScreenPt;
    private static HwndSource? _downHitSource;
    private static HwndSource? _lastPromotedSource;
    private static int _lastClientX;
    private static int _lastClientY;
    private static uint _lastCursorId;

    /// <summary>
    /// Installs the lightweight Dispatcher message filter so every WPF window, ComboBox dropdown popup,
    /// context menu, and tooltip HwndSource is automatically protected before its first touch message.
    /// </summary>
    public static void Initialize()
    {
        if (_initialized || !IsSupported)
            return;

        _initialized = true;
        ComponentDispatcher.ThreadFilterMessage += OnThreadFilterMessage;
    }

    public static void Shutdown()
    {
        if (!_initialized)
            return;

        _initialized = false;
        ComponentDispatcher.ThreadFilterMessage -= OnThreadFilterMessage;
        ResetTouchState(Environment.TickCount);
    }

    /// <summary>
    /// Ensures the given HwndSource has the post-input cooperative touch hook installed.
    /// Safe to call repeatedly; each HwndSource is hooked at most once and auto-cleans on Disposed.
    /// </summary>
    public static void Attach(HwndSource? source)
    {
        if (source is null || source.IsDisposed || !IsSupported)
            return;

        if (Attachments.TryGetValue(source, out _))
            return;

        var attachment = new SourceAttachment(source);
        if (attachment.IsAttached)
        {
            Attachments.Add(source, attachment);
        }
    }

    private static void OnThreadFilterMessage(ref MSG msg, ref bool handled)
    {
        // Ultra-fast single-branch check: only inspect when a pointer first enters/touches an HWND.
        if (msg.message is not (WM_POINTERENTER or WM_POINTERDOWN))
            return;

        if (msg.hwnd == IntPtr.Zero)
            return;

        var source = HwndSource.FromHwnd(msg.hwnd);
        if (source is null || source.IsDisposed)
            return;

        if (!Attachments.TryGetValue(source, out _))
        {
            Attach(source);
            NativeWindowHelper.ApplyTouchFeedbackSetting(
                source.Handle,
                NativeWindowHelper.IsWindowsTouchIndicatorEnabled());
        }
    }

    private static (bool PromotingToManipulation, bool PromotingToOther) GetCurrentTouchPromotionState()
    {
        try
        {
            var stylus = Stylus.CurrentStylusDevice;
            if (stylus is null)
                return (false, true);

            var impl = StylusDeviceImplProp?.GetValue(stylus);
            if (impl is null || PointerStylusDeviceType is null || !PointerStylusDeviceType.IsInstanceOfType(impl))
                return (false, true);

            var td = PointerTouchDeviceProp?.GetValue(impl);
            if (td is null)
                return (false, true);

            var toManip = (bool)(PromotingToManipulationProp?.GetValue(td) ?? false);
            var toOther = (bool)(PromotingToOtherProp?.GetValue(td) ?? true);
            return (toManip, toOther);
        }
        catch
        {
            return (false, true);
        }
    }

    private static bool CanPromoteMouseNow()
    {
        var (toManip, toOther) = GetCurrentTouchPromotionState();
        // Mirrors WPF PointerLogic.PreProcessMouseInput: promoted mouse is suppressed iff (!toOther && toManip)
        return toOther || !toManip;
    }

    private static void SetThreadLeftButtonState(bool pressed)
    {
        try
        {
            var state = new byte[256];
            if (!GetKeyboardState(state))
                return;

            if (pressed)
            {
                state[VK_LBUTTON] |= 0x80;
            }
            else if ((GetAsyncKeyState(VK_LBUTTON) & 0x8000) == 0)
            {
                // Only clear VK_LBUTTON if the physical mouse button is not genuinely held down
                state[VK_LBUTTON] &= 0x7F;
            }

            SetKeyboardState(state);
        }
        catch { }
    }

    private static void CancelActivePromotedPress(int timestamp)
    {
        if (!_mouseDownSent)
            return;

        _mouseDownSent = false;
        var target = _lastPromotedSource;
        if (target is null || target.IsDisposed)
        {
            SetThreadLeftButtonState(false);
            return;
        }

        var extra = BuildTouchExtraInfo(_lastCursorId);
        try
        {
            // Release capture BEFORE Button1Release so ButtonBase clears IsPressed and does NOT fire Click
            SendRawMouse(target, RMA_CancelCapture, _lastClientX, _lastClientY, timestamp, extra);
            SetThreadLeftButtonState(false);
            SendRawMouse(target, RMA_Button1Release, _lastClientX, _lastClientY, timestamp, extra);
        }
        catch
        {
            SetThreadLeftButtonState(false);
        }
    }

    private static void ResetTouchState(int timestamp)
    {
        if (_mouseDownSent)
            CancelActivePromotedPress(timestamp);
        else
            SetThreadLeftButtonState(false);

        _primaryPointerId = null;
        _didActualPan = false;
        _downHitSource = null;
        _lastPromotedSource = null;
    }

    private static void EmitDeferredDownIfNeeded(int timestamp)
    {
        if (_mouseDownSent || _downHitSource is null || _downHitSource.IsDisposed)
            return;

        var (target, cx, cy) = ResolveTargetSourceAndClientPoint(_downHitSource, _downScreenPt);
        if (target is null)
            return;

        _lastPromotedSource = target;
        _lastClientX = cx;
        _lastClientY = cy;
        _mouseDownSent = true;

        var extra = BuildTouchExtraInfo(_lastCursorId);
        try
        {
            // Send AbsoluteMove first so MouseDevice updates DirectlyOver before Button1Press
            SendRawMouse(target, RMA_AbsoluteMove, cx, cy, timestamp, extra, ensureActivate: true);
            SetThreadLeftButtonState(true);
            SendRawMouse(target, RMA_Button1Press, cx, cy, timestamp, extra, ensureActivate: false);
        }
        catch
        {
            _mouseDownSent = false;
            SetThreadLeftButtonState(false);
        }
    }

    private static (HwndSource? Source, int ClientX, int ClientY) ResolveTargetSourceAndClientPoint(
        HwndSource hitSource,
        POINT screenPt)
    {
        // Match Win32 SetCapture routing: when a WPF control (such as an open ComboBox with SubTree capture)
        // owns mouse capture on another HwndSource, route client coordinates relative to that HwndSource.
        var target = hitSource;
        if (Mouse.Captured is DependencyObject capturedObj)
        {
            if (PresentationSource.FromDependencyObject(capturedObj) is HwndSource capturedSource &&
                !capturedSource.IsDisposed)
            {
                target = capturedSource;
            }
        }

        if (target.IsDisposed || target.Handle == IntPtr.Zero)
            return (null, 0, 0);

        var pt = screenPt;
        ScreenToClient(target.Handle, ref pt);
        return (target, pt.X, pt.Y);
    }

    private static IntPtr BuildTouchExtraInfo(uint cursorId)
        => new(unchecked((int)(MI_WP_SIGNATURE_TOUCH | (cursorId & 0x7Fu))));

    private static void SendRawMouse(
        HwndSource target,
        int actions,
        int clientX,
        int clientY,
        int timestamp,
        IntPtr extraInfo,
        bool ensureActivate = false)
    {
        if (target.IsDisposed || target.RootVisual is null)
            return;

        var activeSource = MouseCriticalActiveSourceProp?.GetValue(Mouse.PrimaryDevice) as PresentationSource;
        if (ensureActivate && !ReferenceEquals(activeSource, target))
            actions |= RMA_Activate;

        var actionsEnum = Enum.ToObject(RawMouseActionsType!, actions);
        var report = RawMouseInputReportCtor!.Invoke(new object[]
        {
            InputMode.Foreground,
            timestamp,
            target,
            actionsEnum,
            clientX,
            clientY,
            0,
            extraInfo
        });

        var previewEvent = (RoutedEvent)PreviewInputReportEventField!.GetValue(null)!;
        var args = (InputEventArgs)InputReportEventArgsCtor!.Invoke(new object?[] { Mouse.PrimaryDevice, report })!;
        args.RoutedEvent = previewEvent;
        InputManager.Current.ProcessInput(args);
    }

    private static void DeactivateHoverIfUncaptured(int timestamp)
    {
        // Preserve active capture (e.g. an open ComboBox dropdown stays open until user selects or taps outside)
        if (Mouse.Captured is not null)
            return;

        if (MouseCriticalActiveSourceProp?.GetValue(Mouse.PrimaryDevice) is not HwndSource activeSource ||
            activeSource.IsDisposed)
            return;

        var extra = BuildTouchExtraInfo(_lastCursorId);
        SendRawMouse(activeSource, RMA_Deactivate, 0, 0, timestamp, extra, ensureActivate: false);

        // Keep HwndMouseInputProvider._active synchronized so the very first pixel of physical mouse movement
        // immediately re-activates MouseDevice right at the physical mouse's untouched position.
        var mouseProvider = HwndSourceMouseField?.GetValue(activeSource);
        if (mouseProvider is not null)
            NotifyDeactivateMethod?.Invoke(mouseProvider, null);
    }

    private sealed class SourceAttachment
    {
        private readonly HwndSource _source;
        private readonly object? _wrapper;
        private readonly Delegate? _hookDelegate;
        private readonly EventHandler<ManipulationDeltaEventArgs> _manipDeltaHandler;
        private UIElement? _hookedRoot;
        private bool _detached;

        public bool IsAttached => _hookDelegate is not null;

        public SourceAttachment(HwndSource source)
        {
            _source = source;
            _manipDeltaHandler = OnManipulationDelta;

            try
            {
                _wrapper = HwndSourceWrapperField?.GetValue(source);
                if (_wrapper is null || HwndWrapperHookType is null || AddHookLastMethod is null)
                    return;

                var method = typeof(SourceAttachment).GetMethod(
                    nameof(PostInputWndProc),
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (method is null)
                    return;

                _hookDelegate = Delegate.CreateDelegate(HwndWrapperHookType, this, method);
                AddHookLastMethod.Invoke(_wrapper, new object[] { _hookDelegate });

                if (source.RootVisual is UIElement root)
                {
                    _hookedRoot = root;
                    root.AddHandler(UIElement.ManipulationDeltaEvent, _manipDeltaHandler, handledEventsToo: true);
                }

                source.Disposed += OnSourceDisposed;
            }
            catch
            {
                _hookDelegate = null;
            }
        }

        private void OnManipulationDelta(object? sender, ManipulationDeltaEventArgs e)
        {
            var t = e.CumulativeManipulation.Translation;
            if (Math.Abs(t.X) > 4.0 || Math.Abs(t.Y) > 4.0)
            {
                _didActualPan = true;
                CancelActivePromotedPress(Environment.TickCount);
            }
        }

        private IntPtr PostInputWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_CANCELMODE || (msg == WM_ACTIVATEAPP && wParam == IntPtr.Zero))
            {
                if (_primaryPointerId is not null || _mouseDownSent)
                    ResetTouchState(Environment.TickCount);
                return IntPtr.Zero;
            }

            if (msg is not (WM_POINTERENTER or WM_POINTERDOWN or WM_POINTERUPDATE or WM_POINTERUP or WM_POINTERLEAVE or WM_POINTERCAPTURECHANGED))
                return IntPtr.Zero;

            var pointerId = (uint)(wParam.ToInt64() & 0xFFFF);
            if (!GetPointerType(pointerId, out var pointerType) || pointerType != PT_TOUCH)
                return IntPtr.Zero;

            // Consume client-area PT_TOUCH so DefWindowProc never promotes touch to OS mouse or moves the cursor
            handled = true;

            if (!GetPointerInfo(pointerId, out var info))
            {
                if (_primaryPointerId == pointerId)
                    ResetTouchState(Environment.TickCount);
                return IntPtr.Zero;
            }

            var isPrimary = (info.pointerFlags & POINTER_FLAG_PRIMARY) != 0;
            var timestamp = Environment.TickCount;

            if (_hookedRoot is null && _source.RootVisual is UIElement lateRoot)
            {
                _hookedRoot = lateRoot;
                lateRoot.AddHandler(UIElement.ManipulationDeltaEvent, _manipDeltaHandler, handledEventsToo: true);
            }

            switch (msg)
            {
                case WM_POINTERDOWN:
                    if (isPrimary || _primaryPointerId is null)
                    {
                        _primaryPointerId = pointerId;
                        _didActualPan = false;
                        _mouseDownSent = false;
                        _downScreenPt = info.ptPixelLocation;
                        _downHitSource = _source;
                        GetPointerCursorId(pointerId, out _lastCursorId);

                        if (CanPromoteMouseNow())
                            EmitDeferredDownIfNeeded(timestamp);
                    }
                    break;

                case WM_POINTERUPDATE:
                    if (_primaryPointerId == pointerId && !_didActualPan && CanPromoteMouseNow())
                    {
                        if (!_mouseDownSent)
                            EmitDeferredDownIfNeeded(timestamp);

                        if (_mouseDownSent)
                        {
                            var (target, cx, cy) = ResolveTargetSourceAndClientPoint(_source, info.ptPixelLocation);
                            if (target is not null)
                            {
                                _lastPromotedSource = target;
                                _lastClientX = cx;
                                _lastClientY = cy;
                                var extra = BuildTouchExtraInfo(_lastCursorId);
                                SendRawMouse(target, RMA_AbsoluteMove, cx, cy, timestamp, extra, ensureActivate: true);
                            }
                        }
                    }
                    break;

                case WM_POINTERUP:
                    if (_primaryPointerId == pointerId)
                    {
                        var (toManip, toOther) = GetCurrentTouchPromotionState();
                        var allowPromote = (toOther || !toManip) && !_didActualPan;

                        if (allowPromote)
                        {
                            if (!_mouseDownSent)
                                EmitDeferredDownIfNeeded(timestamp);

                            if (_mouseDownSent)
                            {
                                var (target, cx, cy) = ResolveTargetSourceAndClientPoint(_source, info.ptPixelLocation);
                                if (target is not null)
                                {
                                    _lastPromotedSource = target;
                                    _lastClientX = cx;
                                    _lastClientY = cy;
                                    var extra = BuildTouchExtraInfo(_lastCursorId);
                                    try
                                    {
                                        SendRawMouse(target, RMA_AbsoluteMove, cx, cy, timestamp, extra, ensureActivate: true);
                                        SetThreadLeftButtonState(false);
                                        SendRawMouse(target, RMA_Button1Release, cx, cy, timestamp, extra, ensureActivate: false);
                                    }
                                    catch
                                    {
                                        SetThreadLeftButtonState(false);
                                    }
                                }
                                else
                                {
                                    SetThreadLeftButtonState(false);
                                }
                            }
                        }
                        else if (_mouseDownSent)
                        {
                            CancelActivePromotedPress(timestamp);
                        }

                        _mouseDownSent = false;
                        _primaryPointerId = null;
                        _didActualPan = false;
                        _downHitSource = null;
                        DeactivateHoverIfUncaptured(timestamp);
                    }
                    break;

                case WM_POINTERCAPTURECHANGED:
                case WM_POINTERLEAVE:
                    if (_primaryPointerId == pointerId)
                    {
                        if (_mouseDownSent)
                            CancelActivePromotedPress(timestamp);
                        _primaryPointerId = null;
                        _didActualPan = false;
                        _downHitSource = null;
                        DeactivateHoverIfUncaptured(timestamp);
                    }
                    break;
            }

            return IntPtr.Zero;
        }

        private void OnSourceDisposed(object? sender, EventArgs e) => Detach();

        private void Detach()
        {
            if (_detached)
                return;

            _detached = true;
            _source.Disposed -= OnSourceDisposed;

            if (_wrapper is not null && _hookDelegate is not null)
            {
                try { RemoveHookMethod?.Invoke(_wrapper, new object[] { _hookDelegate }); }
                catch { }
            }

            if (_hookedRoot is not null)
            {
                try { _hookedRoot.RemoveHandler(UIElement.ManipulationDeltaEvent, _manipDeltaHandler); }
                catch { }
                _hookedRoot = null;
            }

            if (ReferenceEquals(_downHitSource, _source) || ReferenceEquals(_lastPromotedSource, _source))
                ResetTouchState(Environment.TickCount);
        }
    }
}
