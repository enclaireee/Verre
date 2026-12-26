namespace Cove.Core.Config;

public sealed class WorkspaceSettings
{
    public bool Enabled { get; set; } = true;
    public int MaxWorkspaces { get; set; } = 9;
    public bool DockFilterCurrentWorkspace { get; set; } = true;
    public bool FollowMovedWindow { get; set; } = true;
    public bool DefaultAutoTile { get; set; } = false;
    public int GapOuterPx { get; set; } = 8;
    public int GapInnerPx { get; set; } = 8;
    public Dictionary<int, string> CustomNames { get; set; } = new();
    public List<AppWorkspaceRule> AppRules { get; set; } = new();
}

public sealed record AppWorkspaceRule(string ProcessName, int WorkspaceIndex);

public sealed class AltTabSettings
{
    public bool Enabled { get; set; } = true;
    public bool CurrentWorkspaceOnlyDefault { get; set; } = true;
    public bool ShowLiveThumbnails { get; set; } = true;
    public bool EnableSameAppCycle { get; set; } = true;
}

public sealed class SpotlightSettings
{
    public bool Enabled { get; set; } = true;
    public int MaxResults { get; set; } = 8;
    public bool EnableEverythingIpc { get; set; } = true;
    public bool EnablePreviewPane { get; set; } = true;
    public bool EnableFrecency { get; set; } = true;
    public bool EnableBookmarks { get; set; } = true;
    public Dictionary<string, string> WebBangs { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["g"] = "https://www.google.com/search?q={q}",
        ["yt"] = "https://www.youtube.com/results?search_query={q}",
        ["gh"] = "https://github.com/search?q={q}",
        ["wiki"] = "https://en.wikipedia.org/w/index.php?search={q}",
        ["maps"] = "https://www.google.com/maps/search/{q}",
        ["so"] = "https://stackoverflow.com/search?q={q}",
        ["tr"] = "https://translate.google.com/?sl=auto&tl=en&text={q}",
        ["ddg"] = "https://duckduckgo.com/?q={q}"
    };
}

public sealed class ClipboardSettings
{
    public bool Enabled { get; set; } = true;
    public int MaxItems { get; set; } = 250;
    public bool CaptureImages { get; set; } = true;
    public List<string> IgnoredProcesses { get; set; } =
    [
        "1Password",
        "Bitwarden",
        "KeePass",
        "KeePassXC",
        "LastPass"
    ];
}

public sealed class OsdSettings
{
    public bool Enabled { get; set; } = true;
    public bool ShowVolume { get; set; } = true;
    public bool ShowBrightness { get; set; } = true;
    public bool ShowWorkspaceSwitch { get; set; } = true;
    public bool ShowCapsLock { get; set; } = true;
    public int DurationMs { get; set; } = 1200;
}

public sealed class CaptureSettings
{
    public bool Enabled { get; set; } = true;
    public string DefaultColorFormat { get; set; } = "Hex";
    public string SaveDirectory { get; set; } = string.Empty;
}

public sealed class ScratchpadSettings
{
    public bool Enabled { get; set; } = true;
    public bool UseMonospace { get; set; } = false;
    public bool PinOnTop { get; set; } = false;
}

public sealed class HotkeySettings
{
    public bool BypassInFullscreen { get; set; } = true;
    public List<string> IgnoredProcesses { get; set; } =
    [
        "mstsc",
        "vmware-vmx",
        "VirtualBoxVM",
        "parsecd"
    ];

    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["spotlight"] = "Alt+Space",
        ["clipboard"] = "Alt+V",
        ["scratchpad"] = "Alt+N",
        ["ocr"] = "Alt+Shift+O",
        ["colorPicker"] = "Alt+Shift+C",
        ["regionCapture"] = "Alt+Shift+S",
        ["toggleAutoTile"] = "Alt+T",
        ["toggleFloat"] = "Alt+F",
        ["toggleSticky"] = "Alt+P"
    };
}

public sealed class CalendarSettings
{
    public bool ShowNextEventInNotch { get; set; } = true;
    public int NextEventLeadMinutes { get; set; } = 15;
    public List<string> IcsSources { get; set; } = new();
}

public sealed class AiUsageSettings
{
    public bool Enabled { get; set; } = false;
    public bool ShowUsedInsteadOfRemaining { get; set; } = false;
    public List<string> CustomSources { get; set; } = new();
}

public sealed class StartupSettings
{
    public bool LaunchOnWindowsLogin { get; set; } = false;
    public bool MultiMonitorTopBar { get; set; } = true;
    public bool CheckForUpdates { get; set; } = true;
    public string UpdateRepository { get; set; } = "enclaireee/Verre";
}
