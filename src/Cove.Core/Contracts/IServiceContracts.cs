namespace Cove.Core.Contracts;

public sealed record MediaSnapshot(
    bool HasSession,
    bool IsPlaying,
    string Title,
    string Artist,
    string Album,
    string SourceAppId,
    TimeSpan Position,
    TimeSpan Duration,
    byte[]? ThumbnailBytes,
    DateTimeOffset SampledAtUtc)
{
    public static MediaSnapshot Empty { get; } = new(
        false, false, string.Empty, string.Empty, string.Empty, string.Empty,
        TimeSpan.Zero, TimeSpan.Zero, null, DateTimeOffset.UtcNow);

    public TimeSpan EstimatedPosition =>
        IsPlaying && Duration > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Min(Duration.Ticks, Math.Max(0, Position.Ticks + (DateTimeOffset.UtcNow - SampledAtUtc).Ticks)))
            : Position;
}

public sealed record MediaSessionSummary(
    string Id,
    string AppName,
    string Title,
    string Artist,
    bool IsPlaying,
    bool IsActive);

public interface IMediaService : IDisposable
{
    MediaSnapshot Current { get; }
    event EventHandler<MediaSnapshot>? MediaChanged;
    Task StartAsync(CancellationToken ct);
    Task TogglePlayPauseAsync();
    Task NextAsync();
    Task PreviousAsync();
    Task SeekAsync(TimeSpan position);
    IReadOnlyList<MediaSessionSummary> GetSessions();
    Task<IReadOnlyList<MediaSessionSummary>> GetSessionsAsync(CancellationToken ct = default);
    Task SelectSessionAsync(string sessionId);
    void FocusActiveMediaApp();
}

public sealed record AudioSessionInfo(
    string SessionId,
    int ProcessId,
    string DisplayName,
    string? ExecutablePath,
    float Volume,
    bool IsMuted);

public interface IAudioMixerService : IDisposable
{
    float MasterVolume { get; }
    bool IsMasterMuted { get; }
    event EventHandler? AudioStateChanged;

    void SetMasterVolume(float volume01);
    void AdjustMasterVolume(float delta01);
    void ToggleMasterMute();

    IReadOnlyList<AudioSessionInfo> GetSessions();
    void SetSessionVolume(string sessionId, float volume01);
    void ToggleSessionMute(string sessionId);
    void ToggleProcessMute(int processId);
    bool IsProcessMuted(int processId);
}

public interface IBrightnessService
{
    bool IsSupported { get; }
    int CurrentPercent { get; }
    string StatusNote { get; }
    void Refresh();
    Task RefreshAsync();
    bool SetBrightness(int percent0To100);
}

public enum WindowsPowerMode
{
    Efficiency,
    Balanced,
    Performance
}

public sealed record SystemToggleSnapshot(
    bool WifiAvailable,
    bool WifiEnabled,
    bool BluetoothAvailable,
    bool BluetoothEnabled,
    bool BatteryPresent,
    int BatteryPercent,
    bool IsCharging,
    bool NightLightEnabled,
    bool DoNotDisturbEnabled,
    int BatterySecondsRemaining = -1,
    string WifiSsid = "",
    WindowsPowerMode PowerMode = WindowsPowerMode.Balanced);

public interface ISystemStatusService : IDisposable
{
    SystemToggleSnapshot Current { get; }
    event EventHandler<SystemToggleSnapshot>? StatusChanged;
    Task RefreshAsync();
    Task ToggleWifiAsync();
    Task ToggleBluetoothAsync();
    bool SetPowerMode(WindowsPowerMode mode);
    void OpenWindowsNetworkSettings();
    void OpenWindowsBluetoothSettings();
    void OpenWindowsDisplaySettings();
    void TriggerSleep();
    void TriggerLock();
    void TriggerRestart();
    void TriggerShutdown();
    void TriggerRestartPrompt();
}

public sealed record PrivacyStatusSnapshot(
    bool IsMicInUse,
    string? MicAppName,
    bool IsCameraInUse,
    string? CameraAppName,
    bool IsMicMuted)
{
    public static PrivacyStatusSnapshot Empty { get; } = new(false, null, false, null, false);
}

public interface IPrivacyMonitorService : IDisposable
{
    PrivacyStatusSnapshot Current { get; }
    event EventHandler<PrivacyStatusSnapshot>? StatusChanged;
    void Start();
    void ToggleMicMute();
    void Refresh();
}

public interface IShellActions
{
    void OpenSpotlight();
    void OpenClipboard();
    void OpenScratchpad();
    void StartOcrCapture();
    void StartColorPicker();
    void StartRegionCapture();
    void OpenScreenshotMarkup(string imagePath) { }
    void OpenSettings();
    void RequestRestart();
    void RequestQuit();
}

public sealed record ActiveAppSnapshot(
    nint WindowHandle,
    int ProcessId,
    string AppName,
    string WindowTitle,
    string? ExecutablePath,
    bool IsAlwaysOnTop,
    bool IsDesktopOrShell);

public interface IForegroundWindowService : IDisposable
{
    ActiveAppSnapshot Current { get; }
    event EventHandler<ActiveAppSnapshot>? ForegroundChanged;
    void Start();
    void ToggleAlwaysOnTop(nint hwnd);
    void CloseWindow(nint hwnd);
    void MinimizeWindow(nint hwnd);
}

public sealed record VirtualDesktopSnapshot(
    int CurrentIndex,
    int DesktopCount,
    bool IsAvailable);

public interface IVirtualDesktopService
{
    VirtualDesktopSnapshot GetSnapshot();
    void SwitchToNext();
    void SwitchToPrevious();
    void SwitchToIndex(int zeroBasedIndex);
    void OpenTaskView();
}

public sealed record DockWindowItem(
    nint Handle,
    string Title,
    bool IsFocused,
    bool IsMinimized);

public sealed record DockAppInfo(
    string Id,
    string Name,
    string ExecutablePath,
    string? Arguments,
    bool IsPinned,
    bool IsRunning,
    bool IsFocused,
    IReadOnlyList<nint> WindowHandles,
    bool IsRunningOnOtherWorkspace = false,
    int? OtherWorkspaceIndex = null,
    IReadOnlyList<DockWindowItem>? Windows = null,
    bool IsDemandingAttention = false);

public interface IRunningAppsService : IDisposable
{
    event EventHandler? AppsChanged;
    IReadOnlyList<DockAppInfo> GetDockItems(IReadOnlyList<Config.PinnedAppEntry> pinnedApps);
    void ActivateOrLaunch(DockAppInfo app);
    void ActivateWindow(nint hwnd);
    void CycleAppWindow(DockAppInfo app, int direction = 1);
    void LaunchNewInstance(DockAppInfo app);
    void CloseWindow(nint hwnd);
    void CloseAllWindows(DockAppInfo app);
    void MoveWindowToScreenPoint(nint hwnd, int screenX, int screenY);
    bool IsActiveWindowOverlappingBottomZone(int dockZoneHeightPx, double dockLeftPx = double.NaN, double dockRightPx = double.NaN);
    bool IsCursorAtBottomEdge(int thresholdPx, double minX = double.NaN, double maxX = double.NaN);
    bool TryGetCursorPositionPx(out int x, out int y);
}

public interface ITaskbarGuard : IDisposable
{
    bool IsNativeTaskbarHidden { get; }
    void HideNativeTaskbar();
    void RestoreNativeTaskbar();
    void ToggleNativeTaskbar();
    void ReapplyWorkAreaIfHidden(bool refreshClippedMaximized = false);
    void ResyncAfterExplorerRestart();
}

public interface IFullscreenDetector : IDisposable
{
    bool IsFullscreenActive { get; }
    event EventHandler<bool>? FullscreenStateChanged;
    void Start();
}

public interface IWallpaperSampler
{
    ThemeSample SamplePrimaryMonitor();
}
