using Cove.Core.Contracts;

namespace Cove.Core.Notifications;

/// <summary>
/// Pure classifier determining whether a clipboard bitmap is likely a screenshot
/// (from Windows Snipping Tool / Win+Shift+S / PrintScreen / Cove Capture / third-party snippers).
/// </summary>
public static class ScreenshotDetector
{
    private static readonly string[] ScreenshotProcessNames =
    [
        "SnippingTool",
        "ScreenClippingHost",
        "ScreenSketch",
        "ShellExperienceHost",
        "ShareX",
        "Greenshot",
        "Flameshot",
        "Lightshot",
        "PicPick",
        "Snagit32",
        "SnagitCapture",
        "Cove"
    ];

    public static bool IsLikelyScreenshot(string? sourceProcessName, int widthPx, int heightPx, bool acceptUnknownSource = true)
    {
        if (widthPx < 48 || heightPx < 48)
            return false;

        if (string.IsNullOrWhiteSpace(sourceProcessName))
            return acceptUnknownSource;

        string clean = Path.GetFileNameWithoutExtension(sourceProcessName.Trim());
        foreach (string known in ScreenshotProcessNames)
        {
            if (string.Equals(clean, known, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // Standard desktop / full-monitor PrintScreen captures often originate from explorer or dwm
        if (string.Equals(clean, "explorer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clean, "dwm", StringComparison.OrdinalIgnoreCase))
        {
            return widthPx >= 320 && heightPx >= 200;
        }

        return false;
    }

    public static string BuildFriendlyFileName(DateTimeOffset capturedAtLocal) =>
        $"Screenshot_{capturedAtLocal:yyyy-MM-dd_HH-mm-ss}.png";
}

/// <summary>
/// Thread-safe event bus bridging newly captured screenshots to the Center Cove landing strip.
/// </summary>
public sealed class ScreenshotLandingBus : IScreenshotLandingBus
{
    public event EventHandler<ScreenshotLandingItem>? ScreenshotLanded;

    public void Publish(ScreenshotLandingItem item)
    {
        ScreenshotLanded?.Invoke(this, item);
    }
}
