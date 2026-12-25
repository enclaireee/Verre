using System.Runtime.InteropServices;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Shell;

/// <summary>
/// Manages Win32 SHAppBarMessage registration so maximized Windows applications
/// automatically snap beneath the Cove top bar without overlapping.
/// </summary>
public sealed class AppBarManager : IDisposable
{
    private readonly IShellLogger _logger;
    private nint _hwnd;
    private uint _callbackId;
    private bool _isRegistered;

    public bool IsRegistered => _isRegistered;
    public uint CallbackMessageId => _callbackId;

    public AppBarManager(IShellLogger logger)
    {
        _logger = logger;
    }

    public Win32Interop.RECT RegisterTopBar(nint hwnd, int screenLeftPx, int screenTopPx, int screenWidthPx, int heightPx)
    {
        _hwnd = hwnd;

        if (!_isRegistered)
        {
            if (_callbackId == 0)
                _callbackId = Win32Interop.RegisterWindowMessage("Cove.Shell.AppBarCallback");
            var data = new Win32Interop.APPBARDATA
            {
                cbSize = Marshal.SizeOf<Win32Interop.APPBARDATA>(),
                hWnd = hwnd,
                uCallbackMessage = _callbackId
            };
            Win32Interop.SHAppBarMessage(Win32Interop.ABM_NEW, ref data);
            _isRegistered = true;
            _logger.Info(nameof(AppBarManager), "Registered top AppBar.");
        }

        return UpdateTopPosition(screenLeftPx, screenTopPx, screenWidthPx, heightPx);
    }

    public Win32Interop.RECT UpdateTopPosition(int screenLeftPx, int screenTopPx, int screenWidthPx, int heightPx)
    {
        var rect = new Win32Interop.RECT
        {
            Left = screenLeftPx,
            Top = screenTopPx,
            Right = screenLeftPx + screenWidthPx,
            Bottom = screenTopPx + heightPx
        };

        if (!_isRegistered || _hwnd == 0)
            return rect;

        var data = new Win32Interop.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Win32Interop.APPBARDATA>(),
            hWnd = _hwnd,
            uEdge = Win32Interop.ABE_TOP,
            rc = rect
        };

        Win32Interop.SHAppBarMessage(Win32Interop.ABM_QUERYPOS, ref data);
        data.rc.Bottom = data.rc.Top + heightPx;
        Win32Interop.SHAppBarMessage(Win32Interop.ABM_SETPOS, ref data);
        return data.rc;
    }

    public void Unregister()
    {
        if (!_isRegistered || _hwnd == 0)
            return;

        try
        {
            var data = new Win32Interop.APPBARDATA
            {
                cbSize = Marshal.SizeOf<Win32Interop.APPBARDATA>(),
                hWnd = _hwnd
            };
            Win32Interop.SHAppBarMessage(Win32Interop.ABM_REMOVE, ref data);
            _logger.Info(nameof(AppBarManager), "Unregistered top AppBar.");
        }
        finally
        {
            _isRegistered = false;
        }
    }

    /// <summary>
    /// Clears local registration state after explorer.exe restarts so the next RegisterTopBar
    /// re-registers cleanly with the new Explorer shell.
    /// </summary>
    public void ResetAfterExplorerRestart()
    {
        _isRegistered = false;
    }

    public void Dispose() => Unregister();
}
