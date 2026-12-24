using System.Runtime.InteropServices;
using System.Text;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Search;

/// <summary>
/// Zero-DLL native Win32 WM_COPYDATA IPC client talking directly to Voidtools Everything
/// (EVERYTHING_IPC_WNDCLASS) via EVERYTHING_IPC_COPYDATAQUERYW for &lt;2ms full-drive file search.
/// Uses a dedicated message-only HWND thread so queries never block the WPF UI thread.
/// </summary>
public sealed class EverythingIpcService : IEverythingSearchService
{
    private const uint EVERYTHING_IPC_COPYDATAQUERYW = 2;
    private const uint EVERYTHING_IPC_FOLDER = 0x00000001;
    private const uint ReplyCopyDataTag = 0x56455252; // 'VERR'

    private static readonly nint HWND_MESSAGE = new(-3);

    private readonly IShellLogger _logger;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private readonly ManualResetEventSlim _windowReady = new(false);

    private Thread? _msgThread;
    private uint _msgThreadId;
    private nint _listenerHwnd;
    private WndProcDelegate? _wndProc;
    private TaskCompletionSource<IReadOnlyList<EverythingFileHit>>? _pendingTcs;
    private bool _disposed;

    public bool IsAvailable => FindEverythingWindow() != 0;

    public EverythingIpcService(IShellLogger logger)
    {
        _logger = logger;
        StartMessageLoop();
    }

    private static nint FindEverythingWindow()
    {
        nint hwnd = Win32Interop.FindWindow("EVERYTHING_TASKBAR_NOTIFICATION", null);
        if (hwnd != 0) return hwnd;
        return Win32Interop.FindWindow("EVERYTHING_IPC_WNDCLASS", null);
    }

    public async Task<IReadOnlyList<EverythingFileHit>> SearchAsync(string query, int maxResults, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || _disposed)
            return Array.Empty<EverythingFileHit>();

        nint everythingHwnd = FindEverythingWindow();
        if (everythingHwnd == 0)
            return Array.Empty<EverythingFileHit>();

        if (!_windowReady.Wait(500, ct) || _listenerHwnd == 0)
            return Array.Empty<EverythingFileHit>();

        await _queryGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<IReadOnlyList<EverythingFileHit>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTcs = tcs;

            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

            bool sent = SendQueryW(everythingHwnd, _listenerHwnd, query.Trim(), (uint)Math.Clamp(maxResults, 1, 50));
            if (!sent)
                return Array.Empty<EverythingFileHit>();

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(350, ct)).ConfigureAwait(false);
            return completed == tcs.Task ? await tcs.Task.ConfigureAwait(false) : Array.Empty<EverythingFileHit>();
        }
        catch (OperationCanceledException)
        {
            return Array.Empty<EverythingFileHit>();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(EverythingIpcService), $"Everything IPC query error: {ex.Message}");
            return Array.Empty<EverythingFileHit>();
        }
        finally
        {
            _pendingTcs = null;
            _queryGate.Release();
        }
    }

    private static bool SendQueryW(nint everythingHwnd, nint replyHwnd, string searchString, uint maxResults)
    {
        // EVERYTHING_IPC_QUERYW: 5 DWORDs (20 bytes) + null-terminated UTF-16 string
        byte[] strBytes = Encoding.Unicode.GetBytes(searchString + "\0");
        int totalSize = 20 + strBytes.Length;
        nint buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            Marshal.WriteInt32(buffer, 0, unchecked((int)(uint)replyHwnd));     // reply_hwnd
            Marshal.WriteInt32(buffer, 4, unchecked((int)ReplyCopyDataTag));    // reply_copydata_message
            Marshal.WriteInt32(buffer, 8, 0);                                   // search_flags
            Marshal.WriteInt32(buffer, 12, 0);                                  // offset
            Marshal.WriteInt32(buffer, 16, unchecked((int)maxResults));         // max_results
            Marshal.Copy(strBytes, 0, nint.Add(buffer, 20), strBytes.Length);

            var cds = new Win32Interop.COPYDATASTRUCT
            {
                dwData = (nint)EVERYTHING_IPC_COPYDATAQUERYW,
                cbData = totalSize,
                lpData = buffer
            };

            nint res = Win32Interop.SendMessage(everythingHwnd, Win32Interop.WM_COPYDATA, replyHwnd, ref cds);
            return res != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void StartMessageLoop()
    {
        _msgThread = new Thread(MessageLoopMain)
        {
            Name = "Verre.EverythingIpc",
            IsBackground = true
        };
        _msgThread.Start();
    }

    private void MessageLoopMain()
    {
        _msgThreadId = Win32Interop.GetCurrentThreadId();
        _wndProc = ListenerWndProc;

        string className = $"VerreEverythingIpc_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Win32Interop.GetModuleHandle(null),
            lpszClassName = className
        };

        RegisterClassEx(ref wc);
        _listenerHwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, wc.hInstance, 0);
        _windowReady.Set();

        if (_listenerHwnd == 0)
            return;

        while (Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
        {
            Win32Interop.TranslateMessage(ref msg);
            Win32Interop.DispatchMessage(ref msg);
        }

        DestroyWindow(_listenerHwnd);
        _listenerHwnd = 0;
    }

    private nint ListenerWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == Win32Interop.WM_COPYDATA && lParam != 0)
        {
            try
            {
                var cds = Marshal.PtrToStructure<Win32Interop.COPYDATASTRUCT>(lParam);
                if ((uint)cds.dwData == ReplyCopyDataTag && cds.lpData != 0 && cds.cbData >= 28)
                {
                    var parsed = ParseListW(cds.lpData, cds.cbData);
                    _pendingTcs?.TrySetResult(parsed);
                    return 1;
                }
            }
            catch
            {
                _pendingTcs?.TrySetResult(Array.Empty<EverythingFileHit>());
            }
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static IReadOnlyList<EverythingFileHit> ParseListW(nint listPtr, int cbData)
    {
        // EVERYTHING_IPC_LISTW header (7 DWORDs = 28 bytes):
        // 0: totfolders, 4: totfiles, 8: totitems, 12: numfolders, 16: numfiles, 20: numitems, 24: offset
        uint numItems = (uint)Marshal.ReadInt32(listPtr, 20);
        int count = (int)Math.Min(numItems, 64);
        var results = new List<EverythingFileHit>(count);

        for (int i = 0; i < count; i++)
        {
            int itemOffset = 28 + (i * 12);
            if (itemOffset + 12 > cbData) break;

            uint flags = (uint)Marshal.ReadInt32(listPtr, itemOffset);
            int filenameOffset = Marshal.ReadInt32(listPtr, itemOffset + 4);
            int pathOffset = Marshal.ReadInt32(listPtr, itemOffset + 8);

            if (filenameOffset <= 0 || filenameOffset >= cbData || pathOffset < 0 || pathOffset >= cbData)
                continue;

            string fileName = Marshal.PtrToStringUni(nint.Add(listPtr, filenameOffset)) ?? string.Empty;
            string dirPath = pathOffset > 0 ? Marshal.PtrToStringUni(nint.Add(listPtr, pathOffset)) ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(fileName))
                continue;

            string fullPath = string.IsNullOrEmpty(dirPath) ? fileName : Path.Combine(dirPath, fileName);
            bool isFolder = (flags & EVERYTHING_IPC_FOLDER) != 0;

            results.Add(new EverythingFileHit(fullPath, fileName, dirPath, isFolder, 0, null));
        }

        return results;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_msgThreadId != 0)
        {
            Win32Interop.PostThreadMessage(_msgThreadId, Win32Interop.WM_QUIT, 0, 0);
            _msgThread?.Join(300);
        }
        _queryGate.Dispose();
        _windowReady.Dispose();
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
}
