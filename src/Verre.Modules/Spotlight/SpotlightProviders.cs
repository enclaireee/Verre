using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Spotlight;

namespace Verre.Modules.Spotlight;

/// <summary>
/// Aggregates all 9 Verre Spotlight providers (Inline Tools, Installed Apps, Everything Files,
/// Clipboard &amp; Snippets, Shell Runner, Process Killer, Bookmarks, Web Bangs/URLs, System &amp; Settings)
/// with parallel async fan-out, cancellation, and frecency ranking.
/// </summary>
public sealed class SpotlightSearchCoordinator
{
    private static readonly HttpClient FxHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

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

    public async Task<IReadOnlyList<SpotlightResult>> SearchAsync(string rawQuery, CancellationToken ct)
    {
        string q = (rawQuery ?? string.Empty).Trim();
        var cfg = _settingsStore.Current.Spotlight;
        int maxResults = Math.Clamp(cfg.MaxResults, 4, 14);

        if (string.IsNullOrEmpty(q))
            return BuildEmptyQuerySuggestions(maxResults);

        // Explicit prefix scopes for laser-fast zero-noise workflows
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
            return await BuildEverythingResultsAsync(q[2..].Trim(), maxResults, explicitFileScope: true, ct).ConfigureAwait(false);

        if (q.StartsWith('!'))
            return BuildWebBangResults(q);

        // Parallel fan-out across default providers
        var everythingTask = cfg.EnableEverythingIpc && q.Length >= 2
            ? BuildEverythingResultsAsync(q, Math.Min(6, maxResults), explicitFileScope: false, ct)
            : Task.FromResult<IReadOnlyList<SpotlightResult>>(Array.Empty<SpotlightResult>());

        var combined = new List<SpotlightResult>(24);

        // 1. Inline Math / Units / Currency / Color / Dev tools (hero priority)
        if (BuildInlineToolResult(q) is { } inlineHit)
            combined.Add(inlineHit);

        // 2. Installed Apps
        combined.AddRange(BuildAppResults(q, maxResults));

        // 3. System Commands & Windows Settings
        combined.AddRange(BuildSystemAndSettingsResults(q, 5, onlySettings: false));

        // 4. Snippets & Pinned Clipboard
        combined.AddRange(BuildSnippetResults(q, 3));
        if (q.Length >= 3)
            combined.AddRange(BuildClipboardResults(q, 3, forcePrefix: false));

        // 5. Bookmarks (3+ chars)
        if (cfg.EnableBookmarks && q.Length >= 3)
            combined.AddRange(BuildBookmarkResults(q, 4));

        // 6. Direct URL
        if (TryBuildDirectUrlResult(q) is { } urlHit)
            combined.Add(urlHit);

        // 7. Everything Live Files
        var fileHits = await everythingTask.ConfigureAwait(false);
        if (ct.IsCancellationRequested)
            return Array.Empty<SpotlightResult>();

        combined.AddRange(fileHits);

        // Apply Frecency boost & sort
        bool useFrecency = cfg.EnableFrecency;
        var ranked = combined
            .Select(item =>
            {
                int boost = useFrecency ? _frecency.GetBoost(item.Id, q) : 0;
                return boost > 0 ? item with { Score = item.Score + boost } : item;
            })
            .OrderByDescending(r => r.Score)
            .Take(maxResults)
            .ToList();

        // Always offer a discreet bottom web search fallback when results are sparse or query is text
        if (ranked.Count < maxResults)
            ranked.Add(BuildDefaultWebFallback(q));

        return ranked;
    }

    private IReadOnlyList<SpotlightResult> BuildEmptyQuerySuggestions(int maxResults)
    {
        // Show top frecency-ranked apps so opening Spotlight immediately surfaces your favorite apps!
        var apps = _apps.GetApps();
        return apps
            .Select(a => (App: a, Boost: _frecency.GetBoost(a.Id)))
            .Where(x => x.Boost > 0)
            .OrderByDescending(x => x.Boost)
            .Take(Math.Min(6, maxResults))
            .Select(x => CreateAppResult(x.App, x.Boost, Array.Empty<int>()))
            .ToList();
    }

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

        return new SpotlightResult(
            Id: $"inline:{eval.Kind}:{q}",
            Title: eval.PrimaryValue,
            Subtitle: eval.Subtitle,
            Kind: eval.Kind,
            Score: 2600,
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
            AccentHex: eval.ColorHex);
    }

    private IReadOnlyList<SpotlightResult> BuildAppResults(string q, int limit)
    {
        var list = new List<SpotlightResult>();
        foreach (var app in _apps.GetApps())
        {
            var m = FuzzyMatcher.Match(q, app.Name);
            if (!m.IsMatch) continue;
            list.Add(CreateAppResult(app, m.Score + 260, m.MatchedIndices));
        }

        return list.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private SpotlightResult CreateAppResult(InstalledAppEntry app, int score, int[] matchedIndices)
    {
        string subtitle = app.IsUwpApp
            ? "Windows App"
            : (!string.IsNullOrWhiteSpace(app.IconPath) ? app.IconPath : app.LaunchTarget);

        var preview = new SpotlightPreview(
            Title: app.Name,
            Subtitle: app.IsUwpApp ? "Windows Store / MSIX Application" : "Desktop Application",
            FilePath: app.IsUwpApp ? null : (app.IconPath ?? app.LaunchTarget),
            Metadata:
            [
                new("Target", app.LaunchTarget),
                new("Type", app.IsUwpApp ? "UWP / MSIX" : "Win32 / Desktop")
            ]);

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
                    string targetPath = app.IconPath ?? app.LaunchTarget;
                    actions.Add(new("reveal", "Open Containing Folder", "\uE8DA", null, false, () => RevealInExplorer(targetPath)));
                    actions.Add(new("copypath", "Copy Executable Path", "\uE8C8", null, false, () => _clipboard.CopyText(targetPath)));
                    actions.Add(new("pindock", "Pin to Verre Dock", "\uE718", null, false, () => PinAppToDock(app.Name, targetPath)));
                }
                return actions;
            },
            Preview: preview);
    }

    private async Task<IReadOnlyList<SpotlightResult>> BuildEverythingResultsAsync(string q, int limit, bool explicitFileScope, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q)) return Array.Empty<SpotlightResult>();

        // Filter out noisy OS internals (WinSxS, servicing, temp, node_modules) during default search
        // while keeping full unfiltered access when the user explicitly prefixes with "f "
        string everythingQuery = explicitFileScope
            ? q
            : $"{q} !C:\\Windows\\WinSxS\\ !C:\\Windows\\servicing\\ !\\AppData\\Local\\Temp\\ !\\node_modules\\ !\\.git\\";

        var hits = await _everything.SearchAsync(everythingQuery, Math.Min(24, limit * 3), ct).ConfigureAwait(false);
        if (hits.Count == 0) return Array.Empty<SpotlightResult>();

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var results = new List<SpotlightResult>(hits.Count);
        foreach (var hit in hits)
        {
            var m = FuzzyMatcher.Match(q, hit.FileName);
            int score = m.IsMatch ? (m.Score + 120) : 180;
            if (hit.DirectoryPath.StartsWith(userProfile, StringComparison.OrdinalIgnoreCase))
                score += 180;
            if (hit.FileName.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                score += 160;
            if (hit.IsFolder) score += 20;

            string fullPath = hit.FullPath;
            bool isFolder = hit.IsFolder;
            string ext = Path.GetExtension(hit.FileName).ToLowerInvariant();

            results.Add(new SpotlightResult(
                Id: $"file:{fullPath.ToLowerInvariant()}",
                Title: hit.FileName,
                Subtitle: hit.DirectoryPath,
                Kind: isFolder ? SpotlightItemKind.Folder : SpotlightItemKind.File,
                Score: score,
                MatchedTitleIndices: m.IsMatch ? m.MatchedIndices : Array.Empty<int>(),
                IconGlyph: isFolder ? "\uE8B7" : "\uE8A5",
                IconSourcePath: isFolder ? null : fullPath,
                BadgeText: isFolder ? "Folder" : (string.IsNullOrEmpty(ext) ? "File" : ext.TrimStart('.').ToUpperInvariant()),
                ExecutePrimary: () => OpenShellPath(fullPath),
                BuildActions: () => BuildFileActions(fullPath, isFolder),
                Preview: BuildLazyFilePreview(hit)));
        }

        return results.OrderByDescending(r => r.Score).Take(limit).ToList();
    }

    private IReadOnlyList<SpotlightAction> BuildFileActions(string fullPath, bool isFolder)
    {
        string folder = isFolder ? fullPath : (Path.GetDirectoryName(fullPath) ?? fullPath);
        return
        [
            new("open", isFolder ? "Open Folder" : "Open File", "\uE8E5", "Enter", false, () => OpenShellPath(fullPath)),
            new("reveal", "Show in File Explorer", "\uE8DA", null, false, () => RevealInExplorer(fullPath)),
            new("terminal", "Open Folder in Terminal", "\uE756", null, false, () => OpenInTerminal(folder)),
            new("copypath", "Copy Full Path", "\uE8C8", "Ctrl+C", false, () =>
            {
                _clipboard.CopyText(fullPath);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Copied path", DurationMs: 900));
            })
        ];
    }

    private static SpotlightPreview BuildLazyFilePreview(EverythingFileHit hit)
    {
        var meta = new List<KeyValuePair<string, string>>
        {
            new("Folder", hit.DirectoryPath)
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

                string ext = fi.Extension.ToLowerInvariant();
                if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp" && fi.Length <= 8 * 1024 * 1024)
                {
                    imgBytes = File.ReadAllBytes(hit.FullPath);
                }
                else if (ext is ".txt" or ".md" or ".json" or ".cs" or ".py" or ".js" or ".ts" or ".yaml" or ".yml" or ".xml" or ".csv" or ".log" or ".ini" && fi.Length <= 256 * 1024)
                {
                    using var sr = new StreamReader(hit.FullPath);
                    char[] buf = new char[1400];
                    int read = sr.Read(buf, 0, buf.Length);
                    bodyText = new string(buf, 0, read);
                }
            }
        }
        catch { }

        return new SpotlightPreview(
            Title: hit.FileName,
            Subtitle: hit.IsFolder ? "Directory" : Path.GetExtension(hit.FileName).ToUpperInvariant().TrimStart('.'),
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
            if (!forcePrefix && !entry.IsPinned && m.Score < 350) continue;

            byte[]? img = entry.Kind == ClipboardContentKind.Image && !string.IsNullOrEmpty(entry.ImagePath) && File.Exists(entry.ImagePath)
                ? SafeReadBytes(entry.ImagePath)
                : null;

            results.Add(new SpotlightResult(
                Id: $"cb:{entry.Id}",
                Title: entry.PreviewText,
                Subtitle: $"{entry.Kind} · {entry.SourceApp ?? "Clipboard"} · {FormatRelativeTime(entry.CapturedAtUtc)}",
                Kind: SpotlightItemKind.Clipboard,
                Score: forcePrefix ? (900 + m.Score) : (m.Score + (entry.IsPinned ? 140 : 0)),
                MatchedTitleIndices: m.MatchedIndices,
                IconGlyph: entry.Kind == ClipboardContentKind.Image ? "\uEB9F" : "\uE77F",
                IconSourcePath: null,
                BadgeText: entry.IsPinned ? "Pinned" : "Clip",
                ExecutePrimary: () => _clipboard.PasteEntry(entry),
                BuildActions: () =>
                [
                    new("paste", "Paste into Active App", "\uE77F", "Enter", false, () => _clipboard.PasteEntry(entry)),
                    new("plain", "Paste as Plain Text", "\uE8E9", "Shift+Enter", false, () => _clipboard.PasteEntry(entry, plainTextOnly: true)),
                    new("pin", entry.IsPinned ? "Unpin Clip" : "Pin Clip", "\uE718", null, false, () => _clipboard.TogglePin(entry.Id)),
                    new("del", "Delete Clip", "\uE74D", null, true, () => _clipboard.DeleteEntry(entry.Id))
                ],
                Preview: new SpotlightPreview(
                    Title: entry.SourceApp ?? "Clipboard Entry",
                    Subtitle: entry.CapturedAtUtc.ToLocalTime().ToString("ddd HH:mm:ss"),
                    BodyText: entry.FullText,
                    ImageBytes: img)));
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
            list.Add(new SpotlightResult(
                Id: $"snip:{snip.Id}",
                Title: $"{snip.Title} ({snip.Keyword})",
                Subtitle: expanded,
                Kind: SpotlightItemKind.Snippet,
                Score: score,
                MatchedTitleIndices: mt.IsMatch ? mt.MatchedIndices : Array.Empty<int>(),
                IconGlyph: "\uE943",
                IconSourcePath: null,
                BadgeText: "Snippet",
                ExecutePrimary: () => _clipboard.PasteTextDirectly(_snippets.ExpandTokens(snip.Content)),
                Preview: new SpotlightPreview(snip.Title, snip.Keyword, BodyText: expanded)));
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
                    "Type a PowerShell / Terminal command…",
                    "Example: > ipconfig /all  or  > winget upgrade",
                    SpotlightItemKind.Shell, 1000, Array.Empty<int>(), "\uE756", null, "Shell",
                    () => OpenInTerminal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)))
            ];
        }

        return
        [
            new SpotlightResult(
                $"shell:{cmd}",
                cmd,
                "Run in Windows Terminal (PowerShell) · Shift+Enter for Admin",
                SpotlightItemKind.Shell, 2400, Array.Empty<int>(), "\uE756", null, "Shell",
                () => RunShellCommand(cmd, asAdmin: false),
                BuildActions: () =>
                [
                    new("run", "Run in Terminal", "\uE756", "Enter", false, () => RunShellCommand(cmd, false)),
                    new("admin", "Run as Administrator", "\uE7EF", "Shift+Enter", false, () => RunShellCommand(cmd, true)),
                    new("copy", "Copy Command", "\uE8C8", null, false, () => _clipboard.CopyText(cmd))
                ],
                Preview: new SpotlightPreview("PowerShell Command", "Runs interactively in Terminal", BodyText: cmd))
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
                    Title: name,
                    Subtitle: $"PID {pid} · {memMb} MB" + (string.IsNullOrWhiteSpace(title) ? "" : $" · {title}"),
                    Kind: SpotlightItemKind.Process,
                    Score: (string.IsNullOrWhiteSpace(filter) ? (int)Math.Min(1200, memMb) : m.Score + 500),
                    MatchedTitleIndices: m.MatchedIndices,
                    IconGlyph: "\uE711",
                    IconSourcePath: exePath,
                    BadgeText: $"{memMb} MB",
                    ExecutePrimary: () => KillProcess(pid, entireTree: false, name),
                    BuildActions: () =>
                    [
                        new("kill", $"Terminate {name}", "\uE711", "Enter", true, () => KillProcess(pid, false, name)),
                        new("killtree", $"Force Kill Process Tree ({name})", "\uEA39", "Shift+Enter", true, () => KillProcess(pid, true, name)),
                        new("copypid", $"Copy PID ({pid})", "\uE8C8", null, false, () => _clipboard.CopyText(pid.ToString()))
                    ]));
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
            if (!m.IsMatch)
                m = FuzzyMatcher.Match(q, bm.Url);
            if (!m.IsMatch) continue;

            string url = bm.Url;
            list.Add(new SpotlightResult(
                Id: bm.Id,
                Title: bm.Title,
                Subtitle: $"{bm.BrowserName} · {bm.Url}",
                Kind: SpotlightItemKind.Bookmark,
                Score: m.Score + 90,
                MatchedTitleIndices: m.MatchedIndices,
                IconGlyph: "\uE734",
                IconSourcePath: null,
                BadgeText: bm.BrowserName,
                ExecutePrimary: () => OpenShellPath(url),
                BuildActions: () =>
                [
                    new("open", "Open in Browser", "\uE774", "Enter", false, () => OpenShellPath(url)),
                    new("copy", "Copy URL", "\uE8C8", null, false, () => _clipboard.CopyText(url))
                ],
                Preview: new SpotlightPreview(bm.Title, $"{bm.BrowserName} · {bm.FolderName}", BodyText: url)));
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
                    Title: string.IsNullOrEmpty(searchTerms) ? $"!{key} — Web Search" : $"Search !{key} for \"{searchTerms}\"",
                    Subtitle: url,
                    Kind: SpotlightItemKind.WebSearch,
                    Score: string.Equals(key, bangKey, StringComparison.OrdinalIgnoreCase) ? 2400 : 1200,
                    MatchedTitleIndices: Array.Empty<int>(),
                    IconGlyph: "\uE774",
                    IconSourcePath: null,
                    BadgeText: $"!{key}",
                    ExecutePrimary: () => OpenShellPath(url)));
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
            Score: 1400,
            MatchedTitleIndices: Array.Empty<int>(),
            IconGlyph: "\uE774",
            IconSourcePath: null,
            BadgeText: "URL",
            ExecutePrimary: () => OpenShellPath(url));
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
            Subtitle: "Google Search · Tip: use !yt, !gh, !wiki, > shell, kill, cb, ;snippet",
            Kind: SpotlightItemKind.WebSearch,
            Score: -100,
            MatchedTitleIndices: Array.Empty<int>(),
            IconGlyph: "\uE774",
            IconSourcePath: null,
            BadgeText: "Web",
            ExecutePrimary: () => OpenShellPath(url));
    }

    private IReadOnlyList<SpotlightResult> BuildSystemAndSettingsResults(string q, int limit, bool onlySettings)
    {
        var items = new List<(string Id, string Title, string Sub, string Glyph, string Badge, Action Run)>();

        if (!onlySettings)
        {
            items.Add(("sys:verre-settings", "Verre Settings", "Open Verre configuration window", "\uE713", "Verre", _openSettings));
            items.Add(("sys:toggle-autotile", "Toggle Workspace Auto-Tiling", "Switch active workspace between Floating & BSP Auto-Tile (Alt+T)", "\uE80A", "Verre", () => _workspaces.ToggleAutoTiling()));
            items.Add(("sys:restore-ws", "Restore All Workspace Windows", "Uncloak all background workspace windows immediately", "\uE777", "Verre", () => _workspaces.RestoreAllWindows()));
            items.Add(("sys:toggle-taskbar", "Toggle Native Windows Taskbar", "Hide or restore the native Windows taskbar (Ctrl+Alt+Shift+T)", "\uE7F4", "Verre", () => _taskbarGuard.ToggleNativeTaskbar()));
            items.Add(("sys:reload-settings", "Reload settings.json", "Hot-reload Verre settings from disk", "\uE72C", "Verre", () => _settingsStore.Reload()));
            items.Add(("sys:lock", "Lock PC", "Lock Windows workstation", "\uE72E", "System", () => _systemStatus.TriggerLock()));
            items.Add(("sys:sleep", "Sleep PC", "Suspend system to sleep", "\uE708", "System", () => _systemStatus.TriggerSleep()));
            items.Add(("sys:restart", "Restart PC", "Reboot Windows", "\uE777", "System", () => _systemStatus.TriggerRestartPrompt()));
            items.Add(("sys:recycle", "Empty Recycle Bin", "Permanently clear Windows Recycle Bin", "\uE74D", "System", EmptyRecycleBin));
        }

        // Deep Windows 11 Settings pages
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
            ("Privacy & Security", "ms-settings:privacy"),
            ("Task Manager", "taskmgr.exe")
        ];

        foreach (var (name, uri) in winSettings)
            items.Add(($"winset:{uri}", name, uri, "\uE713", "Settings", () => OpenShellPath(uri)));

        var results = new List<SpotlightResult>();
        foreach (var item in items)
        {
            var m = FuzzyMatcher.Match(q, item.Title);
            if (!m.IsMatch) continue;
            results.Add(new SpotlightResult(
                item.Id, item.Title, item.Sub,
                item.Badge == "Settings" ? SpotlightItemKind.WindowsSetting : SpotlightItemKind.SystemCommand,
                m.Score + (onlySettings ? 500 : 140),
                m.MatchedIndices,
                item.Glyph, null, item.Badge, item.Run));
        }

        return results.OrderByDescending(r => r.Score).Take(limit).ToList();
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
