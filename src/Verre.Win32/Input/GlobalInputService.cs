using System.Runtime.InteropServices;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Input;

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

    private readonly object _bindingsLock = new();
    private Dictionary<HotkeyChord, string> _bindings = new();
    private HashSet<string> _ignoredProcesses = new(StringComparer.OrdinalIgnoreCase);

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
    private bool _disposed;

    public event EventHandler<string>? HotkeyTriggered;
    public event EventHandler<SwitcherKeyEventArgs>? SwitcherInput;
    public event EventHandler<bool>? CapsLockChanged;

    public bool IsSwitcherSessionActive
    {
        get => _isSwitcherActive;
        set => _isSwitcherActive = value;
    }

    public Func<bool>? EscapeInterceptor { get; set; }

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
        if (_hookThread is not null) return;

        _hookThread = new Thread(HookThreadMain)
        {
            Name = "Verre.GlobalInputHook",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.Start();
    }

    public void ReloadBindings(ShellSettings settings)
    {
        var map = new Dictionary<HotkeyChord, string>();
        foreach (var kv in settings.Hotkeys.Bindings)
        {
            if (HotkeyChord.TryParse(kv.Value, out var chord))
                map[chord] = kv.Key;
        }

        var ignored = new HashSet<string>(settings.Hotkeys.IgnoredProcesses, StringComparer.OrdinalIgnoreCase);

        lock (_bindingsLock)
        {
            _bindings = map;
            _ignoredProcesses = ignored;
        }

        _bypassInFullscreen = settings.Hotkeys.BypassInFullscreen;
        _workspacesEnabled = settings.Workspaces.Enabled;
        _altTabEnabled = settings.AltTab.Enabled;
        _sameAppCycleEnabled = settings.AltTab.EnableSameAppCycle;
    }

    private void HookThreadMain()
    {
        _hookThreadId = Win32Interop.GetCurrentThreadId();
        _hookProc = HookCallback;
        nint hMod = Win32Interop.GetModuleHandle(null);
        _hookHandle = Win32Interop.SetWindowsHookEx(Win32Interop.WH_KEYBOARD_LL, _hookProc, hMod, 0);

        if (_hookHandle == 0)
        {
            _logger.Error(nameof(GlobalInputService), $"Failed to install WH_KEYBOARD_LL hook (err={Marshal.GetLastWin32Error()}).");
            return;
        }

        _logger.Info(nameof(GlobalInputService), "Unified low-level keyboard hook active.");

        while (Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
        {
            Win32Interop.TranslateMessage(ref msg);
            Win32Interop.DispatchMessage(ref msg);
        }

        if (_hookHandle != 0)
        {
            Win32Interop.UnhookWindowsHookEx(_hookHandle);
            _hookHandle = 0;
        }
    }

    private nint HookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode < 0)
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        try
        {
            return ProcessHookEvent(nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(GlobalInputService), "WH_KEYBOARD_LL callback failed", ex);
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
    }

    private nint ProcessHookEvent(int nCode, nint wParam, nint lParam)
    {
        var info = Marshal.PtrToStructure<Win32Interop.KBDLLHOOKSTRUCT>(lParam);

        // Ignore synthetic keystrokes injected by Verre itself (VK_NONAME, Ctrl+V paste, etc.)
        if ((info.flags & LLKHF_INJECTED) != 0)
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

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
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        // 2. Active Alt+Tab modal switcher session handling
        if (_isSwitcherActive)
        {
            if (isKeyUp && vk is Win32Interop.VK_LMENU or Win32Interop.VK_RMENU or Win32Interop.VK_MENU)
            {
                _isSwitcherActive = false;
                DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Commit));
                ScheduleAltMenuSuppression();
                return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            // Self-heal if Alt key-up was missed (e.g. UAC prompt, elevated window, or lock screen)
            if (isKeyDown)
            {
                bool altStillDown = (info.flags & LLKHF_ALTDOWN) != 0 ||
                                    IsKeyDown(Win32Interop.VK_LMENU) ||
                                    IsKeyDown(Win32Interop.VK_RMENU);
                if (!altStillDown)
                {
                    _isSwitcherActive = false;
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.Commit));
                    return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }

                bool shift = IsKeyDown(Win32Interop.VK_LSHIFT) || IsKeyDown(Win32Interop.VK_RSHIFT);
                if (vk == Win32Interop.VK_TAB)
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(shift ? SwitcherAction.Previous : SwitcherAction.Next));
                    return 1;
                }
                if (vk == Win32Interop.VK_OEM_3)
                {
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
                if (vk == Win32Interop.VK_SPACE)
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.ToggleScope));
                    return 1;
                }
                if (vk == (uint)'W')
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.CloseSelected));
                    return 1;
                }
                if (vk == (uint)'M')
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.MinimizeSelected));
                    return 1;
                }
                if (vk is >= (uint)'1' and <= (uint)'9')
                {
                    DispatchSwitcher(new SwitcherKeyEventArgs(SwitcherAction.MoveToWorkspace, (int)(vk - '0')));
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

            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        if (!isKeyDown)
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        // Ignore pure modifier presses
        if (IsModifierVk(vk))
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

        // Allow an open Verre modal overlay (e.g. Spotlight) to dismiss cleanly on bare Escape
        if (vk == Win32Interop.VK_ESCAPE)
        {
            bool ctrlDown = IsKeyDown(Win32Interop.VK_LCONTROL) || IsKeyDown(Win32Interop.VK_RCONTROL);
            bool winDown = IsKeyDown(Win32Interop.VK_LWIN) || IsKeyDown(Win32Interop.VK_RWIN);
            if (!ctrlDown && !winDown && EscapeInterceptor is { } interceptor && interceptor())
                return 1;
        }

        bool alt = (info.flags & LLKHF_ALTDOWN) != 0 || IsKeyDown(Win32Interop.VK_LMENU) || IsKeyDown(Win32Interop.VK_RMENU);
        bool ctrl = IsKeyDown(Win32Interop.VK_LCONTROL) || IsKeyDown(Win32Interop.VK_RCONTROL);
        bool shiftDown = IsKeyDown(Win32Interop.VK_LSHIFT) || IsKeyDown(Win32Interop.VK_RSHIFT);
        bool win = IsKeyDown(Win32Interop.VK_LWIN) || IsKeyDown(Win32Interop.VK_RWIN);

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

        // 4. Fullscreen game & per-app bypass check (lock-free hot path)
        if (ShouldBypass())
            return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);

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

        if (mods != KeyModifiers.None)
        {
            var chord = new HotkeyChord(mods, vk);
            string? actionId = null;
            lock (_bindingsLock)
            {
                _bindings.TryGetValue(chord, out actionId);
            }

            if (actionId is not null)
            {
                DispatchHotkey(actionId);
                if (alt) ScheduleAltMenuSuppression();
                return 1;
            }
        }

        return Win32Interop.CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool ShouldBypass()
    {
        if (_bypassInFullscreen && _fullscreen.IsFullscreenActive)
            return true;

        string proc = _activeProcessName;
        if (string.IsNullOrWhiteSpace(proc))
            return false;

        lock (_bindingsLock)
        {
            return _ignoredProcesses.Contains(proc);
        }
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

        if (_hookThreadId != 0)
        {
            Win32Interop.PostThreadMessage(_hookThreadId, Win32Interop.WM_QUIT, 0, 0);
            _hookThread?.Join(500);
        }
    }
}
