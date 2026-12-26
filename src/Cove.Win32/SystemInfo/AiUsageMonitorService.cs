using Cove.Core.AiUsage;
using Cove.Core.Config;
using Cove.Core.Contracts;

namespace Cove.Win32.SystemInfo;

/// <summary>
/// Read-only local AI plan-limit monitor (Claude Code, T3 Code local caches, Cove ai-usage folder,
/// and optional user-supplied JSON files or https:// endpoints).
/// Stays completely dormant (0% CPU, zero disk/network I/O) unless AiUsage.Enabled is true.
/// </summary>
public sealed class AiUsageMonitorService : IAiUsageService
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly ISettingsStore _settingsStore;
    private readonly IShellLogger _logger;
    private readonly object _sync = new();
    private readonly Timer _pollTimer;
    private IReadOnlyList<AiUsageAccount> _accounts = Array.Empty<AiUsageAccount>();
    private int _inFlight;
    private volatile bool _disposed;

    public string LocalDropDirectory { get; }

    public IReadOnlyList<AiUsageAccount> Accounts
    {
        get { lock (_sync) return _accounts; }
    }

    public event EventHandler? Updated;

    public AiUsageMonitorService(ISettingsStore settingsStore, IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _logger = logger;

        LocalDropDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Cove",
            "ai-usage");

        _pollTimer = new Timer(_ => _ = RefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
        _settingsStore.SettingsChanged += OnSettingsChanged;
        SyncTimerState();
    }

    private void OnSettingsChanged(object? sender, ShellSettings e)
    {
        if (_disposed) return;
        SyncTimerState();
        if (IsActive(e))
            _ = RefreshAsync();
    }

    private static bool IsActive(ShellSettings s) =>
        s.AiUsage.Enabled || s.IsWidgetEnabled("ai-usage");

    private void SyncTimerState()
    {
        bool active = !_disposed && IsActive(_settingsStore.Current);
        try
        {
            if (active)
                _pollTimer.Change(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(3));
            else
                _pollTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        catch (ObjectDisposedException) { }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_disposed || !IsActive(_settingsStore.Current))
            return;
        if (Interlocked.Exchange(ref _inFlight, 1) != 0)
            return;

        try
        {
            var nowUtc = DateTimeOffset.UtcNow;
            var collected = new List<AiUsageAccount>();
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // 1. Local Cove drop folder (%APPDATA%\Cove\ai-usage\*.json)
            if (Directory.Exists(LocalDropDirectory))
            {
                foreach (string file in Directory.GetFiles(LocalDropDirectory, "*.json"))
                    TryReadLocalFile(file, Path.GetFileNameWithoutExtension(file), nowUtc, collected);
            }

            // 2. Claude Code local usage file (if written by status line)
            string claudeLocal = Path.Combine(userProfile, ".claude", "usage.json");
            TryReadLocalFile(claudeLocal, "Claude", nowUtc, collected);

            // 3. T3 Code local caches (~/.t3/caches/*.json)
            string t3CacheDir = Path.Combine(userProfile, ".t3", "caches");
            if (Directory.Exists(t3CacheDir))
            {
                foreach (string file in Directory.GetFiles(t3CacheDir, "*.json").Take(8))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if ((DateTime.UtcNow - fi.LastWriteTimeUtc).TotalDays > 2) continue;
                        TryReadLocalFile(file, "T3 Code", nowUtc, collected);
                    }
                    catch { }
                }
            }

            // 4. User-configured custom JSON files or https:// endpoints
            foreach (string rawSource in _settingsStore.Current.AiUsage.CustomSources)
            {
                if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(rawSource))
                    continue;

                string src = rawSource.Trim();
                if (src.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, src);
                        req.Headers.UserAgent.ParseAdd("CoveShell/2.3");
                        using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
                        if (resp.IsSuccessStatusCode)
                        {
                            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                            collected.AddRange(AiUsageParser.ParseJson(body, "Custom", nowUtc));
                        }
                    }
                    catch { }
                }
                else
                {
                    TryReadLocalFile(src, Path.GetFileNameWithoutExtension(src), nowUtc, collected);
                }
            }

            lock (_sync)
                _accounts = collected;

            Updated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(AiUsageMonitorService), $"AI usage refresh failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _inFlight, 0);
        }
    }

    private static void TryReadLocalFile(string path, string provider, DateTimeOffset nowUtc, List<AiUsageAccount> target)
    {
        try
        {
            if (!File.Exists(path)) return;
            var fi = new FileInfo(path);
            if (fi.Length <= 0 || fi.Length > 512 * 1024) return;
            string json = File.ReadAllText(path);
            target.AddRange(AiUsageParser.ParseJson(json, provider, nowUtc));
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        _pollTimer.Dispose();
    }
}
