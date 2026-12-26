using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Notifications;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace Cove.Win32.Notifications;

/// <summary>
/// 100% offline Windows notification monitor for 2FA / OTP codes.
/// Uses WinRT UserNotificationListener when access is granted, and falls back seamlessly
/// to an event-driven FileSystemWatcher on the local Windows notification WAL file
/// (zero polling, 0% CPU at rest, strictly read-only) so unpackaged desktop builds also work.
/// </summary>
public sealed partial class WindowsNotificationOtpService : IOtpNotificationService
{
    private const int DedupeWindowSeconds = 90;
    private const int WalScanMaxBytes = 256 * 1024;

    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, DateTimeOffset> _recentCodes = new(StringComparer.Ordinal);
    private readonly HashSet<uint> _seenWinRtIds = new();

    private UserNotificationListener? _winRtListener;
    private FileSystemWatcher? _walWatcher;
    private Timer? _walDebounceTimer;
    private string? _walPath;
    private long _lastWalLength;
    private OtpNotification? _activeOtp;
    private bool _started;
    private volatile bool _disposed;

    public OtpNotification? ActiveOtp
    {
        get { lock (_sync) return _activeOtp; }
    }

    public event EventHandler<OtpNotification?>? ActiveOtpChanged;

    [GeneratedRegex(@"<toast\b[^>]*>.*?</toast>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ToastXmlRegex();

    [GeneratedRegex(@"<text\b[^>]*>(.*?)</text>", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TextTagRegex();

    public WindowsNotificationOtpService(ISettingsStore settingsStore, IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        if (_started || _disposed) return;
        _started = true;

        bool winRtActive = await TryStartWinRtListenerAsync(ct).ConfigureAwait(false);
        if (!winRtActive && !_disposed)
        {
            StartLocalWalFallbackWatcher();
        }
    }

    public void DismissActive()
    {
        bool changed = false;
        lock (_sync)
        {
            if (_activeOtp is not null)
            {
                _activeOtp = null;
                changed = true;
            }
        }
        if (changed)
            ActiveOtpChanged?.Invoke(this, null);
    }

    public void InspectNotification(string sourceApp, string title, string body)
    {
        if (_disposed || !_settingsStore.Current.Notch.EnableOtpDetection)
            return;

        var extracted = OtpCodeExtractor.TryExtract(title, body);
        if (extracted is null)
            return;

        string cleanApp = string.IsNullOrWhiteSpace(sourceApp) ? "Notification" : sourceApp.Trim();
        var now = DateTimeOffset.UtcNow;
        string dedupeKey = $"{extracted.RawCode}|{cleanApp}";

        lock (_sync)
        {
            // Prune stale dedupe entries
            if (_recentCodes.Count > 32)
            {
                var expired = _recentCodes
                    .Where(kv => (now - kv.Value).TotalSeconds > DedupeWindowSeconds)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (string k in expired)
                    _recentCodes.Remove(k);
            }

            if (_recentCodes.TryGetValue(dedupeKey, out var lastSeen) &&
                (now - lastSeen).TotalSeconds < DedupeWindowSeconds)
            {
                return;
            }

            _recentCodes[dedupeKey] = now;
            string preview = string.IsNullOrWhiteSpace(title) ? body : title;
            if (preview.Length > 80) preview = preview[..77] + "…";

            _activeOtp = new OtpNotification(
                extracted.RawCode,
                extracted.DisplayCode,
                cleanApp,
                preview,
                now);
        }

        _logger.Info(nameof(WindowsNotificationOtpService), $"Detected offline OTP code from {cleanApp}.");
        ActiveOtpChanged?.Invoke(this, _activeOtp);
    }

    private async Task<bool> TryStartWinRtListenerAsync(CancellationToken ct)
    {
        try
        {
            var listener = UserNotificationListener.Current;
            if (listener is null)
                return false;

            var access = await listener.RequestAccessAsync().AsTask(ct).ConfigureAwait(false);
            if (access != UserNotificationListenerAccessStatus.Allowed)
                return false;

            // Seed existing notification IDs so historical toasts don't trigger on startup
            var existing = await listener.GetNotificationsAsync(NotificationKinds.Toast).AsTask(ct).ConfigureAwait(false);
            lock (_sync)
            {
                foreach (var n in existing)
                    _seenWinRtIds.Add(n.Id);
            }

            listener.NotificationChanged += OnWinRtNotificationChanged;
            _winRtListener = listener;
            _logger.Info(nameof(WindowsNotificationOtpService), "WinRT UserNotificationListener active for offline 2FA detection.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Info(nameof(WindowsNotificationOtpService), $"WinRT UserNotificationListener unavailable ({ex.GetType().Name}); using local WAL fallback.");
            return false;
        }
    }

    private void OnWinRtNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (_disposed || args.ChangeKind != UserNotificationChangedKind.Added)
            return;

        uint notifId = args.UserNotificationId;
        lock (_sync)
        {
            if (!_seenWinRtIds.Add(notifId))
                return;
            if (_seenWinRtIds.Count > 512)
                _seenWinRtIds.Clear();
        }

        _ = Task.Run(() =>
        {
            try
            {
                var notif = sender.GetNotification(notifId);
                if (notif is null) return;

                string appName = notif.AppInfo?.DisplayInfo?.DisplayName ?? "Notification";
                var binding = notif.Notification?.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (binding is null) return;

                var texts = binding.GetTextElements();
                string title = texts.Count > 0 ? texts[0].Text : string.Empty;
                var bodyBuilder = new StringBuilder();
                for (int i = 1; i < texts.Count; i++)
                {
                    if (i > 1) bodyBuilder.Append(' ');
                    bodyBuilder.Append(texts[i].Text);
                }

                InspectNotification(appName, title, bodyBuilder.ToString());
            }
            catch
            {
                // Ignore transient notification dismissal races.
            }
        });
    }

    private void StartLocalWalFallbackWatcher()
    {
        try
        {
            string notifDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Notifications");

            if (!Directory.Exists(notifDir))
                return;

            _walPath = Path.Combine(notifDir, "wpndatabase.db-wal");
            if (File.Exists(_walPath))
            {
                try { _lastWalLength = new FileInfo(_walPath).Length; }
                catch { _lastWalLength = 0; }
            }

            _walDebounceTimer = new Timer(_ => ScanWalTail(), null, Timeout.Infinite, Timeout.Infinite);
            _walWatcher = new FileSystemWatcher(notifDir, "wpndatabase.db*")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _walWatcher.Changed += OnWalChanged;
            _walWatcher.Created += OnWalChanged;

            _logger.Info(nameof(WindowsNotificationOtpService), "Local WPN WAL watcher active for offline 2FA detection.");
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(WindowsNotificationOtpService), $"Local WPN WAL watcher could not start: {ex.Message}");
        }
    }

    private void OnWalChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed || !_settingsStore.Current.Notch.EnableOtpDetection)
            return;

        try { _walDebounceTimer?.Change(180, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void ScanWalTail()
    {
        if (_disposed || string.IsNullOrEmpty(_walPath) || !File.Exists(_walPath))
            return;

        try
        {
            using var fs = new FileStream(_walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long len = fs.Length;
            if (len <= 0)
            {
                _lastWalLength = 0;
                return;
            }

            // WAL checkpointed/reset -> scan tail cleanly
            long start = len > _lastWalLength ? _lastWalLength : Math.Max(0, len - 32 * 1024);
            long toRead = Math.Min(WalScanMaxBytes, len - start);
            if (toRead <= 0)
            {
                _lastWalLength = len;
                return;
            }

            if (len - start > WalScanMaxBytes)
                start = len - WalScanMaxBytes;

            fs.Seek(start, SeekOrigin.Begin);
            byte[] buf = new byte[toRead];
            int read = fs.Read(buf, 0, buf.Length);
            _lastWalLength = len;
            if (read <= 0)
                return;

            string text = Encoding.UTF8.GetString(buf, 0, read);
            var matches = ToastXmlRegex().Matches(text);
            if (matches.Count == 0)
                return;

            // Inspect only the most recent toast payloads written in this delta
            int firstIdx = Math.Max(0, matches.Count - 4);
            for (int i = firstIdx; i < matches.Count; i++)
            {
                string xml = matches[i].Value;
                var textTags = TextTagRegex().Matches(xml);
                if (textTags.Count == 0) continue;

                string title = WebUtility.HtmlDecode(textTags[0].Groups[1].Value).Trim();
                var sb = new StringBuilder();
                for (int t = 1; t < textTags.Count; t++)
                {
                    if (t > 1) sb.Append(' ');
                    sb.Append(WebUtility.HtmlDecode(textTags[t].Groups[1].Value).Trim());
                }

                string sourceApp = GuessSourceFromToastXml(xml, title);
                InspectNotification(sourceApp, title, sb.ToString());
            }
        }
        catch
        {
            // Non-critical best-effort WAL read.
        }
    }

    private static string GuessSourceFromToastXml(string xml, string title)
    {
        // Many apps put their name in the first line or attribution element
        if (!string.IsNullOrWhiteSpace(title) && title.Length <= 28 && !title.Any(char.IsDigit))
            return title;

        int attrIdx = xml.IndexOf("placement=\"attribution\"", StringComparison.OrdinalIgnoreCase);
        if (attrIdx >= 0)
        {
            int gt = xml.IndexOf('>', attrIdx);
            int end = gt >= 0 ? xml.IndexOf("</text>", gt, StringComparison.OrdinalIgnoreCase) : -1;
            if (gt >= 0 && end > gt)
            {
                string attr = WebUtility.HtmlDecode(xml[(gt + 1)..end]).Trim();
                if (!string.IsNullOrWhiteSpace(attr) && attr.Length <= 32)
                    return attr;
            }
        }

        return "Login Code";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_winRtListener is not null)
        {
            try { _winRtListener.NotificationChanged -= OnWinRtNotificationChanged; } catch { }
            _winRtListener = null;
        }

        if (_walWatcher is not null)
        {
            _walWatcher.EnableRaisingEvents = false;
            _walWatcher.Changed -= OnWalChanged;
            _walWatcher.Created -= OnWalChanged;
            _walWatcher.Dispose();
            _walWatcher = null;
        }

        _walDebounceTimer?.Dispose();
        _walDebounceTimer = null;
    }
}
