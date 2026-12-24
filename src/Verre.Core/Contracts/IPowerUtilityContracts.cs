namespace Verre.Core.Contracts;

public sealed record AudioOutputDeviceInfo(
    string Id,
    string FriendlyName,
    bool IsDefault);

public interface IAudioOutputDeviceService
{
    IReadOnlyList<AudioOutputDeviceInfo> GetOutputDevices();
    bool SetDefaultOutputDevice(string deviceId);
}

public interface ICaffeineService : IDisposable
{
    bool IsActive { get; }
    string StatusLabel { get; }
    event EventHandler? StateChanged;

    void Toggle();
    void SetDuration(TimeSpan? duration);
    void Disable();
}

public sealed record SystemTelemetrySnapshot(
    int CpuPercent,
    double RamUsedGb,
    double RamTotalGb,
    double DownloadKbps,
    double UploadKbps);

public interface ISystemTelemetryService
{
    SystemTelemetrySnapshot Sample();
}

public interface IScreenCaptureService
{
    byte[]? CaptureMonitorPng(DisplayMonitorInfo monitor);
    byte[]? CropPng(byte[] monitorPng, ScreenRect cropPx);
    Task<string> RecognizeTextAsync(byte[] pngBytes);
    void CopyPngToClipboard(byte[] pngBytes);
    string SavePngToDisk(byte[] pngBytes, string? customDir);
}

public interface IStartupService
{
    bool IsLaunchOnLoginEnabled { get; }
    void SetLaunchOnLogin(bool enabled);
}

public sealed record TrayMenuEntry(
    string Label,
    Action? OnClick,
    bool IsSeparator = false);

public interface ITrayIconService : IDisposable
{
    void Initialize(string tooltip, Action onDoubleClick, Func<IReadOnlyList<TrayMenuEntry>> buildMenu);
}
