using System.Runtime.InteropServices;
using System.Text;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Search;

/// <summary>
/// Zero-DLL native Win32 WM_COPYDATA IPC client talking directly to Voidtools Everything
/// via EVERYTHING_IPC_COPYDATAQUERYW for &lt;5ms full-drive file search.
/// Uses SendMessageTimeout + per-query sequence tags on a dedicated message-only HWND thread
/// so IPC queries can never deadlock or leak stale replies across rapid keystrokes.
/// </summary>
public sealed class EverythingIpcService : IEverythingSearchService
{
    private const uint EVERYTHING_IPC_COPYDATAQUERYW = 2;
    private const uint EVERYTHING_IPC_FOLDER = 0x00000001;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint ReplyTagMask = 0x56450000; // 'VE' + 16-bit sequence
    private const uint WM_DESTROY = 0x0002;

    private static readonly nint HWND_MESSAGE = new(-3);

    private readonly IShellLogger _logger;
    private readonly SemaphoreSlim _queryGate = new(1, 1);
    private readonly TaskCompletionSource<nint> _windowReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycleSync = new();
    private readonly object _pendingSync = new();

    private Thread? _msgThread;
    private uint _msgThreadId;
    private nint _listenerHwnd;
    private WndProcDelegate? _wndProc;
    private PendingReply? _pending;
    private int _querySeq;
    private bool _threadStarted;
    private volatile bool _disposed;

    public bool IsAvailable => FindEverythingWindow() != 0;

    public EverythingIpcService(IShellLogger logger)
    {
        _logger = logger;
    }

    private static nint FindEverythingWindow()
    {
        nint hwnd = Win32Interop.FindWindow("EVERYTHING_TASKBAR_NOTIFICATION", null);
        if (hwnd != 0) return hwnd;
        hwnd = Win32Interop.FindWindow("EVERYTHING_IPC_WNDCLASS", null);
        if (hwnd != 0) return hwnd;
        return Win32Interop.FindWindow("EVERYTHING_TASKBAR_NOTIFICATION_(1.5a)", null);
    }

    public async Task<IReadOnlyList<EverythingFileHit>> SearchAsync(string query, int maxResults, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || _disposed || ct.IsCancellationRequested)
            return Array.Empty<EverythingFileHit>();

        nint everythingHwnd = FindEverythingWindow();
        if (everythingHwnd == 0)
            return Array.Empty<EverythingFileHit>();

        EnsureMessageLoopStarted();

        nint replyHwnd;
        try
        {
            replyHwnd = await _windowReadyTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false);
            if (replyHwnd == 0 || _disposed)
                return Array.Empty<EverythingFileHit>();
        }
        catch (TimeoutException) { return Array.Empty<EverythingFileHit>(); }
        catch (OperationCanceledException) { return Array.Empty<EverythingFileHit>(); }
        catch (ObjectDisposedException) { return Array.Empty<EverythingFileHit>(); }

        bool acquired = false;
        try
        {
            // Never wait indefinitely if a prior query is draining
            acquired = await _queryGate.WaitAsync(160, ct).ConfigureAwait(false);
            if (!acquired || _disposed || ct.IsCancellationRequested)
                return Array.Empty<EverythingFileHit>();

            uint seqTag = ReplyTagMask | (uint)(Interlocked.Increment(ref _querySeq) & 0xFFFF);
            var tcs = new TaskCompletionSource<IReadOnlyList<EverythingFileHit>>(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_pendingSync)
                _pending = new PendingReply(seqTag, tcs);

            bool sent = SendQueryW(everythingHwnd, replyHwnd, seqTag, query.Trim(), (uint)Math.Clamp(maxResults, 1, 50));
            if (!sent)
                return Array.Empty<EverythingFileHit>();

            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(260), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return Array.Empty<EverythingFileHit>();
        }
        catch (OperationCanceledException)
        {
            return Array.Empty<EverythingFileHit>();
        }
        catch (ObjectDisposedException)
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
            if (acquired)
            {
                lock (_pendingSync)
                    _pending = null;
                try { _queryGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static bool SendQueryW(nint everythingHwnd, nint replyHwnd, uint replyTag, string searchString, uint maxResults)
    {
        // EVERYTHING_IPC_QUERYW: 5 DWORDs (20 bytes) + null-terminated UTF-16 string
        byte[] strBytes = Encoding.Unicode.GetBytes(searchString + "\0");
        int totalSize = 20 + strBytes.Length;
        nint buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            Marshal.WriteInt32(buffer, 0, unchecked((int)(uint)replyHwnd));     // reply_hwnd
            Marshal.WriteInt32(buffer, 4, unchecked((int)replyTag));            // reply_copydata_message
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

            // Bounded timeout guarantees Everything can never hang Cove's search pipeline
            nint ok = SendMessageTimeout(
                everythingHwnd,
                Win32Interop.WM_COPYDATA,
                replyHwnd,
                ref cds,
                SMTO_ABORTIFHUNG,
                220,
                out nint result);

            return ok != 0 && result != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void EnsureMessageLoopStarted()
    {
        if (_threadStarted || _disposed) return;

        lock (_lifecycleSync)
        {
            if (_threadStarted || _disposed) return;
            _threadStarted = true;
            _msgThread = new Thread(MessageLoopMain)
            {
                Name = "Cove.EverythingIpc",
                IsBackground = true
            };
            _msgThread.Start();
        }
    }

    private void MessageLoopMain()
    {
        _msgThreadId = Win32Interop.GetCurrentThreadId();
        _wndProc = ListenerWndProc;

        nint hInstance = Win32Interop.GetModuleHandle(null);
        string className = $"CoveEverythingIpc_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = className
        };

        ushort atom = RegisterClassEx(ref wc);
        try
        {
            _listenerHwnd = atom != 0
                ? CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, hInstance, 0)
                : 0;
            _windowReadyTcs.TrySetResult(_listenerHwnd);

            if (_listenerHwnd == 0)
                return;

            while (Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
            {
                Win32Interop.TranslateMessage(ref msg);
                Win32Interop.DispatchMessage(ref msg);
            }
        }
        finally
        {
            _windowReadyTcs.TrySetResult(0);
            if (_listenerHwnd != 0)
            {
                DestroyWindow(_listenerHwnd);
                _listenerHwnd = 0;
            }
            if (atom != 0)
                UnregisterClass(className, hInstance);
        }
    }

    private nint ListenerWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == Win32Interop.WM_CLOSE)
        {
            DestroyWindow(hwnd);
            return 0;
        }

        if (msg == WM_DESTROY)
        {
            _listenerHwnd = 0;
            PostQuitMessage(0);
            return 0;
        }

        if (msg == Win32Interop.WM_COPYDATA && lParam != 0)
        {
            try
            {
                var cds = Marshal.PtrToStructure<Win32Interop.COPYDATASTRUCT>(lParam);
                uint tag = unchecked((uint)cds.dwData);

                PendingReply? active;
                lock (_pendingSync)
                    active = _pending;

                if (active is not null && active.Tag == tag && cds.lpData != 0 && cds.cbData >= 28)
                {
                    var parsed = ParseListW(cds.lpData, cds.cbData);
                    active.Tcs.TrySetResult(parsed);
                    return 1;
                }

                // Acknowledge stale replies cleanly so Everything never stalls
                if ((tag & 0xFFFF0000) == ReplyTagMask)
                    return 1;
            }
            catch
            {
                lock (_pendingSync)
                    _pending?.Tcs.TrySetResult(Array.Empty<EverythingFileHit>());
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

        _windowReadyTcs.TrySetResult(0);
        lock (_pendingSync)
        {
            _pending?.Tcs.TrySetCanceled();
            _pending = null;
        }

        nint hwnd = _listenerHwnd;
        uint tid = _msgThreadId;
        if (hwnd != 0)
            Win32Interop.PostMessage(hwnd, Win32Interop.WM_CLOSE, 0, 0);
        else if (tid != 0)
            Win32Interop.PostThreadMessage(tid, Win32Interop.WM_QUIT, 0, 0);

        _msgThread?.Join(300);
        _queryGate.Dispose();
    }

    private sealed record PendingReply(uint Tag, TaskCompletionSource<IReadOnlyList<EverythingFileHit>> Tcs);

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
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProc(nint hWnd, uint uMsg, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SendMessageTimeout(
        nint hWnd,
        uint Msg,
        nint wParam,
        ref Win32Interop.COPYDATASTRUCT lParam,
        uint fuFlags,
        uint uTimeout,
        out nint lpdwResult);
}
