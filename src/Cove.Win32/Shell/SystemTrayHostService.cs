using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Shell;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Non-destructive Windows notification-area (system tray) icon host.
/// Creates a lightweight invisible Shell_TrayWnd proxy ahead of Explorer's Shell_TrayWnd,
/// intercepts Shell_NotifyIcon WM_COPYDATA messages, ALWAYS forwards them unchanged to Explorer
/// so Explorer stays 100% in sync, and surfaces live background app icons to Cove's UI.
/// </summary>
public sealed class SystemTrayHostService : ISystemTrayHostService
{
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int NIN_SELECT = 0x0400;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint WM_USER = 0x0400;

    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;
    private readonly object _sync = new();
    private readonly Dictionary<(nint Hwnd, uint Id), HostedTrayIcon> _icons = new();
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    private Thread? _hostThread;
    private uint _hostThreadId;
    private nint _proxyHwnd;
    private nint _explorerTrayHwnd;
    private uint _msgTaskbarCreated;
    private WndProcDelegate? _wndProc;
    private bool _started;
    private volatile bool _disposed;

    public event EventHandler? IconsChanged;

    public SystemTrayHostService(ISettingsStore settingsStore, IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _logger = logger;
    }

    public void Start()
    {
        if (_started || _disposed || !_settingsStore.Current.TopBar.EnableSystemTrayHost)
            return;

        _started = true;
        _msgTaskbarCreated = Win32Interop.RegisterWindowMessage("TaskbarCreated");

        _hostThread = new Thread(HostMessageLoop)
        {
            Name = "Cove.SystemTrayProxy",
            IsBackground = true
        };
        _hostThread.SetApartmentState(ApartmentState.STA);
        _hostThread.Start();
    }

    public IReadOnlyList<HostedTrayIcon> GetIcons()
    {
        lock (_sync)
        {
            var list = new List<HostedTrayIcon>(_icons.Count);
            foreach (var item in _icons.Values)
            {
                if (!item.IsHidden)
                    list.Add(item);
            }
            list.Sort(static (a, b) => string.Compare(a.Tooltip, b.Tooltip, StringComparison.OrdinalIgnoreCase));
            return list;
        }
    }

    public void PruneDeadIcons()
    {
        bool removed = false;
        lock (_sync)
        {
            var deadKeys = new List<(nint, uint)>();
            foreach (var kv in _icons)
            {
                if (kv.Key.Hwnd == 0 || !Win32Interop.IsWindow(kv.Key.Hwnd))
                    deadKeys.Add(kv.Key);
            }

            foreach (var k in deadKeys)
            {
                _icons.Remove(k);
                removed = true;
            }
        }

        if (removed)
            IconsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Temporarily yields Z-order below Explorer's real Shell_TrayWnd while SHAppBarMessage runs,
    /// because shell32's SHAppBarMessage allocates shared memory in the PID of whichever Shell_TrayWnd
    /// FindWindow finds first.
    /// </summary>
    public void RunWithExplorerTrayOnTop(Action action)
    {
        nint proxy = _proxyHwnd;
        if (proxy == 0)
        {
            action();
            return;
        }

        Win32Interop.SetWindowPos(
            proxy,
            new nint(1), // HWND_BOTTOM
            0, 0, 0, 0,
            Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOACTIVATE);
        try
        {
            action();
        }
        finally
        {
            if (!_disposed && _proxyHwnd == proxy)
            {
                Win32Interop.SetWindowPos(
                    proxy,
                    0, // HWND_TOP
                    0, 0, 0, 0,
                    Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOACTIVATE);
            }
        }
    }

    public void SendClick(HostedTrayIcon icon, bool rightClick, bool doubleClick, int screenPxX, int screenPxY)
    {
        if (icon.OwnerHwnd == 0 || !Win32Interop.IsWindow(icon.OwnerHwnd) || icon.CallbackMessage == 0)
        {
            PruneDeadIcons();
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                Win32Interop.GetWindowThreadProcessId(icon.OwnerHwnd, out uint pid);
                if (pid != 0)
                    AllowSetForegroundWindow(pid);

                bool isV4 = icon.Version >= 4;
                nint wParam = isV4
                    ? (nint)((screenPxY << 16) | (screenPxX & 0xFFFF))
                    : (nint)icon.IconId;

                void SendMsg(int mouseMsg)
                {
                    nint lParam = isV4
                        ? (nint)(((int)icon.IconId << 16) | (mouseMsg & 0xFFFF))
                        : (nint)mouseMsg;
                    PostMessage(icon.OwnerHwnd, icon.CallbackMessage, wParam, lParam);
                }

                SendMsg(WM_MOUSEMOVE);
                if (rightClick)
                {
                    SendMsg(WM_RBUTTONDOWN);
                    SendMsg(WM_RBUTTONUP);
                    if (isV4)
                        SendMsg(WM_CONTEXTMENU);
                }
                else if (doubleClick)
                {
                    SendMsg(WM_LBUTTONDBLCLK);
                    SendMsg(WM_LBUTTONUP);
                }
                else
                {
                    SendMsg(WM_LBUTTONDOWN);
                    SendMsg(WM_LBUTTONUP);
                    if (isV4)
                        SendMsg(NIN_SELECT);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn(nameof(SystemTrayHostService), $"SendClick failed for {icon.ProcessName}: {ex.Message}");
            }
        });
    }

    private void HostMessageLoop()
    {
        _hostThreadId = Win32Interop.GetCurrentThreadId();
        _explorerTrayHwnd = FindExplorerTrayWindow();
        _wndProc = ProxyWndProc;

        nint hInst = Win32Interop.GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInst,
            lpszClassName = "Shell_TrayWnd"
        };

        ushort atom = RegisterClassEx(ref wc);
        if (atom == 0)
        {
            _logger.Warn(nameof(SystemTrayHostService), $"Could not register Shell_TrayWnd proxy class (err={Marshal.GetLastWin32Error()}).");
            return;
        }

        try
        {
            // Invisible, zero-footprint top-level proxy window placed ahead of Explorer's Shell_TrayWnd
            _proxyHwnd = CreateWindowEx(
                Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOACTIVATE,
                "Shell_TrayWnd",
                string.Empty,
                Win32Interop.WS_POPUP,
                -32000, -32000, 1, 1,
                0, 0, hInst, 0);

            if (_proxyHwnd == 0)
            {
                _logger.Warn(nameof(SystemTrayHostService), $"Could not create Shell_TrayWnd proxy (err={Marshal.GetLastWin32Error()}).");
                return;
            }

            // Ensure our proxy sits above Explorer's Shell_TrayWnd in Z-order so FindWindow("Shell_TrayWnd") hits us first
            Win32Interop.SetWindowPos(
                _proxyHwnd,
                0, // HWND_TOP
                0, 0, 0, 0,
                Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOACTIVATE);

            _logger.Info(nameof(SystemTrayHostService), "Non-destructive Shell_TrayWnd notification proxy active.");

            // Ask already-running background apps (Discord, Steam, VPNs, etc.) to re-register their tray icons
            if (_msgTaskbarCreated != 0)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(350).ConfigureAwait(false);
                    if (!_disposed)
                        Win32Interop.SendNotifyMessage(Win32Interop.HWND_BROADCAST, _msgTaskbarCreated, 0, 0);
                });
            }

            while (!_disposed && Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
            {
                Win32Interop.TranslateMessage(ref msg);
                Win32Interop.DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (_proxyHwnd != 0)
            {
                DestroyWindow(_proxyHwnd);
                _proxyHwnd = 0;
            }
            UnregisterClass("Shell_TrayWnd", hInst);
        }
    }

    private nint ProxyWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == Win32Interop.WM_COPYDATA && lParam != 0)
        {
            var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);

            // 1. Always forward unchanged to Explorer's real Shell_TrayWnd so Explorer stays 100% in sync!
            nint forwardResult = ForwardToExplorer(msg, wParam, lParam);

            // 2. Inspect standard tray notify packets (dwData == 1)
            if (cds.dwData == 1 && cds.lpData != 0 && cds.cbData > 0 && cds.cbData <= 4096)
            {
                byte[] copy = new byte[cds.cbData];
                Marshal.Copy(cds.lpData, copy, 0, cds.cbData);
                HandleTrayCopyData(copy);
                return forwardResult != 0 ? forwardResult : 1;
            }

            return forwardResult;
        }

        if (msg == Win32Interop.WM_CLOSE)
        {
            PostQuitMessage(0);
            return 0;
        }

        if (msg >= WM_USER)
            return ForwardToExplorer(msg, wParam, lParam);

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private nint ForwardToExplorer(uint msg, nint wParam, nint lParam)
    {
        nint target = _explorerTrayHwnd;
        if (target == 0 || !Win32Interop.IsWindow(target))
        {
            target = FindExplorerTrayWindow();
            _explorerTrayHwnd = target;
        }

        if (target == 0 || target == _proxyHwnd)
            return 0;

        SendMessageTimeout(target, msg, wParam, lParam, SMTO_ABORTIFHUNG, 350, out nint res);
        return res;
    }

    private void HandleTrayCopyData(byte[] payload)
    {
        if (!TrayIconPacketParser.TryParse(payload, out var pkt))
            return;

        nint ownerHwnd = unchecked((nint)(int)pkt.OwnerHwnd32);
        if (ownerHwnd == 0)
            return;

        // Skip Cove's own tray icon so we never host a duplicate of ourselves
        Win32Interop.GetWindowThreadProcessId(ownerHwnd, out uint pid);
        if (pid == _ownPid)
            return;

        var mapKey = (ownerHwnd, pkt.IconId);
        bool changed = false;

        if (pkt.Message == TrayNotifyMessage.Delete)
        {
            lock (_sync)
            {
                changed = _icons.Remove(mapKey);
            }
            if (changed)
                IconsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        // Capture icon bitmap outside lock if NIF_ICON is provided
        byte[]? newIconPng = null;
        if (pkt.Flags.HasFlag(TrayNotifyFlags.Icon) && pkt.IconHandle32 != 0)
            newIconPng = TryRenderIconToPng(unchecked((nint)(int)pkt.IconHandle32));

        string? exePath = pid != 0 ? ProcessMetadataCache.TryGetExecutablePath(pid) : null;
        string procName = !string.IsNullOrWhiteSpace(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : "App";

        lock (_sync)
        {
            _icons.TryGetValue(mapKey, out var existing);

            if (pkt.Message == TrayNotifyMessage.SetVersion)
            {
                if (existing is not null && existing.Version != pkt.Version)
                {
                    _icons[mapKey] = existing with { Version = pkt.Version };
                    changed = true;
                }
            }
            else if (pkt.Message is TrayNotifyMessage.Add or TrayNotifyMessage.Modify)
            {
                Guid guid = pkt.Flags.HasFlag(TrayNotifyFlags.Guid) && pkt.IconGuid != Guid.Empty
                    ? pkt.IconGuid
                    : existing?.IconGuid ?? Guid.Empty;

                uint cbMsg = pkt.Flags.HasFlag(TrayNotifyFlags.Message) && pkt.CallbackMessage != 0
                    ? pkt.CallbackMessage
                    : existing?.CallbackMessage ?? 0;

                string tip = pkt.Flags.HasFlag(TrayNotifyFlags.Tip) && !string.IsNullOrWhiteSpace(pkt.Tooltip)
                    ? pkt.Tooltip
                    : existing?.Tooltip ?? ProcessMetadataCache.GetFriendlyName(exePath, procName);

                bool isHidden = existing?.IsHidden ?? false;
                if (pkt.Flags.HasFlag(TrayNotifyFlags.State) && (pkt.StateMask & TrayIconPacketParser.NisHidden) != 0)
                    isHidden = (pkt.State & TrayIconPacketParser.NisHidden) != 0;

                byte[]? png = newIconPng ?? existing?.IconPngBytes;
                string stableKey = TrayIconPacketParser.BuildStableKey(procName, guid, pkt.IconId, ownerHwnd);

                var updated = new HostedTrayIcon(
                    stableKey,
                    ownerHwnd,
                    pkt.IconId,
                    guid,
                    cbMsg,
                    existing?.Version ?? 0,
                    tip,
                    procName,
                    exePath ?? existing?.ExecutablePath,
                    isHidden,
                    png);

                _icons[mapKey] = updated;
                changed = true;
            }
        }

        if (changed)
            IconsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static byte[]? TryRenderIconToPng(nint hIcon)
    {
        if (hIcon == 0) return null;
        try
        {
            using var icon = Icon.FromHandle(hIcon);
            using var bmp = icon.ToBitmap();
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private nint FindExplorerTrayWindow()
    {
        nint hwnd = 0;
        while (true)
        {
            hwnd = Win32Interop.FindWindowEx(0, hwnd, "Shell_TrayWnd", null);
            if (hwnd == 0) return 0;
            Win32Interop.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != _ownPid)
                return hwnd;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        nint hwnd = _proxyHwnd;
        if (hwnd != 0)
            PostMessage(hwnd, Win32Interop.WM_CLOSE, 0, 0);
        else if (_hostThreadId != 0)
            Win32Interop.PostThreadMessage(_hostThreadId, Win32Interop.WM_QUIT, 0, 0);

        _hostThread?.Join(500);
        lock (_sync)
            _icons.Clear();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public nint dwData;
        public int cbData;
        public nint lpData;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProc(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(
        nint hWnd, uint msg, nint wParam, nint lParam,
        uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);
}
