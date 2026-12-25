using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using Cove.Core.Contracts;

namespace Cove.DesignSystem.Controls;

/// <summary>
/// Shared bounded LRU cache of frozen decoded WPF <see cref="BitmapSource"/> icons across
/// Dock, Spotlight, Alt+Tab, ActiveApp, AudioFlyout, and Settings. Eliminates duplicate
/// per-window unbounded caches and collapses document/file lookups to per-extension entries.
/// </summary>
public interface IBitmapIconCache
{
    bool TryGet(string? path, nint hwnd, int decodePx, out BitmapSource? bitmap);
    BitmapSource? GetOrLoad(string? path, nint hwnd, int decodePx);
    Task<BitmapSource?> GetOrLoadAsync(string? path, nint hwnd, int decodePx);
}

public sealed class BitmapIconCache : IBitmapIconCache
{
    private const int MaxEntries = 192;

    private static readonly HashSet<string> UniqueIconExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".url", ".appref-ms", ".msc", ".cpl", ".scr", ".dll"
    };

    private readonly IIconProvider _iconProvider;
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly ConcurrentDictionary<string, Task<BitmapSource?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    private readonly record struct CacheEntry(string Key, BitmapSource? Bitmap);

    public BitmapIconCache(IIconProvider iconProvider)
    {
        _iconProvider = iconProvider;
    }

    public bool TryGet(string? path, nint hwnd, int decodePx, out BitmapSource? bitmap)
    {
        string key = BuildCacheKey(path, hwnd, decodePx, out _);
        return TryGetByKey(key, out bitmap);
    }

    public BitmapSource? GetOrLoad(string? path, nint hwnd, int decodePx)
    {
        string key = BuildCacheKey(path, hwnd, decodePx, out string? providerPath);
        if (TryGetByKey(key, out var cached))
            return cached;

        BitmapSource? bmp = LoadAndDecode(providerPath, hwnd, decodePx);
        PutByKey(key, bmp);
        return bmp;
    }

    public Task<BitmapSource?> GetOrLoadAsync(string? path, nint hwnd, int decodePx)
    {
        string key = BuildCacheKey(path, hwnd, decodePx, out string? providerPath);
        if (TryGetByKey(key, out var cached))
            return Task.FromResult(cached);

        return _inFlight.GetOrAdd(key, k => Task.Run(() =>
        {
            try
            {
                BitmapSource? bmp = LoadAndDecode(providerPath, hwnd, decodePx);
                PutByKey(k, bmp);
                return bmp;
            }
            finally
            {
                _inFlight.TryRemove(k, out _);
            }
        }));
    }

    private BitmapSource? LoadAndDecode(string? providerPath, nint hwnd, int decodePx)
    {
        try
        {
            byte[]? png = _iconProvider.GetAppIconPng(providerPath, hwnd);
            if (png is { Length: > 0 })
                return BitmapHelper.FromBytes(png, decodePixelWidth: decodePx);
        }
        catch { }

        return null;
    }

    private bool TryGetByKey(string key, out BitmapSource? bitmap)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }
        bitmap = null;
        return false;
    }

    private void PutByKey(string key, BitmapSource? bitmap)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                existing.Value = new CacheEntry(key, bitmap);
                _lru.AddFirst(existing);
                return;
            }

            while (_map.Count >= MaxEntries && _lru.Last is { } oldest)
            {
                _map.Remove(oldest.Value.Key);
                _lru.RemoveLast();
            }

            var node = new LinkedListNode<CacheEntry>(new CacheEntry(key, bitmap));
            _lru.AddFirst(node);
            _map[key] = node;
        }
    }

    private static string BuildCacheKey(string? path, nint hwnd, int decodePx, out string? providerPath)
    {
        providerPath = path;
        if (string.IsNullOrWhiteSpace(path))
            return $"hwnd:{hwnd}|{decodePx}";

        // Host proxy executables (UWP/PWA) vary their icon per window handle
        if (hwnd != 0 && IsHostProxyExecutable(path))
            return $"hwnd:{hwnd}:{path}|{decodePx}";

        // Key non-executable/non-shortcut documents by extension so file search never bloats the cache
        if (hwnd == 0)
        {
            string ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && !UniqueIconExtensions.Contains(ext))
            {
                string extKey = $"ext:{ext.ToLowerInvariant()}";
                providerPath = extKey;
                return $"{extKey}|{decodePx}";
            }
        }

        return $"{path}|{decodePx}";
    }

    private static bool IsHostProxyExecutable(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return name.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("chrome_proxy", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("msedge_proxy", StringComparison.OrdinalIgnoreCase);
    }
}
