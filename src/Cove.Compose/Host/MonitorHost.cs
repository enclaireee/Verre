using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Cove.Compose.Interop;
using Cove.Core.Compose;
using Cove.Core.Contracts;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Power;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Cove.Compose.Host;

public enum PointerButton : byte
{
    Left,
    Right,
    Middle
}

public readonly record struct PointerEvent(
    float XDip,
    float YDip,
    PointerButton Button,
    HitNode? Target,
    bool IsDoubleClick = false);

public readonly record struct WheelEvent(
    float XDip,
    float YDip,
    int Delta,
    bool IsHorizontal,
    HitNode? Target);

public readonly record struct KeyInputEvent(
    int VirtualKey,
    bool Ctrl,
    bool Shift,
    bool Alt);

/// <summary>
/// Per-monitor window pair:
/// 1. Visual Host (WS_EX_NOREDIRECTIONBITMAP | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_NOACTIVATE)
///    hosting Windows.UI.Composition DesktopWindowTarget and DwmRegisterThumbnail overlays with ZERO redirection bitmap.
///    WS_EX_LAYERED is mandatory alongside WS_EX_TRANSPARENT so Win32 skips this window for cross-process hit-testing.
/// 2. Input Host (WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)
///    region-clipped via SetWindowRgn strictly to active interactive surface bounds (0 painted pixels),
///    routing mouse, scroll, keyboard, IME, OLE drag-drop, and primary-monitor OS shell messages.
/// </summary>
public sealed unsafe class MonitorHost : IDisposable
{
    private const int HotkeyToggleTaskbarId = 0x5645; // 'VE'
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private static readonly ConcurrentDictionary<nint, MonitorHost> InputHostInstances = new();

    private readonly ComposeAppLoop _loop;
    private readonly ushort _visualClassAtom;
    private readonly ushort _inputClassAtom;
    private readonly HWND _visualHwnd;
    private readonly HWND _inputHwnd;
    private readonly DesktopWindowTarget _windowTarget;
    private readonly ContainerVisual _rootVisual;
    private readonly Dictionary<int, ContainerVisual> _layerContainers = new();
    private readonly HitTestTree _hitTree = new();
    private readonly List<ScreenRect> _regionScratch = new(32);

    private DisplayMonitorInfo _monitor;
    private uint _taskbarCreatedMsg;
    private uint _appBarCallbackMsg;
    private HPOWERNOTIFY _powerNotifyHandle;
    private int _lastConsoleDisplayState = -1;
    private bool _trackingMouseLeave;
    private bool _modalFocusActive;
    private bool _modalClickOutsideCatch;
    private HitCursor _currentCursor = HitCursor.Arrow;
    private OleDropTarget? _dropTarget;
    private bool _disposed;

    public DisplayMonitorInfo Monitor => _monitor;
    public float DpiScale => (float)Math.Max(0.5, _monitor.DpiScale);
    public float WidthDip => _monitor.BoundsPx.Width / DpiScale;
    public float HeightDip => _monitor.BoundsPx.Height / DpiScale;
    public nint VisualHwnd => (nint)_visualHwnd.Value;
    public nint InputHwnd => (nint)_inputHwnd.Value;
    public HitTestTree HitTree => _hitTree;
    public ContainerVisual RootVisual => _rootVisual;

    public event Action<HoverTransition>? HoverChanged;
    public event Action<float, float, HitNode?>? PointerMoved;
    public event Action<PointerEvent>? PointerDown;
    public event Action<PointerEvent>? PointerUp;
    public event Action<WheelEvent>? PointerWheel;
    public event Action? PointerLeftMonitor;
    public event Action<KeyInputEvent>? KeyDown;
    public event Action<char>? CharReceived;
    public event Action? WindowDeactivated;
    public event Action<float>? DpiChanged;

    // Primary-monitor OS shell notifications
    public event Action? TaskbarCreated;
    public event Action? AppBarPosChanged;
    public event Action? WorkAreaSettingChanged;
    public event Action? ThemeOrWallpaperSettingChanged;
    public event Action<string>? WakeOrDisplayChanged;
    public event Action? EmergencyTaskbarHotkey;
    public event Action? SessionEnding;
    public event Action<string[], float, float>? FilesDropped;
    public event Action<float, float>? FileDragOver;
    public event Action? FileDragLeave;

    public MonitorHost(ComposeAppLoop loop, DisplayMonitorInfo monitor, bool enablePrimaryOsHooks = false)
    {
        _loop = loop;
        _monitor = monitor;

        HMODULE hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        long tag = Environment.TickCount64 ^ monitor.Handle.ToInt64();
        string visualClass = $"CoveVisualHost_{tag:X}";
        string inputClass = $"CoveInputHost_{tag:X}";

        fixed (char* pVisCls = visualClass)
        fixed (char* pInpCls = inputClass)
        {
            var vc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &StaticVisualWndProc,
                hInstance = hInstance,
                lpszClassName = pVisCls
            };
            _visualClassAtom = PInvoke.RegisterClassEx(&vc);

            var ic = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &StaticInputWndProc,
                hInstance = hInstance,
                hCursor = PInvoke.LoadCursor(HINSTANCE.Null, PInvoke.IDC_ARROW),
                lpszClassName = pInpCls
            };
            _inputClassAtom = PInvoke.RegisterClassEx(&ic);

            var b = monitor.BoundsPx;

            // 1. Visual Host: zero redirection bitmap, completely click-through across processes, topmost.
            // WS_EX_LAYERED + WS_EX_TRANSPARENT are BOTH required in Win32 for cross-process mouse pass-through.
            _visualHwnd = PInvoke.CreateWindowEx(
                WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP |
                WINDOW_EX_STYLE.WS_EX_LAYERED |
                WINDOW_EX_STYLE.WS_EX_TOPMOST |
                WINDOW_EX_STYLE.WS_EX_TOOLWINDOW |
                WINDOW_EX_STYLE.WS_EX_NOACTIVATE |
                WINDOW_EX_STYLE.WS_EX_TRANSPARENT,
                pVisCls,
                null,
                WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_VISIBLE,
                b.Left, b.Top, b.Width, b.Height,
                HWND.Null, HMENU.Null, hInstance, null);

            // 2. Input Host: zero redirection bitmap, zero painted pixels, region-clipped via SetWindowRgn
            _inputHwnd = PInvoke.CreateWindowEx(
                WINDOW_EX_STYLE.WS_EX_NOREDIRECTIONBITMAP |
                WINDOW_EX_STYLE.WS_EX_TOPMOST |
                WINDOW_EX_STYLE.WS_EX_TOOLWINDOW |
                WINDOW_EX_STYLE.WS_EX_NOACTIVATE,
                pInpCls,
                null,
                WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_VISIBLE,
                b.Left, b.Top, b.Width, b.Height,
                HWND.Null, HMENU.Null, hInstance, null);
        }
        InputHostInstances[(nint)_inputHwnd.Value] = this;

        // Bind Windows.UI.Composition visual tree to Visual Host
        _windowTarget = CompositionInterop.CreateDesktopWindowTarget(_loop.Compositor, (nint)_visualHwnd.Value, isTopmost: true);
        _rootVisual = _loop.Compositor.CreateContainerVisual();
        _rootVisual.Size = new System.Numerics.Vector2(monitor.BoundsPx.Width, monitor.BoundsPx.Height);
        _windowTarget.Root = _rootVisual;

        // Pre-create canonical Z-order layer containers
        int[] layers =
        [
            ComposeLayers.TopBar,
            ComposeLayers.Dock,
            ComposeLayers.CenterCove,
            ComposeLayers.Flyout,
            ComposeLayers.Overlay,
            ComposeLayers.NestedMenu,
            ComposeLayers.Tooltip
        ];
        foreach (int z in layers)
        {
            var container = _loop.Compositor.CreateContainerVisual();
            container.Size = _rootVisual.Size;
            _layerContainers[z] = container;
            _rootVisual.Children.InsertAtTop(container);
        }

        // Start with an empty input region so the entire monitor passes clicks through until surfaces register
        ApplyEmptyInputRegion();

        // Keep Input Host strictly above Visual Host in topmost Z-order
        EnsureHostZOrder(show: true);

        if (enablePrimaryOsHooks)
            RegisterPrimaryOsHooks();
    }

    public ContainerVisual GetLayer(int layerZ) =>
        _layerContainers.TryGetValue(layerZ, out var c) ? c : _rootVisual;

    public void SetAppBarCallbackMessage(uint callbackMsgId) => _appBarCallbackMsg = callbackMsgId;

    public void EnableOleDragDrop()
    {
        if (_dropTarget is not null || _disposed) return;
        _dropTarget = new OleDropTarget(
            (nint)_inputHwnd.Value,
            (px, py) =>
            {
                float xDip = px / DpiScale;
                float yDip = py / DpiScale;
                var hit = _hitTree.HitTest(xDip, yDip, respectCapture: false);
                bool accepts = hit?.AllowDragDrop == true;
                if (accepts)
                    FileDragOver?.Invoke(xDip, yDip);
                return accepts;
            },
            (files, px, py) => FilesDropped?.Invoke(files, px / DpiScale, py / DpiScale),
            () => FileDragLeave?.Invoke());
        _dropTarget.Register();
    }

    /// <summary>
    /// Updates monitor bounds/DPI after display hot-plug or DPI scaling change.
    /// </summary>
    public void UpdateMonitor(DisplayMonitorInfo updated)
    {
        if (_disposed) return;
        bool dpiChanged = Math.Abs(updated.DpiScale - _monitor.DpiScale) > 0.001;
        _monitor = updated;
        var b = updated.BoundsPx;

        PInvoke.SetWindowPos(_inputHwnd, NativeHelpers.HwndTopmost, b.Left, b.Top, b.Width, b.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        PInvoke.SetWindowPos(_inputHwnd, NativeHelpers.HwndTop, 0, 0, 0, 0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        PInvoke.SetWindowPos(_visualHwnd, _inputHwnd, b.Left, b.Top, b.Width, b.Height,
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);

        var sz = new System.Numerics.Vector2(b.Width, b.Height);
        _rootVisual.Size = sz;
        foreach (var layer in _layerContainers.Values)
            layer.Size = sz;

        RebuildInputRegion();
        if (dpiChanged)
            DpiChanged?.Invoke(DpiScale);
    }

    /// <summary>
    /// Recomputes the SetWindowRgn union on CoveInputHost from all currently registered HitNodes.
    /// Everything outside this region is 100% click-through to desktop windows below.
    /// </summary>
    public void RebuildInputRegion()
    {
        if (_disposed) return;

        if (_modalClickOutsideCatch)
        {
            // Cover entire monitor so clicking outside dismisses the active flyout/overlay
            HRGN full = PInvoke.CreateRectRgn(0, 0, _monitor.BoundsPx.Width, _monitor.BoundsPx.Height);
            if (PInvoke.SetWindowRgn(_inputHwnd, full, false) == 0)
                PInvoke.DeleteObject(full);
            return;
        }

        _hitTree.CollectInteractiveRegionsPx(DpiScale, _regionScratch);
        if (_regionScratch.Count == 0)
        {
            ApplyEmptyInputRegion();
            return;
        }

        HRGN union = PInvoke.CreateRectRgn(0, 0, 0, 0);
        for (int i = 0; i < _regionScratch.Count; i++)
        {
            var r = _regionScratch[i];
            HRGN part = PInvoke.CreateRectRgn(r.Left, r.Top, r.Right, r.Bottom);
            PInvoke.CombineRgn(union, union, part, RGN_COMBINE_MODE.RGN_OR);
            PInvoke.DeleteObject(part);
        }

        // SetWindowRgn takes ownership of 'union' on success
        if (PInvoke.SetWindowRgn(_inputHwnd, union, false) == 0)
            PInvoke.DeleteObject(union);
    }

    /// <summary>
    /// Switches CoveInputHost between passive shell mode (WS_EX_NOACTIVATE, never steals focus)
    /// and modal interactive mode (Spotlight, Clipboard, or keyboard-enabled Flyout).
    /// </summary>
    public void SetModalMode(bool acceptKeyboardFocus, bool catchOutsideClicks, IWindowEffectsService? effects = null)
    {
        if (_disposed) return;
        _modalClickOutsideCatch = catchOutsideClicks;

        if (acceptKeyboardFocus != _modalFocusActive)
        {
            _modalFocusActive = acceptKeyboardFocus;
            int ex = PInvoke.GetWindowLong(_inputHwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE);
            if (acceptKeyboardFocus)
                ex &= ~(int)WINDOW_EX_STYLE.WS_EX_NOACTIVATE;
            else
                ex |= (int)WINDOW_EX_STYLE.WS_EX_NOACTIVATE;
            PInvoke.SetWindowLong(_inputHwnd, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE, ex);
        }

        RebuildInputRegion();

        if (acceptKeyboardFocus)
        {
            if (effects is not null)
                effects.ForceFocusWindow((nint)_inputHwnd.Value);
            else
                PInvoke.SetForegroundWindow(_inputHwnd);
        }
    }

    public void SetInputCapture(string? hitNodeId)
    {
        _hitTree.Capture(hitNodeId);
        if (!string.IsNullOrEmpty(hitNodeId))
            PInvoke.SetCapture(_inputHwnd);
        else
            PInvoke.ReleaseCapture();
    }

    public void PositionImeWindow(float xDip, float yDip)
    {
        var himc = PInvoke.ImmGetContext(_inputHwnd);
        if (himc.IsNull) return;
        try
        {
            var cf = new Windows.Win32.UI.Input.Ime.COMPOSITIONFORM
            {
                dwStyle = PInvoke.CFS_POINT,
                ptCurrentPos = new System.Drawing.Point(
                    (int)MathF.Round(xDip * DpiScale),
                    (int)MathF.Round(yDip * DpiScale))
            };
            PInvoke.ImmSetCompositionWindow(himc, &cf);
        }
        finally
        {
            PInvoke.ImmReleaseContext(_inputHwnd, himc);
        }
    }

    public void SetVisible(bool visible)
    {
        _rootVisual.IsVisible = visible;
        if (!visible)
            ApplyEmptyInputRegion();
        else
            RebuildInputRegion();
    }

    private void EnsureHostZOrder(bool show)
    {
        var flags = SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;
        if (show)
            flags |= SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW;

        // Passing HWND_TOPMOST on an already-topmost window does not raise it above sibling topmost windows;
        // raise InputHost with HWND_TOP and insert VisualHost immediately behind InputHost.
        PInvoke.SetWindowPos(_inputHwnd, NativeHelpers.HwndTopmost, 0, 0, 0, 0, flags);
        PInvoke.SetWindowPos(_inputHwnd, NativeHelpers.HwndTop, 0, 0, 0, 0, flags);
        PInvoke.SetWindowPos(_visualHwnd, _inputHwnd, 0, 0, 0, 0, flags);
    }

    private void ApplyEmptyInputRegion()
    {
        HRGN empty = PInvoke.CreateRectRgn(0, 0, 0, 0);
        if (PInvoke.SetWindowRgn(_inputHwnd, empty, false) == 0)
            PInvoke.DeleteObject(empty);
    }

    private void RegisterPrimaryOsHooks()
    {
        fixed (char* pMsg = "TaskbarCreated")
            _taskbarCreatedMsg = PInvoke.RegisterWindowMessage(pMsg);

        PInvoke.RegisterHotKey(
            _inputHwnd,
            HotkeyToggleTaskbarId,
            HOT_KEY_MODIFIERS.MOD_CONTROL | HOT_KEY_MODIFIERS.MOD_ALT | HOT_KEY_MODIFIERS.MOD_SHIFT | HOT_KEY_MODIFIERS.MOD_NOREPEAT,
            (uint)'T');

        Guid displayGuid = GuidConsoleDisplayState;
        _powerNotifyHandle = PInvoke.RegisterPowerSettingNotification(
            new HANDLE(_inputHwnd.Value),
            &displayGuid,
            0); // DEVICE_NOTIFY_WINDOW_HANDLE

        PInvoke.WTSRegisterSessionNotification(_inputHwnd, PInvoke.NOTIFY_FOR_THIS_SESSION);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT StaticVisualWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == PInvoke.WM_NCHITTEST)
            return new LRESULT(-1); // HTTRANSPARENT (defense-in-depth alongside WS_EX_LAYERED | WS_EX_TRANSPARENT)
        if (msg == PInvoke.WM_MOUSEACTIVATE)
            return new LRESULT((nint)PInvoke.MA_NOACTIVATE);
        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT StaticInputWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (InputHostInstances.TryGetValue((nint)hwnd.Value, out var host))
            return host.InputWndProc(hwnd, msg, wParam, lParam);
        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private LRESULT InputWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            TaskbarCreated?.Invoke();
            return new LRESULT(0);
        }

        if (_appBarCallbackMsg != 0 && msg == _appBarCallbackMsg && wParam.Value == 1)
        {
            AppBarPosChanged?.Invoke();
            return new LRESULT(0);
        }

        switch (msg)
        {
            case PInvoke.WM_MOUSEACTIVATE:
            {
                if (_modalFocusActive)
                    return new LRESULT((nint)PInvoke.MA_ACTIVATE);

                // Check whether the clicked hit node requests keyboard activation
                if (PInvoke.GetCursorPos(out var pt) && PInvoke.ScreenToClient(_inputHwnd, ref pt))
                {
                    var hit = _hitTree.HitTest(pt.X / DpiScale, pt.Y / DpiScale);
                    if (hit?.AcceptsFocus == true)
                        return new LRESULT((nint)PInvoke.MA_ACTIVATE);
                }
                return new LRESULT((nint)PInvoke.MA_NOACTIVATE);
            }

            case PInvoke.WM_SETCURSOR:
            {
                if ((lParam.Value & 0xFFFF) == 1) // HTCLIENT
                {
                    nint hCur = NativeHelpers.LoadSystemCursor(_currentCursor);
                    if (hCur != 0)
                        PInvoke.SetCursor(new HCURSOR((void*)hCur));
                    return new LRESULT(1);
                }
                break;
            }

            case PInvoke.WM_MOUSEMOVE:
            {
                EnsureTrackMouseLeave();
                var (x, y) = ExtractClientDip(lParam);
                var transition = _hitTree.UpdateHover(x, y);
                _currentCursor = transition.Current?.Cursor ?? HitCursor.Arrow;
                if (transition.LeftId is not null || transition.EnteredId is not null)
                    HoverChanged?.Invoke(transition);
                PointerMoved?.Invoke(x, y, transition.Current);
                return new LRESULT(0);
            }

            case PInvoke.WM_MOUSELEAVE:
            {
                _trackingMouseLeave = false;
                var transition = _hitTree.ClearHover();
                _currentCursor = HitCursor.Arrow;
                if (transition.LeftId is not null)
                    HoverChanged?.Invoke(transition);
                PointerLeftMonitor?.Invoke();
                return new LRESULT(0);
            }

            case PInvoke.WM_LBUTTONDOWN:
                DispatchPointer(lParam, PointerButton.Left, down: true);
                return new LRESULT(0);
            case PInvoke.WM_LBUTTONDBLCLK:
                DispatchPointer(lParam, PointerButton.Left, down: true, doubleClick: true);
                return new LRESULT(0);
            case PInvoke.WM_LBUTTONUP:
                DispatchPointer(lParam, PointerButton.Left, down: false);
                return new LRESULT(0);
            case PInvoke.WM_RBUTTONDOWN:
                DispatchPointer(lParam, PointerButton.Right, down: true);
                return new LRESULT(0);
            case PInvoke.WM_RBUTTONUP:
                DispatchPointer(lParam, PointerButton.Right, down: false);
                return new LRESULT(0);
            case PInvoke.WM_MBUTTONDOWN:
                DispatchPointer(lParam, PointerButton.Middle, down: true);
                return new LRESULT(0);
            case PInvoke.WM_MBUTTONUP:
                DispatchPointer(lParam, PointerButton.Middle, down: false);
                return new LRESULT(0);

            case PInvoke.WM_MOUSEWHEEL:
            case PInvoke.WM_MOUSEHWHEEL:
            {
                short delta = (short)((wParam.Value >> 16) & 0xFFFF);
                int sx = (short)(lParam.Value & 0xFFFF);
                int sy = (short)((lParam.Value >> 16) & 0xFFFF);
                var pt = new System.Drawing.Point(sx, sy);
                PInvoke.ScreenToClient(_inputHwnd, ref pt);
                float xDip = pt.X / DpiScale;
                float yDip = pt.Y / DpiScale;
                var target = _hitTree.HitTest(xDip, yDip);
                PointerWheel?.Invoke(new WheelEvent(xDip, yDip, delta, msg == PInvoke.WM_MOUSEHWHEEL, target));
                return new LRESULT(0);
            }

            case PInvoke.WM_KEYDOWN:
            case PInvoke.WM_SYSKEYDOWN:
            {
                int vk = (int)(wParam.Value & 0xFFFF);
                KeyDown?.Invoke(new KeyInputEvent(
                    vk,
                    Ctrl: NativeHelpers.IsKeyDown(0x11),
                    Shift: NativeHelpers.IsKeyDown(0x10),
                    Alt: NativeHelpers.IsKeyDown(0x12)));
                return new LRESULT(0);
            }

            case PInvoke.WM_CHAR:
            {
                char ch = (char)(wParam.Value & 0xFFFF);
                CharReceived?.Invoke(ch);
                return new LRESULT(0);
            }

            case PInvoke.WM_ACTIVATE:
            {
                if ((wParam.Value & 0xFFFF) == 0 && _modalFocusActive) // WA_INACTIVE
                    WindowDeactivated?.Invoke();
                return new LRESULT(0);
            }

            case PInvoke.WM_CAPTURECHANGED:
            case PInvoke.WM_CANCELMODE:
            {
                _hitTree.Capture(null);
                return new LRESULT(0);
            }

            case PInvoke.WM_HOTKEY:
            {
                if ((int)wParam.Value == HotkeyToggleTaskbarId)
                    EmergencyTaskbarHotkey?.Invoke();
                return new LRESULT(0);
            }

            case PInvoke.WM_SETTINGCHANGE:
            {
                if (wParam.Value == (nuint)SYSTEM_PARAMETERS_INFO_ACTION.SPI_SETWORKAREA)
                {
                    WorkAreaSettingChanged?.Invoke();
                }
                else if (wParam.Value == (nuint)SYSTEM_PARAMETERS_INFO_ACTION.SPI_SETDESKWALLPAPER)
                {
                    ThemeOrWallpaperSettingChanged?.Invoke();
                }
                else if (lParam.Value != 0)
                {
                    string? section = Marshal.PtrToStringUni(lParam.Value);
                    if (string.Equals(section, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(section, "UserPreferencesMask", StringComparison.OrdinalIgnoreCase))
                    {
                        ThemeOrWallpaperSettingChanged?.Invoke();
                    }
                }
                return new LRESULT(0);
            }

            case PInvoke.WM_WTSSESSION_CHANGE:
            {
                // WTS_SESSION_UNLOCK = 0x8
                if ((int)wParam.Value == 0x8)
                    WakeOrDisplayChanged?.Invoke("SessionUnlock");
                return new LRESULT(0);
            }

            case PInvoke.WM_ENDSESSION:
            {
                if (wParam.Value != 0)
                    SessionEnding?.Invoke();
                return new LRESULT(0);
            }

            case PInvoke.WM_DISPLAYCHANGE:
            {
                WakeOrDisplayChanged?.Invoke("WM_DISPLAYCHANGE");
                return new LRESULT(0);
            }

            case PInvoke.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam.Value & 0xFFFF);
                if (dpi >= 48)
                {
                    _monitor = _monitor with { DpiScale = dpi / 96.0 };
                    DpiChanged?.Invoke(DpiScale);
                }
                return new LRESULT(0);
            }

            case PInvoke.WM_POWERBROADCAST:
            {
                int ev = (int)wParam.Value;
                if (ev is 0x0007 or 0x0012) // PBT_APMRESUMESUSPEND / PBT_APMRESUMEAUTOMATIC
                {
                    WakeOrDisplayChanged?.Invoke("WM_POWERBROADCAST");
                }
                else if (ev == 0x8013 && lParam.Value != 0) // PBT_POWERSETTINGCHANGE
                {
                    Guid g = Marshal.PtrToStructure<Guid>(lParam.Value);
                    if (g == GuidConsoleDisplayState)
                    {
                        int dataLen = Marshal.ReadInt32(lParam.Value, 16);
                        if (dataLen >= 4)
                        {
                            int state = Marshal.ReadInt32(lParam.Value, 20);
                            int prior = _lastConsoleDisplayState;
                            _lastConsoleDisplayState = state;
                            if (state == 1 && prior is 0 or 2)
                                WakeOrDisplayChanged?.Invoke("DisplayOn");
                        }
                    }
                }
                return new LRESULT(1);
            }
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void DispatchPointer(LPARAM lParam, PointerButton button, bool down, bool doubleClick = false)
    {
        var (x, y) = ExtractClientDip(lParam);
        var hit = _hitTree.HitTest(x, y);
        var ev = new PointerEvent(x, y, button, hit, doubleClick);
        if (down) PointerDown?.Invoke(ev);
        else PointerUp?.Invoke(ev);
    }

    private (float X, float Y) ExtractClientDip(LPARAM lParam)
    {
        int xPx = (short)(lParam.Value & 0xFFFF);
        int yPx = (short)((lParam.Value >> 16) & 0xFFFF);
        return (xPx / DpiScale, yPx / DpiScale);
    }

    private void EnsureTrackMouseLeave()
    {
        if (_trackingMouseLeave) return;
        _trackingMouseLeave = true;
        var tme = new Windows.Win32.UI.Input.KeyboardAndMouse.TRACKMOUSEEVENT
        {
            cbSize = (uint)sizeof(Windows.Win32.UI.Input.KeyboardAndMouse.TRACKMOUSEEVENT),
            dwFlags = TRACKMOUSEEVENT_FLAGS.TME_LEAVE,
            hwndTrack = _inputHwnd
        };
        PInvoke.TrackMouseEvent(&tme);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _dropTarget?.Dispose();
        _dropTarget = null;

        if (!_powerNotifyHandle.IsNull)
        {
            PInvoke.UnregisterPowerSettingNotification(_powerNotifyHandle);
            PInvoke.WTSUnRegisterSessionNotification(_inputHwnd);
        }

        InputHostInstances.TryRemove((nint)_inputHwnd.Value, out _);
        if (!_inputHwnd.IsNull)
        {
            PInvoke.UnregisterHotKey(_inputHwnd, HotkeyToggleTaskbarId);
            PInvoke.DestroyWindow(_inputHwnd);
        }

        _windowTarget.Root = null;
        foreach (var layer in _layerContainers.Values)
            layer.Dispose();
        _layerContainers.Clear();
        _rootVisual.Dispose();
        _windowTarget.Dispose();

        if (!_visualHwnd.IsNull)
            PInvoke.DestroyWindow(_visualHwnd);

        HMODULE hInst = PInvoke.GetModuleHandle((PCWSTR)null);
        if (_inputClassAtom != 0)
            PInvoke.UnregisterClass((PCWSTR)(char*)_inputClassAtom, hInst);
        if (_visualClassAtom != 0)
            PInvoke.UnregisterClass((PCWSTR)(char*)_visualClassAtom, hInst);
    }
}
