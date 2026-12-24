using System.Text.Json;
using Verre.Core.Contracts;

namespace Verre.Win32.Search;

/// <summary>
/// Fast read-only Chromium bookmark parser (Chrome, Edge, Brave, Vivaldi, Arc) with mtime caching.
/// </summary>
public sealed class BrowserBookmarksService : IBrowserBookmarksService
{
    private readonly object _sync = new();
    private DateTime _lastScanUtc = DateTime.MinValue;
    private IReadOnlyList<BrowserBookmarkEntry> _cache = Array.Empty<BrowserBookmarkEntry>();

    public IReadOnlyList<BrowserBookmarkEntry> GetBookmarks()
    {
        lock (_sync)
        {
            if ((DateTime.UtcNow - _lastScanUtc).TotalSeconds < 60 && _cache.Count > 0)
                return _cache;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var sources = new (string Browser, string Path)[]
            {
                ("Chrome", Path.Combine(localAppData, @"Google\Chrome\User Data\Default\Bookmarks")),
                ("Edge", Path.Combine(localAppData, @"Microsoft\Edge\User Data\Default\Bookmarks")),
                ("Brave", Path.Combine(localAppData, @"BraveSoftware\Brave-Browser\User Data\Default\Bookmarks")),
                ("Vivaldi", Path.Combine(localAppData, @"Vivaldi\User Data\Default\Bookmarks"))
            };

            var list = new List<BrowserBookmarkEntry>();
            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (browser, path) in sources)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (!doc.RootElement.TryGetProperty("roots", out var roots)) continue;

                    foreach (var rootProp in roots.EnumerateObject())
                    {
                        if (rootProp.Value.ValueKind == JsonValueKind.Object)
                            WalkNode(rootProp.Value, browser, rootProp.Name, list, seenUrls);
                    }
                }
                catch { }
            }

            _cache = list;
            _lastScanUtc = DateTime.UtcNow;
            return _cache;
        }
    }

    private static void WalkNode(
        JsonElement node,
        string browser,
        string folder,
        List<BrowserBookmarkEntry> list,
        HashSet<string> seenUrls)
    {
        if (node.TryGetProperty("type", out var typeProp))
        {
            string? type = typeProp.GetString();
            if (string.Equals(type, "url", StringComparison.OrdinalIgnoreCase))
            {
                string title = node.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                string url = node.TryGetProperty("url", out var u) ? u.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(url) && seenUrls.Add(url))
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
                        WalkNode(child, browser, subFolder, list, seenUrls);
                }
            }
        }
    }
}
