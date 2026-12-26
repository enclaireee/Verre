using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Notifications;
using Cove.Win32.Native;

namespace Cove.Win32.Clipboard;

/// <summary>
/// Win32 AddClipboardFormatListener history service supporting text, code, URLs, file lists,
/// and bitmap images with SHA-256 deduplication, password-manager exclusion, and synthetic Ctrl+V paste-back.
/// Releases the OS clipboard lock immediately after copying raw bytes and offloads encoding,
/// hashing, and atomic index persistence off the clipboard lock and listener thread.
/// </summary>
public sealed class ClipboardHistoryService : IClipboardHistoryService
{
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint CF_DIB = 8;
    private const int MaxStoredTextChars = 512 * 1024; // 512 KB cap prevents multi-MB clipboard bloat
    private const int SaveDebounceMs = 400;

    private static readonly nint HWND_MESSAGE = new(-3);
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly ISettingsStore _settingsStore;
    private readonly IScreenshotLandingBus _screenshotBus;
    private readonly IShellLogger _logger;
    private readonly string _dataDir;
    private readonly string _indexFile;
    private readonly string _imageDir;
    private readonly object _sync = new();
    private readonly object _saveIoLock = new();
    private readonly List<ClipboardEntry> _entries = new();
    private readonly Timer _saveTimer;

    private Thread? _listenerThread;
    private uint _listenerThreadId;
    private nint _listenerHwnd;
    private WndProcDelegate? _wndProc;
    private uint _fmtExcludeMonitor;
    private uint _fmtCanIncludeHistory;
    private volatile bool _isPaused;
    private volatile bool _suppressNextCapture;
    private volatile bool _savePending;
    private nint _lastExternalForegroundHwnd;
    private bool _started;
    private volatile bool _disposed;

    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    public event EventHandler? HistoryChanged;

    public ClipboardHistoryService(ISettingsStore settingsStore, IScreenshotLandingBus screenshotBus, IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _screenshotBus = screenshotBus;
        _logger = logger;

        _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cove", "clipboard");
        _imageDir = Path.Combine(_dataDir, "images");
        Directory.CreateDirectory(_imageDir);
        _indexFile = Path.Combine(_dataDir, "history.json");

        _saveTimer = new Timer(_ => FlushIndexSave(), null, Timeout.Infinite, Timeout.Infinite);
        LoadIndex();
    }

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        _fmtExcludeMonitor = Win32Interop.RegisterWindowMessage("ExcludeClipboardContentFromMonitorProcessing");
        _fmtCanIncludeHistory = Win32Interop.RegisterWindowMessage("CanIncludeInClipboardHistory");

        _listenerThread = new Thread(ListenerLoop)
        {
            Name = "Cove.ClipboardMonitor",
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
        // Win32 OpenClipboard/SetClipboardData is pure user32 (no COM STA thread required)
        SetClipboardUnicodeText(text);
    }

    public void CopyImageFile(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return;

        _ = Task.Run(async () =>
        {
            _suppressNextCapture = true;
            try
            {
                SetClipboardImageFromFile(imagePath);
            }
            catch (Exception ex)
            {
                _logger.Warn(nameof(ClipboardHistoryService), $"CopyImageFile failed: {ex.Message}");
            }
            finally
            {
                try { await Task.Delay(180).ConfigureAwait(false); } catch { }
                _suppressNextCapture = false;
            }
        });
    }

    public void PasteTextDirectly(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        nint targetHwnd = _lastExternalForegroundHwnd != 0 ? _lastExternalForegroundHwnd : Win32Interop.GetForegroundWindow();

        _ = Task.Run(async () =>
        {
            _suppressNextCapture = true;
            try
            {
                SetClipboardUnicodeText(text);
                await Task.Delay(55).ConfigureAwait(false);
                if (targetHwnd != 0 && Win32Interop.IsWindow(targetHwnd))
                    Win32Interop.ForceSetForegroundWindow(targetHwnd);
                await Task.Delay(65).ConfigureAwait(false);
                Win32Interop.SendKeyChord(Win32Interop.VK_LCONTROL, (ushort)'V');
            }
            catch (Exception ex)
            {
                _logger.Warn(nameof(ClipboardHistoryService), $"PasteTextDirectly failed: {ex.Message}");
            }
            finally
            {
                try { await Task.Delay(150).ConfigureAwait(false); } catch { }
                _suppressNextCapture = false;
            }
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
                try { await Task.Delay(180).ConfigureAwait(false); } catch { }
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
        }
        ScheduleIndexSave();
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
        }
        ScheduleIndexSave();
        TryDeleteFile(imgToDelete);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearUnpinned()
    {
        var imagesToDelete = new List<string>();
        lock (_sync)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                var e = _entries[i];
                if (!e.IsPinned && !string.IsNullOrEmpty(e.ImagePath))
                    imagesToDelete.Add(e.ImagePath);
            }
            _entries.RemoveAll(e => !e.IsPinned);
        }
        ScheduleIndexSave();
        foreach (string img in imagesToDelete) TryDeleteFile(img);
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ListenerLoop()
    {
        _listenerThreadId = Win32Interop.GetCurrentThreadId();
        _wndProc = ListenerWndProc;

        nint hInstance = Win32Interop.GetModuleHandle(null);
        string className = $"CoveClipListener_{Environment.ProcessId}_{Guid.NewGuid():N}";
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
            _listenerHwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, hInstance, 0);
            if (_listenerHwnd == 0) return;

            Win32Interop.AddClipboardFormatListener(_listenerHwnd);
            try
            {
                while (Win32Interop.GetMessage(out var msg, 0, 0, 0) > 0)
                {
                    Win32Interop.TranslateMessage(ref msg);
                    Win32Interop.DispatchMessage(ref msg);
                }
            }
            finally
            {
                if (_listenerHwnd != 0)
                {
                    Win32Interop.RemoveClipboardFormatListener(_listenerHwnd);
                    DestroyWindow(_listenerHwnd);
                    _listenerHwnd = 0;
                }
            }
        }
        finally
        {
            if (atom != 0)
                UnregisterClass(className, hInstance);
        }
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
        if (msg == Win32Interop.WM_CLOSE)
        {
            PostQuitMessage(0);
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

        string? capturedText = null;
        List<string>? capturedFiles = null;
        byte[]? rentedDib = null;
        int dibLength = 0;

        // Hold the OS clipboard lock ONLY for raw memory copy; release immediately before hashing/encoding/disk I/O!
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

            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                capturedText = ReadUnicodeTextUnlocked();
            }

            if (string.IsNullOrWhiteSpace(capturedText) && IsClipboardFormatAvailable(CF_HDROP))
            {
                capturedFiles = ReadFileDropListUnlocked();
            }

            if (string.IsNullOrWhiteSpace(capturedText) &&
                (capturedFiles is null || capturedFiles.Count == 0) &&
                _settingsStore.Current.Clipboard.CaptureImages &&
                IsClipboardFormatAvailable(CF_DIB))
            {
                rentedDib = ReadRawDibRentedUnlocked(out dibLength);
            }
        }
        finally
        {
            CloseClipboard();
        }

        // Process captured payloads completely outside the system clipboard lock
        if (!string.IsNullOrWhiteSpace(capturedText))
        {
            string storedText = capturedText.Length > MaxStoredTextChars
                ? capturedText[..MaxStoredTextChars]
                : capturedText;
            string trimmed = storedText.Trim();
            string hash = ComputeSha256(storedText);
            var kind = ClassifyText(trimmed);
            string preview = MakePreviewLine(trimmed);
            AddOrPromoteEntry(new ClipboardEntry(
                Id: Guid.NewGuid().ToString("N")[..12],
                Hash: hash,
                Kind: kind,
                PreviewText: preview,
                FullText: storedText,
                ImagePath: null,
                FilePaths: null,
                SourceApp: sourceApp,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                IsPinned: false));
            return;
        }

        if (capturedFiles is { Count: > 0 })
        {
            string joined = string.Join("\n", capturedFiles);
            string hash = ComputeSha256("files:" + joined);
            string preview = capturedFiles.Count == 1
                ? Path.GetFileName(capturedFiles[0])
                : $"{Path.GetFileName(capturedFiles[0])} (+{capturedFiles.Count - 1} files)";
            AddOrPromoteEntry(new ClipboardEntry(
                Id: Guid.NewGuid().ToString("N")[..12],
                Hash: hash,
                Kind: ClipboardContentKind.Files,
                PreviewText: preview,
                FullText: joined,
                ImagePath: null,
                FilePaths: capturedFiles,
                SourceApp: sourceApp,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                IsPinned: false));
            return;
        }

        if (rentedDib is not null && dibLength >= 40)
        {
            // Offload heavy PNG encoding and disk write off the clipboard listener pump thread
            byte[] dibBuf = rentedDib;
            int len = dibLength;
            string? src = sourceApp;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var encoded = EncodeDibToPng(dibBuf, len);
                    if (encoded is null) return;
                    var (pngBytes, width, height) = encoded.Value;

                    string hash = ComputeSha256Bytes(pngBytes);
                    string imgFile = Path.Combine(_imageDir, $"{hash[..16]}.png");
                    if (!File.Exists(imgFile))
                        File.WriteAllBytes(imgFile, pngBytes);

                    var entry = new ClipboardEntry(
                        Id: Guid.NewGuid().ToString("N")[..12],
                        Hash: hash,
                        Kind: ClipboardContentKind.Image,
                        PreviewText: $"Image ({width}×{height})",
                        FullText: null,
                        ImagePath: imgFile,
                        FilePaths: null,
                        SourceApp: src,
                        CapturedAtUtc: DateTimeOffset.UtcNow,
                        IsPinned: false);
                    AddOrPromoteEntry(entry);

                    if (_settingsStore.Current.Notch.EnableScreenshotLanding &&
                        ScreenshotDetector.IsLikelyScreenshot(src, width, height, acceptUnknownSource: true))
                    {
                        _screenshotBus.Publish(new ScreenshotLandingItem(
                            entry.Id,
                            imgFile,
                            width,
                            height,
                            src,
                            entry.CapturedAtUtc));
                    }
                }
                catch { }
                finally
                {
                    ArrayPool<byte>.Shared.Return(dibBuf);
                }
            });
        }
        else if (rentedDib is not null)
        {
            ArrayPool<byte>.Shared.Return(rentedDib);
        }
    }

    private void AddOrPromoteEntry(ClipboardEntry entry)
    {
        if (_disposed) return;

        List<string>? prunedImages = null;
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
                {
                    prunedImages ??= new List<string>();
                    prunedImages.Add(_entries[removeIdx].ImagePath!);
                }
                _entries.RemoveAt(removeIdx);
            }
        }

        ScheduleIndexSave();
        if (prunedImages is not null)
        {
            foreach (string img in prunedImages) TryDeleteFile(img);
        }
        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleIndexSave()
    {
        if (_disposed) return;
        _savePending = true;
        try { _saveTimer.Change(SaveDebounceMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void FlushIndexSave()
    {
        if (!_savePending) return;
        _savePending = false;

        List<ClipboardEntry> snapshot;
        lock (_sync)
        {
            snapshot = new List<ClipboardEntry>(_entries);
        }

        lock (_saveIoLock)
        {
            try
            {
                string json = JsonSerializer.Serialize(snapshot, JsonOpts);
                string tmp = $"{_indexFile}.tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, _indexFile, overwrite: true);
            }
            catch { }
        }
    }

    private static ClipboardContentKind ClassifyText(string text)
    {
        if (text.Length <= 2048 && Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
            return ClipboardContentKind.Url;

        if (text.Contains('\n') && (text.Contains('{') || text.Contains("=>") || text.Contains("def ") || text.Contains("public ") || text.Contains("const ")))
            return ClipboardContentKind.Code;

        return ClipboardContentKind.Text;
    }

    private static string MakePreviewLine(string text)
    {
        // Only normalize the leading slice needed for the 140-char preview (avoids cloning 512KB strings 3x!)
        int scanLen = Math.Min(text.Length, 256);
        string slice = scanLen < text.Length ? text[..scanLen] : text;
        string single = slice.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        return single.Length > 140 ? single[..140] + "…" : (scanLen < text.Length ? single + "…" : single);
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
            string? exe = ProcessMetadataCache.TryGetExecutablePath(pid);
            if (!string.IsNullOrWhiteSpace(exe))
                return Path.GetFileNameWithoutExtension(exe);
            return null;
        }
        catch { return null; }
    }

    private static string? ReadUnicodeTextUnlocked()
    {
        nint hData = GetClipboardData(CF_UNICODETEXT);
        if (hData == 0) return null;
        nuint byteSize = GlobalSize(hData);
        nint ptr = GlobalLock(hData);
        if (ptr == 0) return null;
        try
        {
            // Cap copy directly at MaxStoredTextChars (+1) so copying a 50MB text block never allocates a 50MB string
            int maxChars = byteSize > 0
                ? (int)Math.Min((ulong)(MaxStoredTextChars + 1), byteSize / 2)
                : MaxStoredTextChars + 1;
            string? s = Marshal.PtrToStringUni(ptr, maxChars);
            if (s is null) return null;
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s[..nul] : s;
        }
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

    private static byte[]? ReadRawDibRentedUnlocked(out int length)
    {
        length = 0;
        nint hDib = GetClipboardData(CF_DIB);
        if (hDib == 0) return null;
        nuint size = GlobalSize(hDib);
        if (size < 40 || size > 48 * 1024 * 1024) return null;

        nint ptr = GlobalLock(hDib);
        if (ptr == 0) return null;
        try
        {
            int len = (int)size;
            // Reserve 14 leading bytes for the BITMAPFILEHEADER so EncodeDibToPng needs zero extra copy!
            byte[] buf = ArrayPool<byte>.Shared.Rent(14 + len);
            Marshal.Copy(ptr, buf, 14, len);
            length = len;
            return buf;
        }
        catch { return null; }
        finally { GlobalUnlock(hDib); }
    }

    private static (byte[] Png, int Width, int Height)? EncodeDibToPng(byte[] dibWithHeaderRoom, int dibLength)
    {
        try
        {
            const int fileHeaderSize = 14;
            int headerSize = BitConverter.ToInt32(dibWithHeaderRoom, fileHeaderSize + 0);
            int bitCount = BitConverter.ToInt16(dibWithHeaderRoom, fileHeaderSize + 14);
            int compression = BitConverter.ToInt32(dibWithHeaderRoom, fileHeaderSize + 16);
            int colorsUsed = BitConverter.ToInt32(dibWithHeaderRoom, fileHeaderSize + 32);
            int colorTableSize = colorsUsed > 0 ? colorsUsed * 4 : (bitCount <= 8 ? (1 << bitCount) * 4 : 0);
            if (compression == 3 && headerSize == 40) colorTableSize += 12; // BI_BITFIELDS masks

            int totalSize = fileHeaderSize + dibLength;
            int pixelOffset = fileHeaderSize + headerSize + colorTableSize;

            // Write 14-byte BITMAPFILEHEADER directly in front of the DIB payload (zero second buffer!)
            dibWithHeaderRoom[0] = (byte)'B';
            dibWithHeaderRoom[1] = (byte)'M';
            BitConverter.TryWriteBytes(dibWithHeaderRoom.AsSpan(2, 4), totalSize);
            BitConverter.TryWriteBytes(dibWithHeaderRoom.AsSpan(6, 4), 0);
            BitConverter.TryWriteBytes(dibWithHeaderRoom.AsSpan(10, 4), pixelOffset);

            using var bmpStream = new MemoryStream(dibWithHeaderRoom, 0, totalSize, writable: false);
            using var bmp = new Bitmap(bmpStream);
            int width = bmp.Width;
            int height = bmp.Height;

            using var pngMs = new MemoryStream(64 * 1024);
            bmp.Save(pngMs, ImageFormat.Png);
            return (pngMs.ToArray(), width, height);
        }
        catch { return null; }
    }

    private static void SetClipboardUnicodeText(string text)
    {
        int byteCount = (text.Length + 1) * 2;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0))
            {
                try
                {
                    EmptyClipboard();
                    nint hGlobal = GlobalAlloc(0x0002 /* GMEM_MOVEABLE */, (nuint)byteCount);
                    if (hGlobal != 0)
                    {
                        bool ownedByClipboard = false;
                        nint ptr = 0;
                        try
                        {
                            ptr = GlobalLock(hGlobal);
                            if (ptr != 0)
                            {
                                unsafe
                                {
                                    fixed (char* src = text)
                                    {
                                        Buffer.MemoryCopy(src, (void*)ptr, byteCount, (long)text.Length * 2);
                                        *((char*)ptr + text.Length) = '\0';
                                    }
                                }
                                GlobalUnlock(hGlobal);
                                ptr = 0;
                                ownedByClipboard = SetClipboardData(CF_UNICODETEXT, hGlobal) != 0;
                            }
                        }
                        finally
                        {
                            if (ptr != 0)
                                GlobalUnlock(hGlobal);
                            if (!ownedByClipboard)
                                GlobalFree(hGlobal);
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
        using var bmp = new Bitmap(pngPath);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Bmp);

        // Read MemoryStream's internal buffer directly (avoids allocating a second 20-33MB LOH array via ToArray()!)
        if (!ms.TryGetBuffer(out var seg) || seg.Array is null || seg.Count <= 14)
            return;

        int dibOffset = seg.Offset + 14;
        int dibLen = seg.Count - 14;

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
                        bool ownedByClipboard = false;
                        nint ptr = 0;
                        try
                        {
                            ptr = GlobalLock(hGlobal);
                            if (ptr != 0)
                            {
                                Marshal.Copy(seg.Array, dibOffset, ptr, dibLen);
                                GlobalUnlock(hGlobal);
                                ptr = 0;
                                ownedByClipboard = SetClipboardData(CF_DIB, hGlobal) != 0;
                            }
                        }
                        finally
                        {
                            if (ptr != 0)
                                GlobalUnlock(hGlobal);
                            if (!ownedByClipboard)
                                GlobalFree(hGlobal);
                        }
                    }
                    return;
                }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(20);
        }
    }

    private void LoadIndex()
    {
        try
        {
            if (!File.Exists(_indexFile)) return;
            using var fs = new FileStream(_indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var list = JsonSerializer.Deserialize<List<ClipboardEntry>>(fs, JsonOpts);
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

    private static string ComputeSha256(string text)
    {
        // Fast stackalloc path for typical short clipboard items (0 heap allocations)
        if (text.Length <= 2048)
        {
            Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(text.Length)];
            int written = Encoding.UTF8.GetBytes(text.AsSpan(), utf8);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(utf8[..written], hash);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        // Streaming IncrementalHash with rented buffer for large payloads (0 LOH allocations)
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] rented = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            var encoder = Encoding.UTF8.GetEncoder();
            ReadOnlySpan<char> remaining = text.AsSpan();
            while (!remaining.IsEmpty)
            {
                encoder.Convert(remaining, rented, flush: false, out int charsUsed, out int bytesUsed, out _);
                if (bytesUsed > 0)
                    hasher.AppendData(rented, 0, bytesUsed);
                remaining = remaining[charsUsed..];
            }
            encoder.Convert(ReadOnlySpan<char>.Empty, rented, flush: true, out _, out int finalBytes, out _);
            if (finalBytes > 0)
                hasher.AppendData(rented, 0, finalBytes);

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static string ComputeSha256Bytes(byte[] bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void TryDeleteFile(string? path)
    {
        try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _saveTimer.Dispose();
        FlushIndexSave();

        if (_listenerHwnd != 0)
            Win32Interop.PostMessage(_listenerHwnd, Win32Interop.WM_CLOSE, 0, 0);
        else if (_listenerThreadId != 0)
            Win32Interop.PostThreadMessage(_listenerThreadId, Win32Interop.WM_QUIT, 0, 0);

        _listenerThread?.Join(350);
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
    private static extern bool UnregisterClass(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int nExitCode);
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
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint hMem);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint hMem);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(nint hDrop, uint iFile, StringBuilder? lpszFile, uint cch);
}
