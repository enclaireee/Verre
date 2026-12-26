using System.Runtime.InteropServices;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Input;

/// <summary>
/// Consolidated low-level WH_KEYBOARD_LL hook running on a dedicated high-priority Win32 message thread.
/// Dispatches all global hotkeys and Alt+Tab modal switcher input with &lt;0.2ms hook overhead,
/// suppresses Alt menu-bar activation via VK_NONAME, and honors fullscreen/per-app bypass lists.
/// </summary>
public sealed class GlobalInputService : IGlobalInputService
{
    private const uint LLKHF_INJECTED = 0x00000010;
    private const uint LLKHF_ALTDOWN = 0x00000020;

    private readonly ISettingsStore _settingsStore;
    private readonly IFullscreenDetector _fullscreen;
    private readonly IForegroundWindowService _foreground;
    private readonly IShellLogger _logger;

    private readonly object _lifecycleLock = new();
    private readonly ManualResetEventSlim _hookReady = new(false);
    private volatile BindingsSnapshot _snapshot = BindingsSnapshot.Empty;
    private volatile Func<bool>? _escapeInterceptor;

    private volatile bool _bypassInFullscreen = true;
    private volatile bool _workspacesEnabled = true;
    private volatile bool _altTabEnabled = true;
    private volatile bool _sameAppCycleEnabled = true;
    private volatile bool _isSwitcherActive;
    private volatile string _activeProcessName = string.Empty;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private nint _hookHandle;
    private Win32Interop.LowLevelKeyboardProc? _hookProc;
    private volatile bool _disposed;

    public event EventHandler<string>? HotkeyTriggered;
    public event EventHandler<SwitcherKeyEventArgs>? SwitcherInput;
    public event EventHandler<bool>? CapsLockChanged;

    public bool IsSwitcherSessionActive
    {
        get => _isSwitcherActive;
        set => _isSwitcherActive = value;
    }

    public Func<bool>? EscapeInterceptor
    {
        get => _escapeInterceptor;
        set => _escapeInterceptor = value;
    }

    public GlobalInputService(
        ISettingsStore settingsStore,
        IFullscreenDetector fullscreen,
        IForegroundWindowService foreground,
        IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _fullscreen = fullscreen;
        _foreground = foreground;
        _logger = logger;

        ReloadBindings(settingsStore.Current);
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _foreground.ForegroundChanged += OnForegroundChanged;
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings) => ReloadBindings(settings);

    private void OnForegroundChanged(object? sender, ActiveAppSnapshot snap)
    {
        _activeProcessName = !string.IsNullOrWhiteSpace(snap.ExecutablePath)
            ? Path.GetFileNameWithoutExtension(snap.ExecutablePath)
            : snap.AppName;
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_hookThread is not null || _disposed) return;

            _hookThread = new Thread(HookThreadMain)
            {
                Name = "Cove.GlobalInputHook",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _hookThread.Start();
        }
    }

    public void ReloadBindings(ShellSettings settings)
    {
        var map = new Dictionary<HotkeyChord, string>(settings.Hotkeys.Bindings.Count);
        bool hasBareShiftBinding = false;
        foreach (var kv in settings.Hotkeys.Bindings)
        {
            if (HotkeyChord.TryParse(kv.Value, out var chord))
            {
                map[chord] = kv.Key;
                if (chord.Modifiers == KeyModifiers.Shift)
                    hasBareShiftBinding = true;
            }
        }

        var ignored = new HashSet<string>(settings.Hotkeys.IgnoredProcesses, StringComparer.OrdinalIgnoreCase);

        // Atomic immutable snapshot swap -> zero locks on WH_KEYBOARD_LL hot path
        _snapshot = new BindingsSnapshot(map, ignored, hasBareShiftBinding);

        _bypassInFullscreen = settings.Hotkeys.BypassInFullscreen;
        _workspacesEnabled = settings.Workspaces.Enabled;
        _altTabEnabled = settings.AltTab.Enabled;
        _sameAppCycleEnabled = settings.AltTab.EnableSameAppCycle;
    }

    private void HookThreadMain()
    {
        try
        {
            Volatile.Write(ref _hookThreadId, Win32Interop.GetCurrentThreadId());
            _hookProc = HookCallback;
            nint hMod = Win32Interop.GetModuleHandle(null);
            nint handle = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _hookProc, hMod, 0);
            Interlocked.Exchange(ref _hookHandle, handle);
            _hookReady.Set();

            if (handle == 0)
            {
                _logger.Error(nameof(GlobalInputService), $"Failed to install WH_KEYBOARD_LL hook (err={Marshal.GetLastWin32Error()}).");
                return;
            }

            _logger.Info(nameof(GlobalInputService), "Unified low-level keyboard hook active.");

            while (!_disposed && Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
            {
                Win32Interop.TranslateMessage(ref msg);
                Win32Interop.DispatchMessage(ref msg);
            }
        }
        finally
        {
            _hookReady.Set();
            nint h = Interlocked.Exchange(ref _hookHandle, 0);
            if (h != 0)
                Win32Interop.UnhookWindowsHookEx(h);
        }
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        nint hook = Volatile.Read(ref _hookHandle);
        if (nCode < 0)
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        try
        {
            return ProcessHookEvent(hook, nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(GlobalInputService), "WH_KEYBOARD_LL callback failed", ex);
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);
        }
    }

    private unsafe nint ProcessHookEvent(nint hook, int nCode, nint wParam, nint lParam)
    {
        if (lParam == 0)
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        // Zero-allocation unsafe pointer read instead of Marshal.PtrToStructure per OS keystroke
        Win32Interop.KBDLLHOOKSTRUCT info = *(Win32Interop.KBDLLHOOKSTRUCT*)lParam;

        // Ignore synthetic keystrokes injected by Cove itself (VK_NONAME, Ctrl+V paste, etc.)
        if ((info.flags & LLKHF_INJECTED) != 0)
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        int msg = wParam.ToInt32();
        bool isKeyDown = msg is Win32Interop.WM_KEYDOWN or Win32Interop.WM_SYSKEYDOWN;
        bool isKeyUp = msg is Win32Interop.WM_KEYUP or Win32Interop.WM_SYSKEYUP;
        uint vk = info.vkCode;

        // 1. CapsLock state change for Unified Notch OSD
        if (isKeyUp && vk == Win32Interop.VK_CAPITAL)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    bool on = (Win32Interop.GetKeyState(Win32Interop.VK_CAPITAL) & 0x0001) != 0;
                    CapsLockChanged?.Invoke(this, on);
                }
                catch (Exception ex)
                {
                    _logger.Error(nameof(GlobalInputService), "CapsLock handler threw", ex);
                }
            });
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        // 2. Active Alt+Tab modal switcher session handling
        if (_isSwitcherActive)
        {
            if (isKeyUp && vk is Win32Interop.VK_LMENU or Win32Interop.VK_RMENU or Win32Interop.VK_MENU)
            {
                _isSwitcherActive = false;
                DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Commit));
                ScheduleAltMenuSuppression();
                return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);
            }

            // Self-heal if Alt key-up was missed (e.g. UAC prompt, elevated window, or lock screen)
            if (isKeyDown)
            {
                bool altStillDown = (info.flags & LLKHF_ALTDOWN) != 0 || IsKeyDown(Win32Interop.VK_MENU);
                if (!altStillDown)
                {
                    _isSwitcherActive = false;
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Commit));
                    return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);
                }

                if (vk == Win32Interop.VK_TAB)
                {
                    bool shift = IsKeyDown(Win32Interop.VK_SHIFT);
                    DispatchSwitcher(new SwitcherKeyEventArgs(shift ? SwitcherAction.Previous : SwitcherAction.Next));
                    return 1;
                }
                if (vk == Win32Interop.VK_OEM_3)
                {
                    bool shift = IsKeyDown(Win32Interop.VK_SHIFT);
                    DispatchSwitcher(new SwitcherKeyEventArgs(shift ? SwitcherAction.SameAppPrevious : SwitcherAction.SameAppNext));
                    return 1;
                }
                if (vk == Win32Interop.VK_RIGHT)
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Next));
                    return 1;
                }
                if (vk == Win32Interop.VK_LEFT)
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Previous));
                    return 1;
                }
                if (vk == Win32Interop.VK_RETURN)
                {
                    _isSwitcherActive = false;
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Commit));
                    ScheduleAltMenuSuppression();
                    return 1;
                }
                if (vk == Win32Interop.VK_DELETE)
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.CloseSelected));
                    return 1;
                }
                if (vk == Win32Interop.VK_BACK)
                {
                    bool ctrlHeld = IsKeyDown(Win32Interop.VK_CONTROL);
                    DispatchSwitcher(new SwitcherKeyEventArgs(ctrlHeld ? SwitcherAction.FilterClear : SwitcherAction.FilterBackspace));
                    return 1;
                }
                if (vk == Win32Interop.VK_SPACE)
                {
                    bool ctrlHeld = IsKeyDown(Win32Interop.VK_CONTROL);
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.ToggleScope, WorkspaceNumber: ctrlHeld ? 1 : 0));
                    return 1;
                }
                if (vk is >= (uint)'1' and <= (uint)'9')
                {
                    int digit = (int)(vk - '0');
                    bool shiftHeld = IsKeyDown(Win32Interop.VK_SHIFT);
                    DispatchSwitcher(new SwitcherKeyEventArgs(
                        shiftHeld ? SwitcherAction.MoveToWorkspace : SwitcherAction.JumpToIndex,
                        digit));
                    return 1;
                }
                if (vk == (uint)'M' && IsKeyDown(Win32Interop.VK_CONTROL))
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.MinimizeSelected));
                    return 1;
                }
                if (vk == (uint)'W' && IsKeyDown(Win32Interop.VK_CONTROL))
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.CloseSelected));
                    return 1;
                }
                if (vk is >= (uint)'A' and <= (uint)'Z' && !IsKeyDown(Win32Interop.VK_CONTROL))
                {
                    char c = (char)('a' + (vk - 'A'));
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.FilterAppendChar, TypedChar: c));
                    return 1;
                }
                if (vk == Win32Interop.VK_OEM_MINUS && !IsKeyDown(Win32Interop.VK_CONTROL))
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.FilterAppendChar, TypedChar: '-'));
                    return 1;
                }
                if (vk == Win32Interop.VK_OEM_PERIOD && !IsKeyDown(Win32Interop.VK_CONTROL))
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.FilterAppendChar, TypedChar: '.'));
                    return 1;
                }
                if (vk == Win32Interop.VK_ESCAPE)
                {
                    _isSwitcherActive = false;
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Cancel));
                    ScheduleAltMenuSuppression();
                    return 1;
                }
            }

            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        if (!isKeyDown)
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        // Ignore pure modifier presses
        if (IsModifierVk(vk))
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        // Lock-free fast path for Escape dismissal of open Cove overlays (e.g. Spotlight)
        if (vk == Win32Interop.VK_ESCAPE && _escapeInterceptor is { } interceptor)
        {
            if (!IsKeyDown(Win32Interop.VK_CONTROL) &&
                !IsKeyDown(Win32Interop.VK_LWIN) &&
                !IsKeyDown(Win32Interop.VK_RWIN) &&
                interceptor())
            {
                return 1;
            }
        }

        // Minimize GetAsyncKeyState syscalls on normal typing:
        // LLKHF_ALTDOWN is 0 syscalls, VK_CONTROL is 1 syscall, VK_LWIN/RWIN is 1-2 syscalls.
        var snapshot = _snapshot;
        bool alt = (info.flags & LLKHF_ALTDOWN) != 0;
        bool ctrl = IsKeyDown(Win32Interop.VK_CONTROL);
        bool win = IsKeyDown(Win32Interop.VK_LWIN) || IsKeyDown(Win32Interop.VK_RWIN);

        if (!alt && !ctrl && !win && !snapshot.HasBareShiftBinding)
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        if (!alt && ctrl)
            alt = IsKeyDown(Win32Interop.VK_MENU);

        bool shiftDown = IsKeyDown(Win32Interop.VK_SHIFT);

        // 3. Emergency safety hotkeys ALWAYS bypass fullscreen / ignore rules
        if (ctrl && alt && shiftDown && !win)
        {
            if (vk == (uint)'T')
            {
                DispatchHotkey("emergency.taskbar");
                ScheduleAltMenuSuppression();
                return 1;
            }
            if (vk == (uint)'W')
            {
                DispatchHotkey("emergency.workspaces");
                ScheduleAltMenuSuppression();
                return 1;
            }
        }

        // 4. Fullscreen game & per-app bypass check (100% lock-free via volatile snapshot)
        if (ShouldBypass(snapshot))
            return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);

        // 5. Alt+Tab / Alt+` Fluid Switcher trigger
        if (_altTabEnabled && alt && !ctrl && !win)
        {
            if (vk == Win32Interop.VK_TAB)
            {
                _isSwitcherActive = true;
                DispatchSwitcher(new SwitcherKeyEventArgs(shiftDown ? SwitcherAction.Previous : SwitcherAction.Next));
                ScheduleAltMenuSuppression();
                return 1;
            }
            if (_sameAppCycleEnabled && vk == Win32Interop.VK_OEM_3)
            {
                _isSwitcherActive = true;
                DispatchSwitcher(new SwitcherKeyEventArgs(shiftDown ? SwitcherAction.SameAppPrevious : SwitcherAction.SameAppNext));
                ScheduleAltMenuSuppression();
                return 1;
            }
        }

        // 6. Linux-style Workspaces & Window Snapping hotkeys
        if (_workspacesEnabled)
        {
            // Alt+1..9 -> switch workspace, Alt+Shift+1..9 -> move active window to workspace
            if (alt && !ctrl && !win && vk is >= (uint)'1' and <= (uint)'9')
            {
                int wsNum = (int)(vk - '0');
                DispatchHotkey(shiftDown ? $"workspace.move.{wsNum}" : $"workspace.switch.{wsNum}");
                ScheduleAltMenuSuppression();
                return 1;
            }

            // Ctrl+Alt+Left/Right -> cycle occupied workspaces (avoids overriding browser Alt+Left/Right)
            if (ctrl && alt && !win && !shiftDown)
            {
                if (vk == Win32Interop.VK_LEFT)
                {
                    DispatchHotkey("workspace.prev");
                    ScheduleAltMenuSuppression();
                    return 1;
                }
                if (vk == Win32Interop.VK_RIGHT)
                {
                    DispatchHotkey("workspace.next");
                    ScheduleAltMenuSuppression();
                    return 1;
                }
            }

            // Win+Alt+Arrows -> Smart keyboard snapping (halves/thirds/maximize/center)
            if (win && alt && !ctrl && !shiftDown)
            {
                string? snap = vk switch
                {
                    Win32Interop.VK_LEFT => "snap.left",
                    Win32Interop.VK_RIGHT => "snap.right",
                    Win32Interop.VK_UP => "snap.up",
                    Win32Interop.VK_DOWN => "snap.down",
                    _ => null
                };
                if (snap is not null)
                {
                    DispatchHotkey(snap);
                    ScheduleAltMenuSuppression();
                    return 1;
                }
            }
        }

        // 7. User-configured chord bindings (Spotlight, Clipboard, Scratchpad, Capture, AutoTile, Float, Sticky)
        KeyModifiers mods = KeyModifiers.None;
        if (alt) mods |= KeyModifiers.Alt;
        if (ctrl) mods |= KeyModifiers.Control;
        if (shiftDown) mods |= KeyModifiers.Shift;
        if (win) mods |= KeyModifiers.Win;

        if (mods != KeyModifiers.None && snapshot.Bindings.TryGetValue(new HotkeyChord(mods, vk), out string? actionId))
        {
            DispatchHotkey(actionId);
            if (alt) ScheduleAltMenuSuppression();
            return 1;
        }

        return Win32Interop.CallNextHookEx(hook, nCode, wParam, lParam);
    }

    private bool ShouldBypass(BindingsSnapshot snapshot)
    {
        if (_bypassInFullscreen && _fullscreen.IsFullscreenActive)
            return true;

        string proc = _activeProcessName;
        if (string.IsNullOrWhiteSpace(proc))
            return false;

        return snapshot.IgnoredProcesses.Contains(proc);
    }

    private static bool IsKeyDown(int vk) => (Win32Interop.GetAsyncKeyState(vk) & 0x8000) != 0;

    private static bool IsModifierVk(uint vk) => vk is
        Win32Interop.VK_SHIFT or Win32Interop.VK_LSHIFT or Win32Interop.VK_RSHIFT or
        Win32Interop.VK_CONTROL or Win32Interop.VK_LCONTROL or Win32Interop.VK_RCONTROL or
        Win32Interop.VK_MENU or Win32Interop.VK_LMENU or Win32Interop.VK_RMENU or
        Win32Interop.VK_LWIN or Win32Interop.VK_RWIN;

    private void DispatchHotkey(string actionId)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { HotkeyTriggered?.Invoke(this, actionId); }
            catch (Exception ex) { _logger.Error(nameof(GlobalInputService), $"Hotkey '{actionId}' handler threw", ex); }
        });
    }

    private void DispatchSwitcher(SwitcherKeyEventArgs args)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { SwitcherInput?.Invoke(this, args); }
            catch (Exception ex) { _logger.Error(nameof(GlobalInputService), $"Switcher action '{args.Action}' threw", ex); }
        });
    }

    private static void ScheduleAltMenuSuppression()
    {
        ThreadPool.QueueUserWorkItem(_ => Win32Interop.SuppressAltMenuActivation());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _foreground.ForegroundChanged -= OnForegroundChanged;

        Thread? thread;
        lock (_lifecycleLock)
            thread = _hookThread;

        if (thread is not null)
        {
            if (Volatile.Read(ref _hookThreadId) == 0)
            {
                try { _hookReady.Wait(200); } catch { }
            }

            uint tid = Volatile.Read(ref _hookThreadId);
            if (tid != 0)
                Win32Interop.PostThreadMessage(tid, Win32Interop.WM_QUIT, 0, 0);

            thread.Join(500);
        }

        // Guaranteed fallback unhook if thread was still exiting or blocked
        nint remainingHook = Interlocked.Exchange(ref _hookHandle, 0);
        if (remainingHook != 0)
            Win32Interop.UnhookWindowsHookEx(remainingHook);

        _hookReady.Dispose();
    }

    private sealed class BindingsSnapshot(
        Dictionary<HotkeyChord, string> bindings,
        HashSet<string> ignoredProcesses,
        bool hasBareShiftBinding)
    {
        public static readonly BindingsSnapshot Empty = new(
            new Dictionary<HotkeyChord, string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            hasBareShiftBinding: false);

        public Dictionary<HotkeyChord, string> Bindings { get; } = bindings;
        public HashSet<string> IgnoredProcesses { get; } = ignoredProcesses;
        public bool HasBareShiftBinding { get; } = hasBareShiftBinding;
    }
}
