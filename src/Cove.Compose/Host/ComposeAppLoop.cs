using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Cove.Compose.Interop;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Contracts;
using Windows.System;
using Windows.UI.Composition;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Cove.Compose.Host;

/// <summary>
/// Single-threaded STA Win32 + DispatcherQueue + Windows.UI.Composition event loop.
/// Sleeps at 0.00% CPU inside GetMessageW at rest; wakes strictly on OS input/shell messages,
/// dirty-topic notifications, or on-demand VSync frame subscribers (detaching immediately when settled).
/// </summary>
public sealed unsafe class ComposeAppLoop : IDisposable
{
    private const uint WM_APP_POST = 0x8001;
    private const uint WM_APP_DIRTY = 0x8002;
    private const uint WM_APP_FRAME = 0x8003;
    private const nuint FrameTimerId = 0xC07E;

    private readonly DispatcherQueueController _dqController;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly Compositor _compositor;
    private readonly WarpGraphicsContext _graphics;
    private readonly DirtyTopicTracker _dirtyTracker = new();
    private readonly ConcurrentQueue<Action> _postedActions = new();
    private readonly List<Func<double, bool>> _frameCallbacks = new(4);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private static readonly ConcurrentDictionary<nint, ComposeAppLoop> LoopInstances = new();

    private readonly HWND _msgHwnd;
    private readonly ushort _msgClassAtom;
    private readonly int _uiThreadId;

    private double _lastFrameSeconds;
    private bool _frameTimerActive;
    private bool _postSignaled;
    private bool _running;
    private bool _disposed;

    public DispatcherQueue DispatcherQueue => _dispatcherQueue;
    public Compositor Compositor => _compositor;
    public WarpGraphicsContext Graphics => _graphics;
    public bool IsOnUiThread => Environment.CurrentManagedThreadId == _uiThreadId;
    public double ElapsedSeconds => _clock.Elapsed.TotalSeconds;

    public event Action<DirtyTopics>? DirtyFlush;

    public ComposeAppLoop(IIconProvider? iconProvider = null)
    {
        _uiThreadId = Environment.CurrentManagedThreadId;

        // Initialize OLE STA for RegisterDragDrop / DoDragDrop & WinRT Composition
        PInvoke.OleInitialize(null);

        _dqController = CompositionInterop.CreateDispatcherQueueOnCurrentThread();
        _dispatcherQueue = _dqController.DispatcherQueue;
        _compositor = new Compositor();
        _graphics = new WarpGraphicsContext(_compositor, iconProvider);

        // Hidden message-only dispatch window so Post/Dirty/Timers wake GetMessageW with zero polling
        string className = $"CoveComposeLoop_{Environment.ProcessId}_{Environment.TickCount64}";
        HMODULE hInstance = PInvoke.GetModuleHandle((PCWSTR)null);
        fixed (char* pClass = className)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &StaticMsgWndProc,
                hInstance = hInstance,
                lpszClassName = pClass
            };
            _msgClassAtom = PInvoke.RegisterClassEx(&wc);
            _msgHwnd = PInvoke.CreateWindowEx(
                0,
                pClass,
                null,
                0,
                0, 0, 0, 0,
                new HWND(-3), // HWND_MESSAGE
                HMENU.Null,
                hInstance,
                null);
        }
        LoopInstances[(nint)_msgHwnd.Value] = this;
    }

    public void Post(Action action)
    {
        if (_disposed) return;
        _postedActions.Enqueue(action);
        if (!_postSignaled)
        {
            _postSignaled = true;
            PInvoke.PostMessage(_msgHwnd, WM_APP_POST, 0, 0);
        }
    }

    public void MarkDirty(DirtyTopics topics)
    {
        if (_disposed || topics == DirtyTopics.None) return;
        if (_dirtyTracker.Mark(topics))
        {
            PInvoke.PostMessage(_msgHwnd, WM_APP_DIRTY, 0, 0);
        }
    }

    /// <summary>
    /// Registers an active per-frame animation callback (e.g. Dock 120Hz raised-cosine wave or media EQ).
    /// Return true while still animating; return false once settled so the timer detaches to 0% CPU.
    /// </summary>
    public void RequestFrameLoop(Func<double, bool> stepCallback)
    {
        if (_disposed) return;
        if (!IsOnUiThread)
        {
            Post(() => RequestFrameLoop(stepCallback));
            return;
        }

        if (!_frameCallbacks.Contains(stepCallback))
            _frameCallbacks.Add(stepCallback);

        EnsureFrameTimerStarted();
    }

    public void CancelFrameLoop(Func<double, bool> stepCallback)
    {
        if (!IsOnUiThread)
        {
            Post(() => CancelFrameLoop(stepCallback));
            return;
        }

        _frameCallbacks.Remove(stepCallback);
        if (_frameCallbacks.Count == 0)
            StopFrameTimer();
    }

    public nuint StartTimer(uint intervalMs, Action onTick)
    {
        var timer = _dispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(Math.Max(1, intervalMs));
        timer.IsRepeating = true;
        timer.Tick += (_, _) =>
        {
            if (!_disposed) onTick();
        };
        timer.Start();
        GCHandle handle = GCHandle.Alloc(timer);
        return (nuint)(nint)GCHandle.ToIntPtr(handle);
    }

    public void StopTimer(ref nuint timerHandle)
    {
        if (timerHandle == 0) return;
        var gh = GCHandle.FromIntPtr((nint)timerHandle);
        timerHandle = 0;
        if (gh.Target is DispatcherQueueTimer t)
            t.Stop();
        gh.Free();
    }

    public void Run()
    {
        if (_disposed) return;
        _running = true;

        MSG msg;
        while (_running && PInvoke.GetMessage(&msg, HWND.Null, 0, 0) > 0)
        {
            PInvoke.TranslateMessage(&msg);
            PInvoke.DispatchMessage(&msg);
        }
    }

    public void Shutdown()
    {
        if (!_running) return;
        _running = false;
        Post(() => PInvoke.PostQuitMessage(0));
    }

    private void EnsureFrameTimerStarted()
    {
        if (_frameTimerActive || _disposed) return;
        _frameTimerActive = true;
        _lastFrameSeconds = _clock.Elapsed.TotalSeconds;
        // 8ms (~120Hz) timer while animating; detaches completely to 0% CPU when all callbacks return false
        PInvoke.SetTimer(_msgHwnd, FrameTimerId, 8, null);
    }

    private void StopFrameTimer()
    {
        if (!_frameTimerActive) return;
        _frameTimerActive = false;
        if (!_msgHwnd.IsNull)
            PInvoke.KillTimer(_msgHwnd, FrameTimerId);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static LRESULT StaticMsgWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (LoopInstances.TryGetValue((nint)hwnd.Value, out var loop))
            return loop.MsgWndProc(hwnd, msg, wParam, lParam);
        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private LRESULT MsgWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == WM_APP_POST)
        {
            _postSignaled = false;
            DrainPostedActions();
            return new LRESULT(0);
        }

        if (msg == WM_APP_DIRTY)
        {
            FlushDirtyTopics();
            return new LRESULT(0);
        }

        if (msg == PInvoke.WM_TIMER && wParam.Value == FrameTimerId)
        {
            StepFrameCallbacks();
            return new LRESULT(0);
        }

        if (msg == WM_APP_FRAME)
        {
            StepFrameCallbacks();
            return new LRESULT(0);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void DrainPostedActions()
    {
        int safety = 0;
        while (safety++ < 256 && _postedActions.TryDequeue(out var act))
        {
            try { act(); }
            catch { /* Individual UI actions must never tear down the message loop */ }
        }
        if (!_postedActions.IsEmpty && !_postSignaled)
        {
            _postSignaled = true;
            PInvoke.PostMessage(_msgHwnd, WM_APP_POST, 0, 0);
        }
    }

    private void FlushDirtyTopics()
    {
        var dirty = _dirtyTracker.ConsumeAll();
        if (dirty != DirtyTopics.None)
        {
            try { DirtyFlush?.Invoke(dirty); }
            catch { }
        }
    }

    private void StepFrameCallbacks()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastFrameSeconds;
        _lastFrameSeconds = now;
        if (dt <= 0.0005) return;
        if (dt > 0.04) dt = 1.0 / 60.0;

        for (int i = _frameCallbacks.Count - 1; i >= 0; i--)
        {
            bool keepGoing = false;
            try { keepGoing = _frameCallbacks[i](dt); }
            catch { keepGoing = false; }

            if (!keepGoing)
                _frameCallbacks.RemoveAt(i);
        }

        if (_frameCallbacks.Count == 0)
            StopFrameTimer();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        StopFrameTimer();

        LoopInstances.TryRemove((nint)_msgHwnd.Value, out _);
        if (!_msgHwnd.IsNull)
            PInvoke.DestroyWindow(_msgHwnd);
        if (_msgClassAtom != 0)
            PInvoke.UnregisterClass((PCWSTR)(char*)_msgClassAtom, PInvoke.GetModuleHandle((PCWSTR)null));

        _graphics.Dispose();
        _compositor.Dispose();
        try { _ = _dqController.ShutdownQueueAsync(); } catch { }
        PInvoke.OleUninitialize();
    }
}
