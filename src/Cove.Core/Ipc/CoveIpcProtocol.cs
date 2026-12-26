using System.Text.Json;
using Cove.Core.Config;
using Cove.Core.Contracts;

namespace Cove.Core.Ipc;

/// <summary>
/// Lightweight UTF-8 Named-Pipe protocol shared between the always-resident zero-WPF shell
/// (Cove.exe) and the on-demand WPF heavy-UI helper (Cove.UI.exe).
/// </summary>
public static class CoveIpcProtocol
{
    public const string ShellMutexName = @"Local\Cove.Shell.SingleInstance";
    public const string ShellPipeName = "Cove.Shell.IpcPipe.v2";

    public const string UiHelperMutexName = @"Local\Cove.UI.Helper.SingleInstance";
    public const string UiHelperPipeName = "Cove.UI.Helper.IpcPipe.v1";

    // Prefixes sent from Cove.UI.exe -> Cove.exe
    public const string PrefixSettingsPreview = "settings-preview|";
    public const string PrefixShellAction = "shell-action|";
    public const string PrefixOsd = "osd|";
    public const string PrefixScreenshotLanded = "screenshot-landed|";

    // Prefixes sent from Cove.exe -> Cove.UI.exe
    public const string CmdOpenSettings = "--settings";
    public const string CmdCloseSettings = "--close-settings";
    public const string CmdOpenScratchpad = "--scratchpad";
    public const string CmdOpenMarkupPrefix = "--markup|";
    public const string CmdStartOcr = "--ocr";
    public const string CmdStartColorPicker = "--color-picker";
    public const string CmdStartRegionCapture = "--region-capture";
    public const string CmdCloseAll = "--close-all";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string EncodeSettingsPreview(ShellSettings settings) =>
        PrefixSettingsPreview + JsonSerializer.Serialize(settings, JsonOptions);

    public static bool TryDecodeSettingsPreview(string raw, out ShellSettings? settings)
    {
        settings = null;
        if (!raw.StartsWith(PrefixSettingsPreview, StringComparison.Ordinal))
            return false;
        try
        {
            settings = JsonSerializer.Deserialize<ShellSettings>(raw.AsSpan(PrefixSettingsPreview.Length), JsonOptions);
            return settings is not null;
        }
        catch
        {
            return false;
        }
    }

    public static string EncodeOsd(OsdNotification notification) =>
        PrefixOsd + JsonSerializer.Serialize(notification, JsonOptions);

    public static bool TryDecodeOsd(string raw, out OsdNotification? notification)
    {
        notification = null;
        if (!raw.StartsWith(PrefixOsd, StringComparison.Ordinal))
            return false;
        try
        {
            notification = JsonSerializer.Deserialize<OsdNotification>(raw.AsSpan(PrefixOsd.Length), JsonOptions);
            return notification is not null;
        }
        catch
        {
            return false;
        }
    }

    public static string EncodeScreenshotLanded(ScreenshotLandingItem item) =>
        PrefixScreenshotLanded + JsonSerializer.Serialize(item, JsonOptions);

    public static bool TryDecodeScreenshotLanded(string raw, out ScreenshotLandingItem? item)
    {
        item = null;
        if (!raw.StartsWith(PrefixScreenshotLanded, StringComparison.Ordinal))
            return false;
        try
        {
            item = JsonSerializer.Deserialize<ScreenshotLandingItem>(raw.AsSpan(PrefixScreenshotLanded.Length), JsonOptions);
            return item is not null;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Contract for launching/routing heavy on-demand WPF windows (Settings, Scratchpad,
/// Screenshot Markup, Quick Capture Suite) in the separate Cove.UI.exe helper process.
/// </summary>
public interface IUiHelperService
{
    void OpenSettings(string? section = null);
    void CloseSettings();
    void OpenScratchpad();
    void OpenScreenshotMarkup(string imagePath);
    void StartOcrCapture();
    void StartColorPicker();
    void StartRegionCapture();
    void CloseAll();
}
