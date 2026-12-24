using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Win32.Native;

namespace Verre.Win32.Clipboard;

/// <summary>
/// Win32 AddClipboardFormatListener history service supporting text, code, URLs, file lists,
/// and bitmap images with SHA-256 deduplication, password-manager exclusion, and synthetic Ctrl+V paste-back.
/// </summary>
public sealed class ClipboardHistoryService : IClipboardHistoryService
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint CF_DIB = 8;

    private static readonly nint HWND_MESSAGE = new(-3);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;
    private readonly string _dataDir;
    private readonly string _indexFile;
    private readonly string _imageDir;
    private readonly object _sync = new();
    private readonly List<ClipboardEntry> _entries = new();

    private Thread? _listenerThread;
    private uint _listenerThreadId;
    private nint _listenerHwnd;
    private WndProcDelegate? _wndProc;
    private uint _fmtExcludeMonitor;
    private uint _fmtCanIncludeHistory;
    private volatile bool _isPaused;
    private volatile bool _suppressNextCapture;
    private nint _lastExternalForegroundHwnd;
    private bool _started;
    private bool _disposed;

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public event EventHandler? HistoryChanged;

    public ClipboardHistoryService(ISettingsStore settingsStore, IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _logger = logger;

        _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Verre", "clipboard");
        _imageDir = Path.Combine(_dataDir, "images");
        Directory.CreateDirectory(_imageDir);
        _indexFile = Path.Combine(_dataDir, "history.json");

        LoadIndex();
    }

    public void Start()
    {
        if (_started) return;
        _started = true;

        _fmtExcludeMonitor = Win32Interop.RegisterWindowMessage("ExcludeClipboardContentFromMonitorProcessing");
        _fmtCanIncludeHistory = Win32Interop.RegisterWindowMessage("CanIncludeInClipboardHistory");

        _listenerThread = new Thread(ListenerLoop)
        {
            Name = "Verre.ClipboardMonitor",
            IsBackground = true
        };
        _listenerThread.SetApartmentState(ApartmentState.STA);
        _listenerThread.Start();
    }

    public IReadOnlyList<ClipboardEntry> GetEntries()
    {
        lock (_sync)
            return _entries.OrderByDescending(e => e.IsPinned).ThenByDescending(e => e.CapturedAtUtc).ToList();
    }

    public void RememberForegroundBeforePopup()
    {
        nint fg = Win32Interop.GetForegroundWindow();
        if (fg != 0)
        {
            Win32Interop.GetWindowThreadProcessId(fg, out uint pid);
            if (pid != (uint)Environment.ProcessId)
                _lastExternalForegroundHwnd = fg;
        }
    }

    public void CopyText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        RunOnSta(() => SetClipboardUnicodeText(text));
    }

    public void PasteTextDirectly(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        nint targetHwnd = _lastExternalForegroundHwnd != 0 ? _lastExternalForegroundHwnd : Win32Interop.GetForegroundWindow();

        _ = Task.Run(async () =>
        {
            _suppressNextCapture = true;
            SetClipboardUnicodeText(text);
            await Task.Delay(55).ConfigureAwait(false);
            if (targetHwnd != 0 && Win32Interop.IsWindow(targetHwnd))
                Win32Interop.ForceSetForegroundWindow(targetHwnd);
            await Task.Delay(65).ConfigureAwait(false);
            Win32Interop.SendKeyChord(Win32Interop.VK_LCONTROL, (ushort)'V');
            await Task.Delay(150).ConfigureAwait(false);
            _suppressNextCapture = false;
        });
    }

    public void PasteEntry(ClipboardEntry entry, bool plainTextOnly = false)
    {
        nint targetHwnd = _lastExternalForegroundHwnd != 0 ? _lastExternalForegroundHwnd : Win32Interop.GetForegroundWindow();

        _ = Task.Run(async () =>
        {
            _suppressNextCapture = true;
            try
            {
                if (entry.Kind == ClipboardContentKind.Image && !plainTextOnly &&
                    !string.IsNullOrWhiteSpace(entry.ImagePath) && File.Exists(entry.ImagePath))
                {
                    SetClipboardImageFromFile(entry.ImagePath);
                }
                else if (entry.Kind == ClipboardContentKind.Files && !plainTextOnly &&
                         entry.FilePaths is { Count: > 0 })
                {
                    SetClipboardUnicodeText(string.Join(Environment.NewLine, entry.FilePaths));
                }
                else if (!string.IsNullOrEmpty(entry.FullText))
                {
                    SetClipboardUnicodeText(entry.FullText);
                }

                await Task.Delay(55).ConfigureAwait(false);
                if (targetHwnd != 0 && Win32Interop.IsWindow(targetHwnd))
                    Win32Interop.ForceSetForegroundWindow(targetHwnd);
                await Task.Delay(65).ConfigureAwait(false);
                Win32Interop.SendKeyChord(Win32Interop.VK_LCONTROL, (ushort)'V');
            }
            catch (Exception ex)
            {
                _logger.Warn(nameof(ClipboardHistoryService), $"PasteEntry failed: {ex.Message}");
            }
            finally
            {
                await Task.Delay(180).ConfigureAwait(false);
                _suppressNextCapture = false;
            }
        });
    }

    public void TogglePin(string entryId)
    {
        lock (_sync)
        {
            int idx = _entries.FindIndex(e => e.Id == entryId);
            if (idx < 0) return;
            _entries[idx] = _entries[idx] with { IsPinned = !_entries[idx].IsPinned };
            SaveIndexUnsafe();
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DeleteEntry(string entryId)
    {
        string? imgToDelete = null;
        lock (_sync)
        {
            int idx = _entries.FindIndex(e => e.Id == entryId);
            if (idx < 0) return;
            imgToDelete = _entries[idx].ImagePath;
            _entries.RemoveAt(idx);
            SaveIndexUnsafe();
        }
        TryDeleteFile(imgToDelete);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearUnpinned()
    {
        var imagesToDelete = new List<string>();
        lock (_sync)
        {
            foreach (var e in _entries.Where(x => !x.IsPinned && !string.IsNullOrEmpty(x.ImagePath)))
                imagesToDelete.Add(e.ImagePath!);
            _entries.RemoveAll(e => !e.IsPinned);
            SaveIndexUnsafe();
        }
        foreach (string img in imagesToDelete) TryDeleteFile(img);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ListenerLoop()
    {
        _listenerThreadId = Win32Interop.GetCurrentThreadId();
        _wndProc = ListenerWndProc;

        string className = $"VerreClipListener_{Environment.ProcessId}_{Guid.NewGuid():N}";
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = Win32Interop.GetModuleHandle(null),
            lpszClassName = className
        };

        RegisterClassEx(ref wc);
        _listenerHwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, wc.hInstance, 0);
        if (_listenerHwnd == 0) return;

        Win32Interop.AddClipboardFormatListener(_listenerHwnd);

        while (Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
        {
            Win32Interop.TranslateMessage(ref msg);
            Win32Interop.DispatchMessage(ref msg);
        }

        Win32Interop.RemoveClipboardFormatListener(_listenerHwnd);
        DestroyWindow(_listenerHwnd);
        _listenerHwnd = 0;
    }

    private nint ListenerWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == Win32Interop.WM_CLIPBOARDUPDATE)
        {
            if (!_isPaused && !_suppressNextCapture && _settingsStore.Current.Clipboard.Enabled)
            {
                try { CaptureCurrentClipboard(); }
                catch { }
            }
            return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void CaptureCurrentClipboard()
    {
        string? sourceApp = GetClipboardOwnerProcessName();
        if (!string.IsNullOrWhiteSpace(sourceApp) &&
            _settingsStore.Current.Clipboard.IgnoredProcesses.Any(p => string.Equals(p, sourceApp, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (!OpenClipboard(_listenerHwnd))
            return;

        try
        {
            // Honor Windows password-manager exclusion markers
            if (IsClipboardFormatAvailable(_fmtExcludeMonitor))
                return;

            if (IsClipboardFormatAvailable(_fmtCanIncludeHistory))
            {
                nint hFlag = GetClipboardData(_fmtCanIncludeHistory);
                if (hFlag != 0)
                {
                    nint p = GlobalLock(hFlag);
                    if (p != 0)
                    {
                        try
                        {
                            if (Marshal.ReadInt32(p) == 0)
                                return;
                        }
                        finally { GlobalUnlock(hFlag); }
                    }
                }
            }

            // 1. Text / Code / URL
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                string? text = ReadUnicodeTextUnlocked();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    string trimmed = text.Trim();
                    string hash = ComputeSha256(text);
                    var kind = ClassifyText(trimmed);
                    string preview = MakePreviewLine(trimmed);
                    AddOrPromoteEntry(new ClipboardEntry(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        Hash: hash,
                        Kind: kind,
                        PreviewText: preview,
                        FullText: text,
                        ImagePath: null,
                        FilePaths: null,
                        SourceApp: sourceApp,
                        CapturedAtUtc: DateTimeOffset.UtcNow,
                        IsPinned: false));
                    return;
                }
            }

            // 2. File drop list
            if (IsClipboardFormatAvailable(CF_HDROP))
            {
                var files = ReadFileDropListUnlocked();
                if (files.Count > 0)
                {
                    string joined = string.Join("\n", files);
                    string hash = ComputeSha256("files:" + joined);
                    string preview = files.Count == 1
                        ? Path.GetFileName(files[0])
                        : $"{Path.GetFileName(files[0])} (+{files.Count - 1} files)";
                    AddOrPromoteEntry(new ClipboardEntry(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        Hash: hash,
                        Kind: ClipboardContentKind.Files,
                        PreviewText: preview,
                        FullText: joined,
                        ImagePath: null,
                        FilePaths: files,
                        SourceApp: sourceApp,
                        CapturedAtUtc: DateTimeOffset.UtcNow,
                        IsPinned: false));
                    return;
                }
            }

            // 3. Image (CF_DIB)
            if (_settingsStore.Current.Clipboard.CaptureImages && IsClipboardFormatAvailable(CF_DIB))
            {
                byte[]? pngBytes = ReadDibAsPngUnlocked();
                if (pngBytes is { Length: > 0 })
                {
                    string hash = ComputeSha256Bytes(pngBytes);
                    string imgFile = Path.Combine(_imageDir, $"{hash[..16]}.png");
                    if (!File.Exists(imgFile))
                        File.WriteAllBytes(imgFile, pngBytes);

                    string dims = GetImageDimensionsLabel(pngBytes);
                    AddOrPromoteEntry(new ClipboardEntry(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        Hash: hash,
                        Kind: ClipboardContentKind.Image,
                        PreviewText: $"Image ({dims})",
                        FullText: null,
                        ImagePath: imgFile,
                        FilePaths: null,
                        SourceApp: sourceApp,
                        CapturedAtUtc: DateTimeOffset.UtcNow,
                        IsPinned: false));
                }
            }
        }
        finally
        {
            CloseClipboard();
        }
    }

    private void AddOrPromoteEntry(ClipboardEntry entry)
    {
        List<string> prunedImages = new();
        lock (_sync)
        {
            int existing = _entries.FindIndex(e => string.Equals(e.Hash, entry.Hash, StringComparison.Ordinal));
            if (existing >= 0)
            {
                var old = _entries[existing];
                _entries.RemoveAt(existing);
                _entries.Insert(0, entry with { Id = old.Id, IsPinned = old.IsPinned });
            }
            else
            {
                _entries.Insert(0, entry);
            }

            int max = Math.Clamp(_settingsStore.Current.Clipboard.MaxItems, 20, 1000);
            while (_entries.Count > max)
            {
                int removeIdx = _entries.FindLastIndex(e => !e.IsPinned);
                if (removeIdx < 0) break;
                if (!string.IsNullOrEmpty(_entries[removeIdx].ImagePath))
                    prunedImages.Add(_entries[removeIdx].ImagePath!);
                _entries.RemoveAt(removeIdx);
            }

            SaveIndexUnsafe();
        }

        foreach (string img in prunedImages) TryDeleteFile(img);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private static ClipboardContentKind ClassifyText(string text)
    {
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            return ClipboardContentKind.Url;

        if (text.Contains('\n') && (text.Contains('{') || text.Contains("=>") || text.Contains("def ") || text.Contains("public ") || text.Contains("const ")))
            return ClipboardContentKind.Code;

        return ClipboardContentKind.Text;
    }

    private static string MakePreviewLine(string text)
    {
        string single = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\t', ' ').Trim();
        return single.Length > 140 ? single[..140] + "…" : single;
    }

    private static string? GetClipboardOwnerProcessName()
    {
        try
        {
            nint owner = GetClipboardOwner();
            if (owner == 0) owner = Win32Interop.GetForegroundWindow();
            if (owner == 0) return null;
            Win32Interop.GetWindowThreadProcessId(owner, out uint pid);
            if (pid == 0) return null;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch { return null; }
    }

    private static string? ReadUnicodeTextUnlocked()
    {
        nint hData = GetClipboardData(CF_UNICODETEXT);
        if (hData == 0) return null;
        nint ptr = GlobalLock(hData);
        if (ptr == 0) return null;
        try { return Marshal.PtrToStringUni(ptr); }
        finally { GlobalUnlock(hData); }
    }

    private static List<string> ReadFileDropListUnlocked()
    {
        var files = new List<string>();
        nint hDrop = GetClipboardData(CF_HDROP);
        if (hDrop == 0) return files;

        uint count = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
        for (uint i = 0; i < Math.Min(count, 32); i++)
        {
            uint len = DragQueryFile(hDrop, i, null, 0);
            if (len == 0) continue;
            var sb = new StringBuilder((int)len + 2);
            DragQueryFile(hDrop, i, sb, (uint)sb.Capacity);
            files.Add(sb.ToString());
        }
        return files;
    }

    private static byte[]? ReadDibAsPngUnlocked()
    {
        nint hDib = GetClipboardData(CF_DIB);
        if (hDib == 0) return null;
        nuint size = GlobalSize(hDib);
        if (size < 40 || size > 48 * 1024 * 1024) return null;

        nint ptr = GlobalLock(hDib);
        if (ptr == 0) return null;
        try
        {
            byte[] dibBytes = new byte[(int)size];
            Marshal.Copy(ptr, dibBytes, 0, dibBytes.Length);

            int headerSize = BitConverter.ToInt32(dibBytes, 0);
            int bitCount = BitConverter.ToInt16(dibBytes, 14);
            int compression = BitConverter.ToInt32(dibBytes, 16);
            int colorsUsed = BitConverter.ToInt32(dibBytes, 32);
            int colorTableSize = colorsUsed > 0 ? colorsUsed * 4 : (bitCount <= 8 ? (1 << bitCount) * 4 : 0);
            if (compression == 3 && headerSize == 40) colorTableSize += 12; // BI_BITFIELDS masks

            int fileHeaderSize = 14;
            int pixelOffset = fileHeaderSize + headerSize + colorTableSize;

            using var bmpStream = new MemoryStream(fileHeaderSize + dibBytes.Length);
            using (var bw = new BinaryWriter(bmpStream, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write((byte)'B');
                bw.Write((byte)'M');
                bw.Write(fileHeaderSize + dibBytes.Length);
                bw.Write(0);
                bw.Write(pixelOffset);
                bw.Write(dibBytes);
            }
            bmpStream.Position = 0;
            using var bmp = new Bitmap(bmpStream);
            using var pngMs = new MemoryStream();
            bmp.Save(pngMs, ImageFormat.Png);
            return pngMs.ToArray();
        }
        catch { return null; }
        finally { GlobalUnlock(hDib); }
    }

    private static string GetImageDimensionsLabel(byte[] pngBytes)
    {
        try
        {
            using var ms = new MemoryStream(pngBytes);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            return $"{img.Width}×{img.Height}";
        }
        catch { return "PNG"; }
    }

    private static void SetClipboardUnicodeText(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0))
            {
                try
                {
                    EmptyClipboard();
                    byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                    nint hGlobal = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (nuint)bytes.Length);
                    if (hGlobal != 0)
                    {
                        nint ptr = GlobalLock(hGlobal);
                        if (ptr != 0)
                        {
                            Marshal.Copy(bytes, 0, ptr, bytes.Length);
                            GlobalUnlock(hGlobal);
                            SetClipboardData(CF_UNICODETEXT, hGlobal);
                        }
                    }
                    return;
                }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(20);
        }
    }

    private static void SetClipboardImageFromFile(string pngPath)
    {
        RunOnSta(() =>
        {
            using var bmp = new Bitmap(pngPath);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Bmp);
            byte[] bmpBytes = ms.ToArray();
            if (bmpBytes.Length <= 14) return;
            int dibLen = bmpBytes.Length - 14;

            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (OpenClipboard(0))
                {
                    try
                    {
                        EmptyClipboard();
                        nint hGlobal = GlobalAlloc(0x0002, (nuint)dibLen);
                        if (hGlobal != 0)
                        {
                            nint ptr = GlobalLock(hGlobal);
                            if (ptr != 0)
                            {
                                Marshal.Copy(bmpBytes, 14, ptr, dibLen);
                                GlobalUnlock(hGlobal);
                                SetClipboardData(CF_DIB, hGlobal);
                            }
                        }
                        return;
                    }
                    finally { CloseClipboard(); }
                }
                Thread.Sleep(20);
            }
        });
    }

    private static void RunOnSta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }
        var t = new Thread(() => action()) { IsBackground = true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(500);
    }

    private void LoadIndex()
    {
        try
        {
            if (!File.Exists(_indexFile)) return;
            var list = JsonSerializer.Deserialize<List<ClipboardEntry>>(File.ReadAllText(_indexFile), JsonOpts);
            if (list is not null)
            {
                lock (_sync)
                {
                    _entries.Clear();
                    _entries.AddRange(list.Where(e => e.Kind != ClipboardContentKind.Image || (!string.IsNullOrEmpty(e.ImagePath) && File.Exists(e.ImagePath))));
                }
            }
        }
        catch { }
    }

    private void SaveIndexUnsafe()
    {
        try { File.WriteAllText(_indexFile, JsonSerializer.Serialize(_entries, JsonOpts)); }
        catch { }
    }

    private static string ComputeSha256(string text) => ComputeSha256Bytes(Encoding.UTF8.GetBytes(text));
    private static string ComputeSha256Bytes(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static void TryDeleteFile(string? path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_listenerThreadId != 0)
        {
            Win32Interop.PostThreadMessage(_listenerThreadId, Win32Interop.WM_QUIT, 0, 0);
            _listenerThread?.Join(300);
        }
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hWnd, uint uMsg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint uFormat);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint uFormat, nint hMem);
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint hMem);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(nint hDrop, uint iFile, StringBuilder? lpszFile, uint cch);
}
