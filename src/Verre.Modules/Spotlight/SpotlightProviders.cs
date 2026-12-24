using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Spotlight;

namespace Verre.Modules.Spotlight;

/// <summary>
/// Aggregates all Verre Spotlight providers with two-phase instant + async Everything IPC search:
/// - Phase 1 (<see cref="SearchInstant"/>): zero-latency (&lt;2ms) in-memory apps, inline tools,
///   commands, settings, snippets, clipboard, bookmarks, and URLs.
/// - Phase 2 (<see cref="SearchEverythingAsync"/>): non-blocking Voidtools Everything file search
///   prioritizing user folders while filtering OS/cache noise (unfiltered via 'f ' prefix).
/// All file previews load lazily on demand so search never blocks on disk or OneDrive I/O.
/// </summary>
public sealed class SpotlightSearchCoordinator
{
    private static readonly HttpClient FxHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private static readonly string UserProfilePath =
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static readonly string[] PriorityUserFolders =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "OneDrive")
    ];

    private readonly ISettingsStore _settingsStore;
    private readonly IInstalledAppsService _apps;
    private readonly IEverythingSearchService _everything;
    private readonly IBrowserBookmarksService _bookmarks;
    private readonly IClipboardHistoryService _clipboard;
    private readonly ISnippetStore _snippets;
    private readonly IWorkspaceService _workspaces;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly ISystemStatusService _systemStatus;
    private readonly IOsdBus _osd;
    private readonly FrecencyStore _frecency;
    private readonly Action _openSettings;

    private Dictionary<string, double>? _liveUsdRates;
    private bool _fxFetchStarted;

    public FrecencyStore Frecency => _frecency;
    public bool IsEverythingConnected => _everything.IsAvailable;

    public SpotlightSearchCoordinator(
        ISettingsStore settingsStore,
        IInstalledAppsService apps,
        IEverythingSearchService everything,
        IBrowserBookmarksService bookmarks,
        IClipboardHistoryService clipboard,
        ISnippetStore snippets,
        IWorkspaceService workspaces,
        ITaskbarGuard taskbarGuard,
        ISystemStatusService systemStatus,
        IOsdBus osd,
        FrecencyStore frecency,
        Action openSettings)
    {
        _settingsStore = settingsStore;
        _apps = apps;
        _everything = everything;
        _bookmarks = bookmarks;
        _clipboard = clipboard;
        _snippets = snippets;
        _workspaces = workspaces;
        _taskbarGuard = taskbarGuard;
        _systemStatus = systemStatus;
        _osd = osd;
        _frecency = frecency;
        _openSettings = openSettings;

        EnsureFxRatesLoadedAsync();
    }

    /// <summary>
    /// Full combined search (Phase 1 instant + Phase 2 Everything IPC).
    /// </summary>
    public async Task<IReadOnlyList<SpotlightResult>> SearchAsync(string rawQuery, CancellationToken ct)
    {
        var instant = SearchInstant(rawQuery);
        if (!NeedsAsyncFileSearch(rawQuery))
            return instant;

        var files = await SearchEverythingAsync(rawQuery, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Array.Empty<SpotlightResult>();

        return MergeWithEverything(rawQuery, instant, files);
    }

    /// <summary>
    /// Phase 1: Pure in-memory synchronous search (&lt;2ms) so keystrokes update immediately with zero lag.
    /// Empty query returns no rows (minimalist floating bar only).
    /// </summary>
    public IReadOnlyList<SpotlightResult> SearchInstant(string rawQuery)
    {
        string q = (rawQuery ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q))
            return Array.Empty<SpotlightResult>();

        var cfg = _settingsStore.Current.Spotlight;
        int maxResults = Math.Clamp(cfg.MaxResults, 4, 14);

        // Explicit prefix scopes for zero-noise workflows
        if (q.StartsWith('>'))
            return BuildShellResults(q[1..].Trim());

        if (q.StartsWith("kill ", StringComparison.OrdinalIgnoreCase) || q.Equals("kill", StringComparison.OrdinalIgnoreCase))
            return BuildProcessKillerResults(q.Length > 5 ? q[5..].Trim() : string.Empty, maxResults);

        if (q.StartsWith("cb ", StringComparison.OrdinalIgnoreCase) || q.Equals("cb", StringComparison.OrdinalIgnoreCase))
            return BuildClipboardResults(q.Length > 3 ? q[3..].Trim() : string.Empty, maxResults, forcePrefix: true);

        if (q.StartsWith(';'))
            return BuildSnippetResults(q, maxResults);

        if (q.StartsWith("b ", StringComparison.OrdinalIgnoreCase))
            return BuildBookmarkResults(q[2..].Trim(), maxResults);

        if (q.StartsWith("s ", StringComparison.OrdinalIgnoreCase))
            return BuildSystemAndSettingsResults(q[2..].Trim(), maxResults, onlySettings: true);

        if (q.StartsWith("f ", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<SpotlightResult>();

        if (q.StartsWith('!'))
            return BuildWebBangResults(q);

        var combined = new List<SpotlightResult>(24);

        // 1. Inline Math / Units / Currency / Color / Dev tools (hero priority)
        if (BuildInlineToolResult(q) is { } inlineHit)
            combined.Add(inlineHit);

        // 2. Installed Apps (highest general priority)
        combined.AddRange(BuildAppResults(q, maxResults));

        // 3. System Commands & Windows Settings
        combined.AddRange(BuildSystemAndSettingsResults(q, 5, onlySettings: false));

        // 4. Snippets & strong Clipboard matches
        if (q.Length >= 2)
            combined.AddRange(BuildSnippetResults(q, 3));
        if (q.Length >= 3)
            combined.AddRange(BuildClipboardResults(q, 3, forcePrefix: false));

        // 5. Bookmarks (3+ chars)
        if (cfg.EnableBookmarks && q.Length >= 3)
            combined.AddRange(BuildBookmarkResults(q, 4));

        // 6. Direct URL
        if (TryBuildDirectUrlResult(q) is { } urlHit)
            combined.Add(urlHit);

        return FinalizeRanking(q, combined, maxResults, includeWebFallback: true);
    }

    public bool NeedsAsyncFileSearch(string rawQuery)
    {
        string q = (rawQuery ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q))
            return false;

        if (!_settingsStore.Current.Spotlight.EnableEverythingIpc || !_everything.IsAvailable)
            return false;

        if (q.StartsWith("f ", StringComparison.OrdinalIgnoreCase))
            return q.Length > 2 && !string.IsNullOrWhiteSpace(q[2..]);

        if (IsExplicitNonFileScope(q))
            return false;

        // Avoid firing noisy 1-character drive-wide queries
        return q.Length >= 2;
    }

    /// <summary>
    /// Phase 2: Async Voidtools Everything IPC query. Never touches disk for previews.
    /// </summary>
    public async Task<IReadOnlyList<SpotlightResult>> SearchEverythingAsync(string rawQuery, CancellationToken ct)
    {
        string q = (rawQuery ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(q) || ct.IsCancellationRequested)
            return Array.Empty<SpotlightResult>();

        var cfg = _settingsStore.Current.Spotlight;
        if (!cfg.EnableEverythingIpc)
            return Array.Empty<SpotlightResult>();

        int maxResults = Math.Clamp(cfg.MaxResults, 4, 14);
        bool explicitFileScope = q.StartsWith("f ", StringComparison.OrdinalIgnoreCase);
        string term = explicitFileScope ? q[2..].Trim() : q;

        if (string.IsNullOrWhiteSpace(term))
            return Array.Empty<SpotlightResult>();

        int limit = explicitFileScope ? maxResults : Math.Min(5, maxResults);
        return await BuildEverythingResultsAsync(term, limit, explicitFileScope, ct).ConfigureAwait(false);
    }

    public IReadOnlyList<SpotlightResult> MergeWithEverything(
        string rawQuery,
        IReadOnlyList<SpotlightResult> instantResults,
        IReadOnlyList<SpotlightResult> fileHits)
    {
        string q = (rawQuery ?? string.Empty).Trim();
        var cfg = _settingsStore.Current.Spotlight;
        int maxResults = Math.Clamp(cfg.MaxResults, 4, 14);

        if (q.StartsWith("f ", StringComparison.OrdinalIgnoreCase))
        {
            return fileHits.Count > 0
                ? FinalizeRanking(q[2..].Trim(), fileHits, maxResults, includeWebFallback: false)
                : Array.Empty<SpotlightResult>();
        }

        if (fileHits.Count == 0)
            return instantResults;

        var combined = new List<SpotlightResult>(instantResults.Count + fileHits.Count);
        foreach (var item in instantResults)
        {
            if (!string.Equals(item.Id, "web:fallback", StringComparison.Ordinal))
                combined.Add(item);
        }
        combined.AddRange(fileHits);

        return FinalizeRanking(q, combined, maxResults, includeWebFallback: true);
    }

    private IReadOnlyList<SpotlightResult> FinalizeRanking(
        string q,
        IEnumerable<SpotlightResult> items,
        int maxResults,
        bool includeWebFallback)
    {
        bool useFrecency = _settingsStore.Current.Spotlight.EnableFrecency;

        var deduped = new Dictionary<string, SpotlightResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            int boost = useFrecency ? _frecency.GetBoost(item.Id, q) : 0;
            var scored = boost > 0 ? item with { Score = item.Score + boost } : item;

            if (!deduped.TryGetValue(scored.Id, out var existing) || scored.Score > existing.Score)
                deduped[scored.Id] = scored;
        }

        var ranked = deduped.Values
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Title.Length)
            .Take(maxResults)
            .ToList();

        if (includeWebFallback && !string.IsNullOrWhiteSpace(q))
        {
            // Keep a discreet web fallback at the bottom when results are sparse or empty
            if (ranked.Count == 0 || (ranked.Count < maxResults && ranked[0].Kind != SpotlightItemKind.WebSearch))
                ranked.Add(BuildDefaultWebFallback(q));
        }

        return ranked;
    }

    private static bool IsExplicitNonFileScope(string q) =>
        q.StartsWith('>') ||
        q.StartsWith(';') ||
        q.StartsWith('!') ||
        q.StartsWith("kill ", StringComparison.OrdinalIgnoreCase) ||
        q.Equals("kill", StringComparison.OrdinalIgnoreCase) ||
        q.StartsWith("cb ", StringComparison.OrdinalIgnoreCase) ||
        q.Equals("cb", StringComparison.OrdinalIgnoreCase) ||
        q.StartsWith("b ", StringComparison.OrdinalIgnoreCase) ||
        q.StartsWith("s ", StringComparison.OrdinalIgnoreCase);

    private SpotlightResult? BuildInlineToolResult(string q)
    {
        var eval = InlineToolEvaluator.TryEvaluate(q, _liveUsdRates);
        if (eval is null) return null;

        string copyValue = eval.CopyText;
        var preview = new SpotlightPreview(
            Title: eval.PrimaryValue,
            Subtitle: eval.Subtitle,
            ColorHex: eval.ColorHex,
            Metadata: eval.Details);

        bool autoPreview = eval.Kind == SpotlightItemKind.Color ||
                           (eval.Details is { Count: >= 3 } && eval.Kind == SpotlightItemKind.DevTool);

        return new SpotlightResult(
            Id: $"inline:{eval.Kind}:{q}",
            Title: eval.PrimaryValue,
            Subtitle: eval.Subtitle,
            Kind: eval.Kind,
            Score: 3000,
            MatchedTitleIndices: Array.Empty<int>(),
            IconGlyph: eval.IconGlyph,
            IconSourcePath: null,
            BadgeText: eval.BadgeText,
            ExecutePrimary: () =>
            {
                _clipboard.CopyText(copyValue);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", $"Copied {copyValue}", DurationMs: 1000));
            },
            BuildActions: () =>
            {
                var acts = new List<SpotlightAction>
                {
                    new("copy", "Copy Result", "\uE8C8", "Enter", false, () => _clipboard.CopyText(copyValue)),
                    new("paste", "Paste into Active App", "\uE77F", "Shift+Enter", false, () => _clipboard.PasteTextDirectly(copyValue))
                };
                if (eval.Details is not null)
                {
                    foreach (var kv in eval.Details.Take(4))
                    {
                        string v = kv.Value;
                        acts.Add(new SpotlightAction($"copy-{kv.Key}", $"Copy {kv.Key}: {v}", "\uE8C8", null, false, () => _clipboard.CopyText(v)));
                    }
                }
                return acts;
            },
            Preview: preview,
            AccentHex: eval.ColorHex,
            AutoOpenPreview: autoPreview,
            QuickCopyText: copyValue);
    }

    private IReadOnlyList<SpotlightResult> BuildAppResults(string q, int limit)
    {
        var list = new List<SpotlightResult>();
        foreach (var app in _apps.GetApps())
        {
            var m = FuzzyMatcher.Match(q, app.Name);
            int[] highlights = m.MatchedIndices;
            int score;

            if (m.IsMatch)
            {
                // Apps cleanly outrank general file matches
                score = m.Score + 560;
            }
            else if (!string.IsNullOrWhiteSpace(app.Keywords))
            {
                var km = FuzzyMatcher.Match(q, app.Keywords);
                if (!km.IsMatch) continue;
                score = km.Score + 340;
                highlights = Array.Empty<int>();
            }
            else
            {
                continue;
            }

            list.Add(CreateAppResult(app, score, highlights));
        }

        return list.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private SpotlightResult CreateAppResult(InstalledAppEntry app, int score, int[] matchedIndices)
    {
        string targetPath = app.IsUwpApp ? app.LaunchTarget : (app.IconPath ?? app.LaunchTarget);
        string subtitle = app.IsUwpApp ? "Windows App" : ShortenPath(Path.GetDirectoryName(targetPath) ?? targetPath);

        return new SpotlightResult(
            Id: app.Id,
            Title: app.Name,
            Subtitle: subtitle,
            Kind: SpotlightItemKind.App,
            Score: score,
            MatchedTitleIndices: matchedIndices,
            IconGlyph: "\uE71D",
            IconSourcePath: app.IconPath,
            BadgeText: "App",
            ExecutePrimary: () => _apps.Launch(app, runAsAdmin: false),
            BuildActions: () =>
            {
                var actions = new List<SpotlightAction>
                {
                    new("open", "Launch Application", "\uE768", "Enter", false, () => _apps.Launch(app, false))
                };
                if (!app.IsUwpApp)
                {
                    actions.Add(new("admin", "Run as Administrator", "\uE7EF", "Shift+Enter", false, () => _apps.Launch(app, true)));
                    actions.Add(new("reveal", "Open Containing Folder", "\uE8DA", null, false, () => RevealInExplorer(targetPath)));
                    actions.Add(new("copypath", "Copy Executable Path", "\uE8C8", "Ctrl+C", false, () =>
                    {
                        _clipboard.CopyText(targetPath);
                        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Copied path", DurationMs: 900));
                    }));
                    actions.Add(new("pindock", "Pin to Verre Dock", "\uE718", null, false, () => PinAppToDock(app.Name, targetPath)));
                }
                AddForgetRankingActionIfBoosted(actions, app.Id, app.Name);
                return actions;
            },
            LoadPreview: () => new SpotlightPreview(
                Title: app.Name,
                Subtitle: app.IsUwpApp ? "Windows App" : "Desktop Application",
                FilePath: app.IsUwpApp ? null : targetPath,
                Metadata:
                [
                    new("Location", app.IsUwpApp ? "AppsFolder" : ShortenPath(targetPath)),
                    new("Type", app.IsUwpApp ? "UWP / MSIX" : "Win32 Desktop")
                ]),
            AutoOpenPreview: false,
            QuickCopyText: app.IsUwpApp ? app.Name : targetPath);
    }

    private async Task<IReadOnlyList<SpotlightResult>> BuildEverythingResultsAsync(
        string q,
        int limit,
        bool explicitFileScope,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q)) return Array.Empty<SpotlightResult>();

        // Default mode excludes OS/AppData/cache/build noise so user files surface cleanly.
        // Prefixing with "f " searches the entire Everything index unfiltered.
        string everythingQuery = explicitFileScope
            ? q
            : $"{q} !C:\\Windows\\ !C:\\ProgramData\\ !\\AppData\\ !\\node_modules\\ !\\.git\\ !\\WindowsApps\\ !\\$Recycle.Bin\\ !\\obj\\ !\\bin\\ !\\.vs\\";

        var hits = await _everything.SearchAsync(everythingQuery, Math.Min(30, limit * 4), ct).ConfigureAwait(false);
        if (hits.Count == 0 || ct.IsCancellationRequested)
            return Array.Empty<SpotlightResult>();

        var results = new List<SpotlightResult>(hits.Count);
        foreach (var hit in hits)
        {
            var m = FuzzyMatcher.Match(q, hit.FileName);
            int score;
            if (m.IsMatch)
            {
                // Keep general files comfortably ranked below strong app matches
                score = Math.Min(920, (int)(m.Score * 0.62)) + (explicitFileScope ? 500 : 0);
            }
            else if (explicitFileScope)
            {
                score = 220;
            }
            else
            {
                continue;
            }

            if (IsInPriorityUserFolder(hit.DirectoryPath))
                score += 180;
            else if (!string.IsNullOrEmpty(UserProfilePath) &&
                     hit.DirectoryPath.StartsWith(UserProfilePath, StringComparison.OrdinalIgnoreCase))
                score += 110;

            if (hit.FileName.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                score += 90;

            if (hit.IsFolder)
                score += 25;

            // Penalize deeply nested paths
            int depth = CountPathSeparators(hit.DirectoryPath);
            if (depth > 6)
                score -= Math.Min(120, (depth - 6) * 20);

            string fullPath = hit.FullPath;
            bool isFolder = hit.IsFolder;
            string ext = Path.GetExtension(hit.FileName).ToLowerInvariant();
            bool isImage = !isFolder && ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp";
            string shortDir = ShortenPath(hit.DirectoryPath);
            var capturedHit = hit;

            results.Add(new SpotlightResult(
                Id: $"file:{fullPath.ToLowerInvariant()}",
                Title: hit.FileName,
                Subtitle: shortDir,
                Kind: isFolder ? SpotlightItemKind.Folder : SpotlightItemKind.File,
                Score: score,
                MatchedTitleIndices: m.IsMatch ? m.MatchedIndices : Array.Empty<int>(),
                IconGlyph: isFolder ? "\uE8B7" : "\uE8A5",
                IconSourcePath: isFolder ? null : fullPath,
                BadgeText: shortDir,
                ExecutePrimary: () => OpenShellPath(fullPath),
                BuildActions: () => BuildFileActions(fullPath, isFolder),
                LoadPreview: () => BuildFilePreviewOnDemand(capturedHit),
                AutoOpenPreview: isImage,
                QuickCopyText: fullPath));
        }

        return results.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private IReadOnlyList<SpotlightAction> BuildFileActions(string fullPath, bool isFolder)
    {
        string folder = isFolder ? fullPath : (Path.GetDirectoryName(fullPath) ?? fullPath);
        string id = $"file:{fullPath.ToLowerInvariant()}";
        var actions = new List<SpotlightAction>
        {
            new("open", isFolder ? "Open Folder" : "Open File", "\uE8E5", "Enter", false, () => OpenShellPath(fullPath)),
            new("reveal", "Show in File Explorer", "\uE8DA", "Shift+Enter", false, () => RevealInExplorer(fullPath)),
            new("terminal", "Open Folder in Terminal", "\uE756", null, false, () => OpenInTerminal(folder)),
            new("copypath", "Copy Full Path", "\uE8C8", "Ctrl+C", false, () =>
            {
                _clipboard.CopyText(fullPath);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Copied path", DurationMs: 900));
            })
        };
        AddForgetRankingActionIfBoosted(actions, id, Path.GetFileName(fullPath));
        return actions;
    }

    /// <summary>
    /// Runs lazily on a background thread ONLY when the preview pane is opened for the selected file.
    /// Avoids hydrating OneDrive cloud-only placeholders (FileAttributes.RecallOnDataAccess / Offline).
    /// </summary>
    private static SpotlightPreview BuildFilePreviewOnDemand(EverythingFileHit hit)
    {
        var meta = new List<KeyValuePair<string, string>>
        {
            new("Folder", ShortenPath(hit.DirectoryPath))
        };

        string? bodyText = null;
        byte[]? imgBytes = null;

        try
        {
            if (!hit.IsFolder && File.Exists(hit.FullPath))
            {
                var fi = new FileInfo(hit.FullPath);
                meta.Add(new("Size", FormatFileSize(fi.Length)));
                meta.Add(new("Modified", fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm")));

                // Never trigger slow network downloads for OneDrive cloud-only files
                const FileAttributes CloudPlaceholderMask = (FileAttributes)0x00400000 | FileAttributes.Offline;
                bool isCloudOnly = (fi.Attributes & CloudPlaceholderMask) != 0;

                if (!isCloudOnly)
                {
                    string ext = fi.Extension.ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" && fi.Length <= 8 * 1024 * 1024)
                    {
                        imgBytes = File.ReadAllBytes(hit.FullPath);
                    }
                    else if (ext is ".txt" or ".md" or ".json" or ".cs" or ".py" or ".js" or ".ts" or ".yaml" or ".yml" or ".xml" or ".csv" or ".log" or ".ini" && fi.Length <= 256 * 1024)
                    {
                        using var sr = new StreamReader(hit.FullPath);
                        char[] buf = new char[1200];
                        int read = sr.Read(buf, 0, buf.Length);
                        bodyText = new string(buf, 0, read);
                    }
                }
                else
                {
                    meta.Add(new("Status", "Cloud-only (OneDrive)"));
                }
            }
        }
        catch { }

        string extLabel = Path.GetExtension(hit.FileName).TrimStart('.').ToUpperInvariant();
        return new SpotlightPreview(
            Title: hit.FileName,
            Subtitle: hit.IsFolder ? "Folder" : (string.IsNullOrEmpty(extLabel) ? "File" : $"{extLabel} File"),
            BodyText: bodyText,
            FilePath: hit.FullPath,
            ImageBytes: imgBytes,
            Metadata: meta);
    }

    private IReadOnlyList<SpotlightResult> BuildClipboardResults(string q, int limit, bool forcePrefix)
    {
        var entries = _clipboard.GetEntries();
        var results = new List<SpotlightResult>();

        foreach (var entry in entries)
        {
            string searchable = entry.FullText ?? entry.PreviewText;
            var m = FuzzyMatcher.Match(q, searchable);
            if (!m.IsMatch) continue;
            if (!forcePrefix && !entry.IsPinned && m.Score < 550) continue;

            var captured = entry;
            bool isRich = entry.Kind is ClipboardContentKind.Image or ClipboardContentKind.Code ||
                          (entry.FullText?.Length > 80);

            results.Add(new SpotlightResult(
                Id: $"cb:{entry.Id}",
                Title: entry.PreviewText,
                Subtitle: $"{entry.SourceApp ?? "Clipboard"} · {FormatRelativeTime(entry.CapturedAtUtc)}",
                Kind: SpotlightItemKind.Clipboard,
                Score: forcePrefix ? (900 + m.Score) : (m.Score + (entry.IsPinned ? 140 : 0)),
                MatchedTitleIndices: m.MatchedIndices,
                IconGlyph: entry.Kind == ClipboardContentKind.Image ? "\uEB9F" : "\uE77F",
                IconSourcePath: null,
                BadgeText: entry.IsPinned ? "Pinned" : "Clipboard",
                ExecutePrimary: () => _clipboard.PasteEntry(captured),
                BuildActions: () =>
                [
                    new("paste", "Paste into Active App", "\uE77F", "Enter", false, () => _clipboard.PasteEntry(captured)),
                    new("plain", "Paste as Plain Text", "\uE8E9", "Shift+Enter", false, () => _clipboard.PasteEntry(captured, plainTextOnly: true)),
                    new("pin", captured.IsPinned ? "Unpin Clip" : "Pin Clip", "\uE718", null, false, () => _clipboard.TogglePin(captured.Id)),
                    new("del", "Delete Clip", "\uE74D", null, true, () => _clipboard.DeleteEntry(captured.Id))
                ],
                LoadPreview: () =>
                {
                    byte[]? img = captured.Kind == ClipboardContentKind.Image &&
                                  !string.IsNullOrEmpty(captured.ImagePath) &&
                                  File.Exists(captured.ImagePath)
                        ? SafeReadBytes(captured.ImagePath)
                        : null;
                    return new SpotlightPreview(
                        Title: captured.SourceApp ?? "Clipboard",
                        Subtitle: captured.CapturedAtUtc.ToLocalTime().ToString("ddd HH:mm"),
                        BodyText: captured.FullText,
                        ImageBytes: img);
                },
                AutoOpenPreview: forcePrefix || isRich,
                QuickCopyText: entry.FullText ?? entry.PreviewText));
        }

        return results.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private IReadOnlyList<SpotlightResult> BuildSnippetResults(string q, int limit)
    {
        bool explicitPrefix = q.StartsWith(';');
        var list = new List<SpotlightResult>();

        foreach (var snip in _snippets.GetAll())
        {
            var mk = FuzzyMatcher.Match(q, snip.Keyword);
            var mt = FuzzyMatcher.Match(q.TrimStart(';'), snip.Title);
            if (!mk.IsMatch && !mt.IsMatch) continue;

            int score = Math.Max(mk.IsMatch ? mk.Score + 300 : 0, mt.IsMatch ? mt.Score + 120 : 0);
            if (explicitPrefix) score += 600;

            string expanded = _snippets.ExpandTokens(snip.Content);
            var capturedSnip = snip;
            list.Add(new SpotlightResult(
                Id: $"snip:{snip.Id}",
                Title: snip.Title,
                Subtitle: expanded,
                Kind: SpotlightItemKind.Snippet,
                Score: score,
                MatchedTitleIndices: mt.IsMatch ? mt.MatchedIndices : Array.Empty<int>(),
                IconGlyph: "\uE943",
                IconSourcePath: null,
                BadgeText: snip.Keyword,
                ExecutePrimary: () => _clipboard.PasteTextDirectly(_snippets.ExpandTokens(capturedSnip.Content)),
                BuildActions: () =>
                [
                    new("paste", "Paste Snippet", "\uE77F", "Enter", false, () => _clipboard.PasteTextDirectly(_snippets.ExpandTokens(capturedSnip.Content))),
                    new("copy", "Copy Expanded Text", "\uE8C8", "Ctrl+C", false, () => _clipboard.CopyText(_snippets.ExpandTokens(capturedSnip.Content)))
                ],
                Preview: new SpotlightPreview(snip.Title, snip.Keyword, BodyText: expanded),
                AutoOpenPreview: explicitPrefix,
                QuickCopyText: expanded));
        }

        return list.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private IReadOnlyList<SpotlightResult> BuildShellResults(string cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd))
        {
            return
            [
                new SpotlightResult(
                    "shell:hint",
                    "Run a PowerShell command…",
                    "Example: > ipconfig /all  or  > winget upgrade",
                    SpotlightItemKind.Shell, 1000, Array.Empty<int>(), "\uE756", null, "Shell",
                    () => OpenInTerminal(UserProfilePath))
            ];
        }

        return
        [
            new SpotlightResult(
                $"shell:{cmd}",
                cmd,
                "Run in PowerShell · Shift+Enter for Admin",
                SpotlightItemKind.Shell, 2400, Array.Empty<int>(), "\uE756", null, "Shell",
                () => RunShellCommand(cmd, asAdmin: false),
                BuildActions: () =>
                [
                    new("run", "Run in Terminal", "\uE756", "Enter", false, () => RunShellCommand(cmd, false)),
                    new("admin", "Run as Administrator", "\uE7EF", "Shift+Enter", false, () => RunShellCommand(cmd, true)),
                    new("copy", "Copy Command", "\uE8C8", "Ctrl+C", false, () => _clipboard.CopyText(cmd))
                ],
                Preview: new SpotlightPreview("PowerShell Command", "Runs interactively in Terminal", BodyText: cmd),
                AutoOpenPreview: false,
                QuickCopyText: cmd)
        ];
    }

    private IReadOnlyList<SpotlightResult> BuildProcessKillerResults(string filter, int limit)
    {
        var results = new List<SpotlightResult>();
        int ownPid = Environment.ProcessId;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == ownPid || proc.Id <= 4) continue;
                string name = proc.ProcessName;
                string title = proc.MainWindowTitle;
                string label = string.IsNullOrWhiteSpace(title) ? name : $"{name} — {title}";

                var m = FuzzyMatcher.Match(filter, label);
                if (!m.IsMatch) continue;

                long memMb = proc.WorkingSet64 / (1024 * 1024);
                int pid = proc.Id;
                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; } catch { }

                results.Add(new SpotlightResult(
                    Id: $"kill:{pid}",
                    Title: string.IsNullOrWhiteSpace(title) ? name : $"{name} · {title}",
                    Subtitle: $"PID {pid} · {memMb} MB",
                    Kind: SpotlightItemKind.Process,
                    Score: string.IsNullOrWhiteSpace(filter) ? (int)Math.Min(1200, memMb) : m.Score + 500,
                    MatchedTitleIndices: m.MatchedIndices,
                    IconGlyph: "\uE711",
                    IconSourcePath: exePath,
                    BadgeText: $"{memMb} MB",
                    ExecutePrimary: () => KillProcess(pid, entireTree: false, name),
                    BuildActions: () =>
                    [
                        new("kill", $"Terminate {name}", "\uE711", "Enter", true, () => KillProcess(pid, false, name)),
                        new("killtree", $"Force Kill Process Tree ({name})", "\uEA39", "Shift+Enter", true, () => KillProcess(pid, true, name)),
                        new("copypid", $"Copy PID ({pid})", "\uE8C8", "Ctrl+C", false, () => _clipboard.CopyText(pid.ToString()))
                    ],
                    QuickCopyText: pid.ToString()));
            }
            catch { }
            finally { proc.Dispose(); }
        }

        return results.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private IReadOnlyList<SpotlightResult> BuildBookmarkResults(string q, int limit)
    {
        var list = new List<SpotlightResult>();
        foreach (var bm in _bookmarks.GetBookmarks())
        {
            var m = FuzzyMatcher.Match(q, bm.Title);
            int[] highlights = m.MatchedIndices;
            if (!m.IsMatch)
            {
                m = FuzzyMatcher.Match(q, bm.Url);
                highlights = Array.Empty<int>();
            }
            if (!m.IsMatch) continue;

            string url = bm.Url;
            list.Add(new SpotlightResult(
                Id: bm.Id,
                Title: bm.Title,
                Subtitle: bm.Url,
                Kind: SpotlightItemKind.Bookmark,
                Score: m.Score + 90,
                MatchedTitleIndices: highlights,
                IconGlyph: "\uE734",
                IconSourcePath: null,
                BadgeText: bm.BrowserName,
                ExecutePrimary: () => OpenShellPath(url),
                BuildActions: () =>
                [
                    new("open", "Open in Browser", "\uE774", "Enter", false, () => OpenShellPath(url)),
                    new("copy", "Copy URL", "\uE8C8", "Ctrl+C", false, () => _clipboard.CopyText(url))
                ],
                Preview: new SpotlightPreview(bm.Title, $"{bm.BrowserName} · {bm.FolderName}", BodyText: url),
                AutoOpenPreview: false,
                QuickCopyText: url));
        }

        return list.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private IReadOnlyList<SpotlightResult> BuildWebBangResults(string rawQuery)
    {
        string trimmed = rawQuery[1..].Trim();
        int spaceIdx = trimmed.IndexOf(' ');
        string bangKey = spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
        string searchTerms = spaceIdx > 0 ? trimmed[(spaceIdx + 1)..].Trim() : string.Empty;

        var bangs = _settingsStore.Current.Spotlight.WebBangs;
        var results = new List<SpotlightResult>();

        foreach (var kv in bangs)
        {
            if (string.IsNullOrEmpty(bangKey) || kv.Key.StartsWith(bangKey, StringComparison.OrdinalIgnoreCase))
            {
                string template = kv.Value;
                string key = kv.Key;
                string url = string.IsNullOrEmpty(searchTerms)
                    ? template.Replace("{q}", string.Empty)
                    : template.Replace("{q}", Uri.EscapeDataString(searchTerms));

                results.Add(new SpotlightResult(
                    Id: $"bang:{key}",
                    Title: string.IsNullOrEmpty(searchTerms) ? $"!{key}" : $"Search !{key} for \"{searchTerms}\"",
                    Subtitle: url,
                    Kind: SpotlightItemKind.WebSearch,
                    Score: string.Equals(key, bangKey, StringComparison.OrdinalIgnoreCase) ? 2400 : 1200,
                    MatchedTitleIndices: Array.Empty<int>(),
                    IconGlyph: "\uE774",
                    IconSourcePath: null,
                    BadgeText: $"!{key}",
                    ExecutePrimary: () => OpenShellPath(url),
                    QuickCopyText: url));
            }
        }

        return results.OrderByDescending(r => r.Score).Take(8).ToList();
    }

    private static SpotlightResult? TryBuildDirectUrlResult(string q)
    {
        if (q.Contains(' ')) return null;
        bool looksLikeUrl = q.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            q.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                            (q.Contains('.') && q.Length >= 4 && !q.StartsWith('.') && !q.EndsWith('.') &&
                             (q.EndsWith(".com", StringComparison.OrdinalIgnoreCase) ||
                              q.EndsWith(".org", StringComparison.OrdinalIgnoreCase) ||
                              q.EndsWith(".io", StringComparison.OrdinalIgnoreCase) ||
                              q.EndsWith(".dev", StringComparison.OrdinalIgnoreCase) ||
                              q.EndsWith(".net", StringComparison.OrdinalIgnoreCase) ||
                              q.EndsWith(".ai", StringComparison.OrdinalIgnoreCase) ||
                              q.Contains('/')));
        if (!looksLikeUrl) return null;

        string url = q.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? q : $"https://{q}";
        return new SpotlightResult(
            Id: $"url:{url}",
            Title: $"Open {url}",
            Subtitle: "Open URL in default browser",
            Kind: SpotlightItemKind.WebSearch,
            Score: 1600,
            MatchedTitleIndices: Array.Empty<int>(),
            IconGlyph: "\uE774",
            IconSourcePath: null,
            BadgeText: "URL",
            ExecutePrimary: () => OpenShellPath(url),
            QuickCopyText: url);
    }

    private SpotlightResult BuildDefaultWebFallback(string q)
    {
        string template = _settingsStore.Current.Spotlight.WebBangs.TryGetValue("g", out var g)
            ? g
            : "https://www.google.com/search?q={q}";
        string url = template.Replace("{q}", Uri.EscapeDataString(q));
        return new SpotlightResult(
            Id: "web:fallback",
            Title: $"Search web for \"{q}\"",
            Subtitle: "Google Search",
            Kind: SpotlightItemKind.WebSearch,
            Score: -100,
            MatchedTitleIndices: Array.Empty<int>(),
            IconGlyph: "\uE774",
            IconSourcePath: null,
            BadgeText: "Web",
            ExecutePrimary: () => OpenShellPath(url),
            QuickCopyText: url);
    }

    private IReadOnlyList<SpotlightResult> BuildSystemAndSettingsResults(string q, int limit, bool onlySettings)
    {
        var items = new List<(string Id, string Title, string Sub, string Glyph, string Badge, Action Run)>();

        if (!onlySettings)
        {
            items.Add(("sys:verre-settings", "Verre Settings", "Open Verre configuration window", "\uE713", "Verre", _openSettings));
            items.Add(("sys:toggle-autotile", "Toggle Workspace Auto-Tiling", "Switch between Floating & BSP Auto-Tile (Alt+T)", "\uE80A", "Verre", () => _workspaces.ToggleAutoTiling()));
            items.Add(("sys:restore-ws", "Restore All Workspace Windows", "Uncloak all background workspace windows", "\uE777", "Verre", () => _workspaces.RestoreAllWindows()));
            items.Add(("sys:toggle-taskbar", "Toggle Native Windows Taskbar", "Hide or restore native Windows taskbar", "\uE7F4", "Verre", () => _taskbarGuard.ToggleNativeTaskbar()));
            items.Add(("sys:reload-settings", "Reload settings.json", "Hot-reload Verre settings from disk", "\uE72C", "Verre", () => _settingsStore.Reload()));
            items.Add(("sys:lock", "Lock PC", "Lock Windows workstation", "\uE72E", "System", () => _systemStatus.TriggerLock()));
            items.Add(("sys:sleep", "Sleep PC", "Suspend system to sleep", "\uE708", "System", () => _systemStatus.TriggerSleep()));
            items.Add(("sys:restart", "Restart PC", "Reboot Windows", "\uE777", "System", () => _systemStatus.TriggerRestartPrompt()));
            items.Add(("sys:recycle", "Empty Recycle Bin", "Permanently clear Windows Recycle Bin", "\uE74D", "System", EmptyRecycleBin));
        }

        (string Name, string Uri)[] winSettings =
        [
            ("Display Settings", "ms-settings:display"),
            ("Sound Settings", "ms-settings:sound"),
            ("Bluetooth & Devices", "ms-settings:bluetooth"),
            ("Wi-Fi & Network Settings", "ms-settings:network-wifi"),
            ("Installed Apps Settings", "ms-settings:appsfeatures"),
            ("Startup Apps Settings", "ms-settings:startupapps"),
            ("Storage Settings", "ms-settings:storagesense"),
            ("Power & Battery Settings", "ms-settings:powersleep"),
            ("Windows Update", "ms-settings:windowsupdate"),
            ("Personalization & Wallpaper", "ms-settings:personalization-background"),
            ("Privacy & Security", "ms-settings:privacy")
        ];

        foreach (var (name, uri) in winSettings)
            items.Add(($"winset:{uri}", name, uri, "\uE713", "Settings", () => OpenShellPath(uri)));

        var results = new List<SpotlightResult>();
        foreach (var item in items)
        {
            var m = FuzzyMatcher.Match(q, item.Title);
            if (!m.IsMatch) continue;
            results.Add(new SpotlightResult(
                item.Id,
                item.Title,
                item.Sub,
                item.Badge == "Settings" ? SpotlightItemKind.WindowsSetting : SpotlightItemKind.SystemCommand,
                m.Score + (onlySettings ? 520 : 280),
                m.MatchedIndices,
                item.Glyph,
                null,
                item.Badge,
                item.Run));
        }

        return results.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private void AddForgetRankingActionIfBoosted(List<SpotlightAction> actions, string itemId, string label)
    {
        if (_frecency.GetBoost(itemId) > 0)
        {
            actions.Add(new SpotlightAction(
                "forget",
                "Reset Ranking History",
                "\uE777",
                null,
                false,
                () =>
                {
                    _frecency.Remove(itemId);
                    _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE777", $"Reset ranking for {label}", DurationMs: 1000));
                }));
        }
    }

    private void PinAppToDock(string name, string exePath)
    {
        var settings = _settingsStore.Current;
        string id = Path.GetFileNameWithoutExtension(exePath).ToLowerInvariant();
        if (!settings.Dock.PinnedApps.Any(p => string.Equals(p.ExecutablePath, exePath, StringComparison.OrdinalIgnoreCase)))
        {
            settings.Dock.PinnedApps.Add(new PinnedAppEntry(id, name, exePath));
            _settingsStore.Save(settings);
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE718", $"Pinned {name} to Dock", DurationMs: 1100));
        }
    }

    private void KillProcess(int pid, bool entireTree, string name)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireTree);
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE711", $"Terminated {name}", DurationMs: 1100));
        }
        catch (Exception ex)
        {
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE783", $"Could not kill {name}: {ex.Message}", DurationMs: 1500));
        }
    }

    private void EnsureFxRatesLoadedAsync()
    {
        if (_fxFetchStarted) return;
        _fxFetchStarted = true;

        _ = Task.Run(async () =>
        {
            string cachePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Verre", "fx-cache.json");
            try
            {
                if (File.Exists(cachePath) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(cachePath)).TotalHours < 24)
                {
                    _liveUsdRates = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(cachePath));
                    return;
                }

                string json = await FxHttp.GetStringAsync("https://open.er-api.com/v6/latest/USD").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("rates", out var ratesEl))
                {
                    var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in ratesEl.EnumerateObject())
                    {
                        if (prop.Value.TryGetDouble(out double val))
                            dict[prop.Name] = val;
                    }
                    if (dict.Count > 10)
                    {
                        _liveUsdRates = dict;
                        File.WriteAllText(cachePath, JsonSerializer.Serialize(dict));
                    }
                }
            }
            catch { }
        });
    }

    private static bool IsInPriorityUserFolder(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath)) return false;
        foreach (string folder in PriorityUserFolders)
        {
            if (!string.IsNullOrWhiteSpace(folder) &&
                dirPath.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string ShortenPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;

        string clean = path;
        if (!string.IsNullOrEmpty(UserProfilePath) &&
            clean.StartsWith(UserProfilePath, StringComparison.OrdinalIgnoreCase))
        {
            clean = "~" + clean[UserProfilePath.Length..];
        }

        clean = clean.Replace('\\', '/');
        if (clean.Length <= 34) return clean;

        string[] parts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return clean;
        return $"{parts[0]}/…/{parts[^1]}";
    }

    private static int CountPathSeparators(string path)
    {
        int count = 0;
        foreach (char c in path)
            if (c is '\\' or '/') count++;
        return count;
    }

    private static void OpenShellPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    private static void RevealInExplorer(string path)
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); } catch { }
    }

    private static void OpenInTerminal(string folder)
    {
        try
        {
            Process.Start(new ProcessStartInfo("wt.exe", $"-d \"{folder}\"") { UseShellExecute = true });
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo("powershell.exe") { WorkingDirectory = folder, UseShellExecute = true }); } catch { }
        }
    }

    private static void RunShellCommand(string command, bool asAdmin)
    {
        try
        {
            var psi = new ProcessStartInfo("powershell.exe", $"-NoExit -Command \"{command.Replace("\"", "\\\"")}\"")
            {
                UseShellExecute = true
            };
            if (asAdmin) psi.Verb = "runas";
            Process.Start(psi);
        }
        catch { }
    }

    private static void EmptyRecycleBin()
    {
        try
        {
            Process.Start(new ProcessStartInfo("powershell.exe", "-NoProfile -WindowStyle Hidden -Command \"Clear-RecycleBin -Force -ErrorAction SilentlyContinue\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch { }
    }

    private static byte[]? SafeReadBytes(string path)
    {
        try { return File.ReadAllBytes(path); } catch { return null; }
    }

    private static string FormatFileSize(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
        >= 1024L * 1024 => $"{bytes / (1024.0 * 1024):0.##} MB",
        >= 1024L => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes} B"
    };

    private static string FormatRelativeTime(DateTimeOffset utc)
    {
        var diff = DateTimeOffset.UtcNow - utc;
        if (diff.TotalSeconds < 60) return "just now";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes}m ago";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
        return $"{(int)diff.TotalDays}d ago";
    }
}
