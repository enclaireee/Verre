using System.Drawing;
using System.Runtime.InteropServices;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Pure Win32 Shell_NotifyIconW + TrackPopupMenuEx tray icon replacing System.Windows.Forms.NotifyIcon
/// so Cove.App can drop the entire Windows Forms runtime dependency and trim memory footprint.
/// </summary>
public sealed class Win32TrayIconService : ITrayIconService
{
    private const uint WM_NULL = 0x0000;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_TRAYICON = 0x8000 + 42;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;

    private readonly IShellLogger _logger;
    private readonly object _lifecycleSync = new();
    private Thread? _trayThread;
    private uint _trayThreadId;
    private uint _taskbarCreatedMsg;
    private nint _hwnd;
    private nint _hIcon;
    private string? _windowClassName;
    private nint _hInstance;
    private WndProcDelegate? _wndProc;
    private Action? _onDoubleClick;
    private Func<IReadOnlyList<TrayMenuEntry>>? _buildMenu;
    private string _tooltip = "Cove Shell";
    private bool _initialized;
    private volatile bool _disposed;

    public Win32TrayIconService(IShellLogger logger)
    {
        _logger = logger;
    }

    public void Initialize(string tooltip, Action onDoubleClick, Func<IReadOnlyList<TrayMenuEntry>> buildMenu)
    {
        lock (_lifecycleSync)
        {
            if (_initialized || _disposed) return;
            _initialized = true;

            _tooltip = tooltip;
            _onDoubleClick = onDoubleClick;
            _buildMenu = buildMenu;

            _trayThread = new Thread(TrayThreadMain)
            {
                Name = "Cove.NativeTray",
                IsBackground = true
            };
            _trayThread.Start();
        }
    }

    private void TrayThreadMain()
    {
        Volatile.Write(ref _trayThreadId, Win32Interop.GetCurrentThreadId());
        _wndProc = TrayWndProc;
        _taskbarCreatedMsg = Win32Interop.RegisterWindowMessage("TaskbarCreated");

        _windowClassName = $"CoveTrayWnd_{Environment.ProcessId}_{Guid.NewGuid():N}";
        _hInstance = Win32Interop.GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _hInstance,
            lpszClassName = _windowClassName
        };

        ushort atom = RegisterClassEx(ref wc);
        try
        {
            if (atom == 0)
            {
                _logger.Warn(nameof(Win32TrayIconService), "Failed registering native tray window class.");
                return;
            }

            _hwnd = CreateWindowEx(0, _windowClassName, "CoveTray", 0, 0, 0, 0, 0, 0, 0, _hInstance, 0);
            if (_hwnd == 0)
            {
                _logger.Warn(nameof(Win32TrayIconService), "Failed creating native tray host window.");
                return;
            }

            _hIcon = CreateMinimalPrismHIcon();
            AddTrayIcon(_hwnd, _hIcon, _tooltip);

            while (!_disposed && Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
            {
                Win32Interop.TranslateMessage(ref msg);
                Win32Interop.DispatchMessage(ref msg);
            }
        }
        finally
        {
            nint hwnd = _hwnd;
            if (hwnd != 0)
            {
                RemoveTrayIcon(hwnd);
                DestroyWindow(hwnd);
                _hwnd = 0;
            }
            if (_hIcon != 0)
            {
                DestroyIcon(_hIcon);
                _hIcon = 0;
            }
            if (atom != 0 && !string.IsNullOrEmpty(_windowClassName))
                UnregisterClass(_windowClassName, _hInstance);
        }
    }

    private nint TrayWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == Win32Interop.WM_CLOSE)
        {
            RemoveTrayIcon(hwnd);
            DestroyWindow(hwnd);
            return 0;
        }

        if (msg == WM_DESTROY)
        {
            _hwnd = 0;
            PostQuitMessage(0);
            return 0;
        }

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            // Explorer restarted — re-register tray icon so Cove stays accessible
            if (_hIcon != 0)
            {
                AddTrayIcon(hwnd, _hIcon, _tooltip);
                _logger.Info(nameof(Win32TrayIconService), "Re-added native tray icon after Explorer restart.");
            }
            return 0;
        }

        if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { _onDoubleClick?.Invoke(); }
                    catch (Exception ex) { _logger.Error(nameof(Win32TrayIconService), "Tray double-click handler failed", ex); }
                });
            }
            else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowNativeContextMenu(hwnd);
            }
            return 0;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowNativeContextMenu(nint hwnd)
    {
        var items = _buildMenu?.Invoke();
        if (items is null || items.Count == 0) return;

        nint hMenu = CreatePopupMenu();
        if (hMenu == 0) return;

        try
        {
            var actions = new Dictionary<uint, Action>();
            uint id = 1001;

            foreach (var entry in items)
            {
                if (entry.IsSeparator)
                {
                    AppendMenu(hMenu, MF_SEPARATOR, 0, null);
                }
                else
                {
                    AppendMenu(hMenu, MF_STRING, id, entry.Label);
                    if (entry.OnClick is not null)
                        actions[id] = entry.OnClick;
                    id++;
                }
            }

            Win32Interop.GetCursorPos(out var pt);
            Win32Interop.SetForegroundWindow(hwnd);
            uint cmd = TrackPopupMenuEx(hMenu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.X, pt.Y, hwnd, 0);
            // Required by Win32 TrackPopupMenuEx docs so subsequent menu dismissals work cleanly
            PostMessage(hwnd, WM_NULL, 0, 0);
            if (cmd != 0 && actions.TryGetValue(cmd, out var act))
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { act(); }
                    catch (Exception ex) { _logger.Error(nameof(Win32TrayIconService), "Tray menu action failed", ex); }
                });
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static nint CreateMinimalPrismHIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var pen = new Pen(Color.FromArgb(245, 247, 250), 2.8f);
        PointF[] diamond = [new(16, 3), new(29, 16), new(16, 29), new(3, 16)];
        g.DrawPolygon(pen, diamond);
        return bmp.GetHicon();
    }

    private static void AddTrayIcon(nint hwnd, nint hIcon, string tip)
    {
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = hIcon,
            szTip = tip.Length > 120 ? tip[..120] : tip
        };
        Shell_NotifyIcon(NIM_ADD, ref nid);
    }

    private static void RemoveTrayIcon(nint hwnd)
    {
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1
        };
        Shell_NotifyIcon(NIM_DELETE, ref nid);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Dismiss any active modal TrackPopupMenuEx loop before signaling WM_CLOSE
        EndMenu();

        nint hwnd = _hwnd;
        uint tid = Volatile.Read(ref _trayThreadId);
        if (hwnd != 0)
            Win32Interop.PostMessage(hwnd, Win32Interop.WM_CLOSE, 0, 0);
        else if (tid != 0)
            Win32Interop.PostThreadMessage(tid, Win32Interop.WM_QUIT, 0, 0);

        _trayThread?.Join(400);
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nint wParam, nint lParam);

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern bool EndMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint hMenu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint hmenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);
}
