namespace Cove.Core.Contracts;

public sealed record HostedTrayIcon(
    string Key,
    nint OwnerHwnd,
    uint IconId,
    Guid IconGuid,
    uint CallbackMessage,
    uint Version,
    string Tooltip,
    string ProcessName,
    string? ExecutablePath,
    bool IsHidden,
    byte[]? IconPngBytes);

/// <summary>
/// Safe, Explorer-forwarding Windows notification-area (system tray) icon host.
/// Intercepts Shell_NotifyIcon messages, forwards them untouched to Explorer so Explorer never desyncs,
/// and exposes active third-party background app icons to Control Center and optional top-bar pins.
/// </summary>
public interface ISystemTrayHostService : IDisposable
{
    IReadOnlyList<HostedTrayIcon> GetIcons();
    event EventHandler? IconsChanged;

    void Start();
    void SendClick(HostedTrayIcon icon, bool rightClick, bool doubleClick, int screenPxX, int screenPxY);
    void PruneDeadIcons();
}
