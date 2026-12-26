namespace Cove.Core.Contracts;

public sealed record OtpNotification(
    string Code,
    string DisplayCode,
    string SourceApp,
    string PreviewText,
    DateTimeOffset DetectedAtUtc);

/// <summary>
/// Offline local notification monitor that extracts 2FA / OTP verification codes
/// and publishes them for one-click copy inside the Center Cove.
/// </summary>
public interface IOtpNotificationService : IDisposable
{
    OtpNotification? ActiveOtp { get; }
    event EventHandler<OtpNotification?>? ActiveOtpChanged;

    Task StartAsync(CancellationToken ct = default);
    void DismissActive();
    void InspectNotification(string sourceApp, string title, string body);
}

public sealed record ScreenshotLandingItem(
    string Id,
    string ImagePath,
    int WidthPx,
    int HeightPx,
    string? SourceApp,
    DateTimeOffset CapturedAtUtc);

/// <summary>
/// Event bridge for newly captured screenshots (from Win+Shift+S, Snipping Tool, or Cove Capture)
/// so they can briefly land in the Center Cove for instant drag-out or quick markup.
/// </summary>
public interface IScreenshotLandingBus
{
    event EventHandler<ScreenshotLandingItem>? ScreenshotLanded;
    void Publish(ScreenshotLandingItem item);
}
