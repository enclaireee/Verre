using System.Text.Json;
using Cove.Core.Contracts;

namespace Cove.Win32.Search;

/// <summary>
/// Fast read-only Chromium bookmark parser (Chrome, Edge, Brave, Vivaldi, Arc) with mtime caching.
/// </summary>
public sealed class BrowserBookmarksService : IBrowserBookmarksService
{
    private readonly object _sync = new();
    private readonly (string Browser, string Path)[] _sources;
    private readonly CachedSource[] _perFileCache;
    private bool _hasScanned;
    private DateTime _lastCheckUtc = DateTime.MinValue;
    private IReadOnlyList<BrowserBookmarkEntry> _cache = Array.Empty<BrowserBookmarkEntry>();

    public BrowserBookmarksService()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _sources =
        [
            ("Chrome", Path.Combine(localAppData, @"Google\Chrome\User Data\Default\Bookmarks")),
            ("Edge", Path.Combine(localAppData, @"Microsoft\Edge\User Data\Default\Bookmarks")),
            ("Brave", Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\User Data\Default\Bookmarks")),
            ("Vivaldi", Path.Combine(localAppData, @"Vivaldi\User Data\Default\Bookmarks"))
        ];
        _perFileCache = new CachedSource[_sources.Length];
        for (int i = 0; i < _perFileCache.Length; i++)
            _perFileCache[i] = new CachedSource();
    }

    public IReadOnlyList<BrowserBookmarkEntry> GetBookmarks()
    {
        lock (_sync)
        {
            DateTime now = DateTime.UtcNow;
            if (_hasScanned && (now - _lastCheckUtc).TotalSeconds < 15)
                return _cache;

            bool anyChanged = !_hasScanned;

            for (int i = 0; i < _sources.Length; i++)
            {
                var (browser, path) = _sources[i];
                var slot = _perFileCache[i];

                bool exists = false;
                DateTime mtime = DateTime.MinValue;
                long length = -1;
                try
                {
                    var fi = new FileInfo(path);
                    exists = fi.Exists;
                    if (exists)
                    {
                        mtime = fi.LastWriteTimeUtc;
                        length = fi.Length;
                    }
                }
                catch { }

                if (slot.Initialized && slot.Exists == exists && slot.LastWriteUtc == mtime && slot.Length == length)
                    continue;

                anyChanged = true;
                slot.Initialized = true;
                slot.Exists = exists;
                slot.LastWriteUtc = mtime;
                slot.Length = length;
                slot.Entries.Clear();

                if (!exists) continue;

                try
                {
                    using var fs = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 16384,
                        FileOptions.SequentialScan);
                    using var doc = JsonDocument.Parse(fs);
                    if (!doc.RootElement.TryGetProperty("roots", out var roots)) continue;

                    foreach (var rootProp in roots.EnumerateObject())
                    {
                        if (rootProp.Value.ValueKind == JsonValueKind.Object)
                            WalkNode(rootProp.Value, browser, rootProp.Name, slot.Entries);
                    }
                }
                catch { }
            }

            if (anyChanged)
            {
                int totalEstimate = 0;
                for (int i = 0; i < _perFileCache.Length; i++)
                    totalEstimate += _perFileCache[i].Entries.Count;

                if (totalEstimate == 0)
                {
                    _cache = Array.Empty<BrowserBookmarkEntry>();
                }
                else
                {
                    var merged = new List<BrowserBookmarkEntry>(totalEstimate);
                    var seenUrls = new HashSet<string>(totalEstimate, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < _perFileCache.Length; i++)
                    {
                        foreach (var entry in _perFileCache[i].Entries)
                        {
                            if (seenUrls.Add(entry.Url))
                                merged.Add(entry);
                        }
                    }
                    _cache = merged;
                }
            }

            _hasScanned = true;
            _lastCheckUtc = now;
            return _cache;
        }
    }

    private static void WalkNode(
        JsonElement node,
        string browser,
        string folder,
        List<BrowserBookmarkEntry> list)
    {
        if (node.TryGetProperty("type", out var typeProp))
        {
            string? type = typeProp.GetString();
            if (string.Equals(type, "url", StringComparison.OrdinalIgnoreCase))
            {
                string title = node.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                string url = node.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url))
                {
                    list.Add(new BrowserBookmarkEntry($"bm:{url.GetHashCode():X}", title, url, browser, folder));
                }
                return;
            }

            if (string.Equals(type, "folder", StringComparison.OrdinalIgnoreCase))
            {
                string subFolder = node.TryGetProperty("name", out var fn) ? fn.GetString() ?? folder : folder;
                if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
                {
                    foreach (var child in children.EnumerateArray())
                        WalkNode(child, browser, subFolder, list);
                }
            }
        }
    }

    private sealed class CachedSource
    {
        public bool Initialized;
        public bool Exists;
        public DateTime LastWriteUtc;
        public long Length;
        public readonly List<BrowserBookmarkEntry> Entries = new();
    }
}
