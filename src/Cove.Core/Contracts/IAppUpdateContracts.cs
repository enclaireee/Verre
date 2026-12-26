namespace Cove.Core.Contracts;

public enum UpdateStatusState
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Downloading,
    Verifying,
    Applying,
    Failed
}

public sealed record AppReleaseInfo(
    string Version,
    string TagName,
    string Title,
    string ReleaseNotes,
    string DownloadUrl,
    string? ExpectedSha256,
    string HtmlUrl,
    DateTimeOffset PublishedAtUtc);

/// <summary>
/// Safe opt-in GitHub Releases checker and atomic self-updater with SHA-256 verification
/// and automatic --handover rollback if the updated executable fails to start cleanly.
/// Never installs without explicit user action.
/// </summary>
public interface IAppUpdateService : IDisposable
{
    string CurrentVersion { get; }
    bool IsTryMode { get; }
    UpdateStatusState State { get; }
    AppReleaseInfo? AvailableRelease { get; }
    string StatusMessage { get; }
    event EventHandler? StatusChanged;

    void StartBackgroundChecks();
    Task<AppReleaseInfo?> CheckForUpdatesAsync(bool manual = false, CancellationToken ct = default);
    Task<bool> DownloadAndApplyUpdateAsync(Action requestShutdown, CancellationToken ct = default);
}
