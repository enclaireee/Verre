using System.Diagnostics;
using System.Security.Cryptography;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Updates;

namespace Cove.Win32.Updates;

/// <summary>
/// Safe GitHub Releases checker and atomic self-updater with SHA-256 verification,
/// pre-swap --version smoke check, and --handover automatic rollback on startup failure.
/// </summary>
public sealed class AppUpdateService : IAppUpdateService
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(25) };

    private readonly ISettingsStore _settingsStore;
    private readonly IOsdBus _osd;
    private readonly IShellLogger _logger;
    private readonly Timer _checkTimer;
    private int _checkInFlight;
    private int _applyInFlight;
    private string? _lastNotifiedVersion;
    private volatile bool _disposed;

    public string CurrentVersion => GitHubReleaseParser.CurrentAppVersion;
    public bool IsTryMode { get; }
    public UpdateStatusState State { get; private set; } = UpdateStatusState.Idle;
    public AppReleaseInfo? AvailableRelease { get; private set; }
    public string StatusMessage { get; private set; } = $"Cove {GitHubReleaseParser.CurrentAppVersion}";

    public event EventHandler? StatusChanged;

    public AppUpdateService(
        ISettingsStore settingsStore,
        IOsdBus osd,
        IShellLogger logger,
        bool isTryMode = false)
    {
        _settingsStore = settingsStore;
        _osd = osd;
        _logger = logger;
        IsTryMode = isTryMode;

        CleanupStaleSwapFiles();
        _checkTimer = new Timer(_ => _ = CheckForUpdatesAsync(manual: false), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void StartBackgroundChecks()
    {
        if (_disposed || IsTryMode || !_settingsStore.Current.Startup.CheckForUpdates)
            return;

        try { _checkTimer.Change(TimeSpan.FromSeconds(45), TimeSpan.FromHours(6)); }
        catch (ObjectDisposedException) { }
    }

    public async Task<AppReleaseInfo?> CheckForUpdatesAsync(bool manual = false, CancellationToken ct = default)
    {
        if (_disposed) return null;
        if (!manual && !_settingsStore.Current.Startup.CheckForUpdates)
            return null;
        if (Interlocked.Exchange(ref _checkInFlight, 1) != 0)
            return AvailableRelease;

        SetStatus(UpdateStatusState.Checking, "Checking GitHub Releases…");
        try
        {
            string repo = _settingsStore.Current.Startup.UpdateRepository?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(repo) || !repo.Contains('/'))
            {
                SetStatus(UpdateStatusState.Idle, "Update repository not configured");
                return null;
            }

            string url = $"https://api.github.com/repos/{repo}/releases/latest";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd($"Cove/{CurrentVersion}");
            req.Headers.Accept.ParseAdd("application/vnd.github+json");

            using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                SetStatus(manual ? UpdateStatusState.Failed : UpdateStatusState.Idle,
                    resp.StatusCode == System.Net.HttpStatusCode.NotFound
                        ? $"Up to date (v{CurrentVersion})"
                        : $"Could not reach GitHub ({(int)resp.StatusCode})");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var release = GitHubReleaseParser.ParseLatestRelease(json, CurrentVersion);
            if (release is null)
            {
                AvailableRelease = null;
                SetStatus(UpdateStatusState.UpToDate, $"Up to date (v{CurrentVersion})");
                return null;
            }

            AvailableRelease = release;
            SetStatus(UpdateStatusState.UpdateAvailable, $"Cove v{release.Version} available");

            if (!string.Equals(_lastNotifiedVersion, release.Version, StringComparison.OrdinalIgnoreCase))
            {
                _lastNotifiedVersion = release.Version;
                _osd.Publish(new OsdNotification(
                    OsdKind.Toast,
                    "\uE896",
                    $"Cove v{release.Version} available",
                    DurationMs: 2600));
            }

            return release;
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(AppUpdateService), $"Update check failed: {ex.Message}");
            SetStatus(manual ? UpdateStatusState.Failed : UpdateStatusState.Idle, "Update check unavailable");
            return null;
        }
        finally
        {
            Interlocked.Exchange(ref _checkInFlight, 0);
        }
    }

    public async Task<bool> DownloadAndApplyUpdateAsync(Action requestShutdown, CancellationToken ct = default)
    {
        if (_disposed || AvailableRelease is not { } release)
            return false;
        if (Interlocked.Exchange(ref _applyInFlight, 1) != 0)
            return false;

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            Interlocked.Exchange(ref _applyInFlight, 0);
            SetStatus(UpdateStatusState.Failed, "Cannot locate running Cove.exe");
            return false;
        }

        string dir = Path.GetDirectoryName(currentExe) ?? AppContext.BaseDirectory;
        string newExe = Path.Combine(dir, "Cove.new.exe");
        string oldExe = Path.Combine(dir, "Cove.old.exe");

        try
        {
            SetStatus(UpdateStatusState.Downloading, $"Downloading Cove v{release.Version}…");
            using var req = new HttpRequestMessage(HttpMethod.Get, release.DownloadUrl);
            req.Headers.UserAgent.ParseAdd($"Cove/{CurrentVersion}");
            using var resp = await SharedHttp.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length < 1024 * 64)
                throw new InvalidOperationException("Downloaded binary is unexpectedly small.");

            SetStatus(UpdateStatusState.Verifying, "Verifying SHA-256 & binary health…");
            if (!string.IsNullOrWhiteSpace(release.ExpectedSha256) &&
                !GitHubReleaseParser.VerifySha256Hex(bytes, release.ExpectedSha256))
            {
                throw new CryptographicException("SHA-256 checksum mismatch; update aborted.");
            }

            await File.WriteAllBytesAsync(newExe, bytes, ct).ConfigureAwait(false);

            // Smoke-test the downloaded executable via --version before touching current Cove.exe
            string? probeOutput = await ProbeBinaryVersionAsync(newExe, ct).ConfigureAwait(false);
            if (!GitHubReleaseParser.MatchesExpectedVersionOutput(probeOutput, release.Version))
                throw new InvalidOperationException($"Downloaded binary failed --version check (got '{probeOutput?.Trim()}').");

            SetStatus(UpdateStatusState.Applying, $"Installing Cove v{release.Version}…");
            if (File.Exists(oldExe))
                File.Delete(oldExe);

            File.Move(currentExe, oldExe, overwrite: true);
            try
            {
                File.Move(newExe, currentExe, overwrite: true);
            }
            catch
            {
                // Immediate rollback if swap fails
                if (!File.Exists(currentExe) && File.Exists(oldExe))
                    File.Move(oldExe, currentExe, overwrite: true);
                throw;
            }

            // Launch oldExe --handover to wait for us, start new Cove.exe, and roll back if it crashes!
            var psi = new ProcessStartInfo
            {
                FileName = oldExe,
                Arguments = $"--handover \"{currentExe}\" \"{oldExe}\" {Environment.ProcessId}",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = dir
            };
            using var _ = Process.Start(psi);

            requestShutdown();
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(nameof(AppUpdateService), "Self-update failed", ex);
            try { if (File.Exists(newExe)) File.Delete(newExe); } catch { }
            SetStatus(UpdateStatusState.Failed, $"Update failed: {ex.Message}");
            Interlocked.Exchange(ref _applyInFlight, 0);
            return false;
        }
    }

    private static async Task<string?> ProbeBinaryVersionAsync(string exePath, CancellationToken ct)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "--version",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        });
        if (proc is null) return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        string stdout = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return proc.ExitCode == 0 ? stdout : null;
    }

    private static void CleanupStaleSwapFiles()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            string dir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
            string oldExe = Path.Combine(dir, "Cove.old.exe");
            string newExe = Path.Combine(dir, "Cove.new.exe");

            if (!string.Equals(exe, oldExe, StringComparison.OrdinalIgnoreCase) && File.Exists(oldExe))
                File.Delete(oldExe);
            if (!string.Equals(exe, newExe, StringComparison.OrdinalIgnoreCase) && File.Exists(newExe))
                File.Delete(newExe);
        }
        catch
        {
            // Ignore if old handover process is still finishing.
        }
    }

    private void SetStatus(UpdateStatusState state, string message)
    {
        State = state;
        StatusMessage = message;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _checkTimer.Dispose();
    }
}
