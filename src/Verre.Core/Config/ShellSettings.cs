using System.Text.Json;
using System.Text.Json.Serialization;

namespace Verre.Core.Config;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TopBarVisualStyle
{
    /// <summary>Ultra-minimal translucent strip with subtle wallpaper-adaptive tint and hairline bottom specular edge.</summary>
    FrostedRail,
    /// <summary>Completely bare transparent top rail so only crisp text/icons and the center notch float over wallpaper.</summary>
    BareTransparent
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotchIdleMode
{
    /// <summary>Stays as a whisper-quiet tiny glass pill until hovered or media starts playing.</summary>
    MinimalPill,
    /// <summary>Blends cleanly out when idle; glides in when media plays or you hover top-center.</summary>
    HiddenUntilActive
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DockVisibilityMode
{
    /// <summary>Stays visible on desktop; smoothly glides out of the way when any window maximizes or touches it.</summary>
    SmartDodge,
    /// <summary>Always visible floating at the bottom edge.</summary>
    AlwaysVisible,
    /// <summary>Hidden until the cursor reaches the bottom screen edge.</summary>
    AlwaysAutoHide
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThemeModePreference
{
    AdaptiveWallpaper,
    DarkGlass,
    LightGlass
}

public sealed class ShellSettings
{
    [JsonPropertyName("$schema")]
    public string Schema { get; set; } = "./verre-settings.schema.json";

    public TopBarSettings TopBar { get; set; } = new();
    public NotchSettings Notch { get; set; } = new();
    public DockSettings Dock { get; set; } = new();
    public ThemeSettings Theme { get; set; } = new();
    public WorkspaceSettings Workspaces { get; set; } = new();
    public AltTabSettings AltTab { get; set; } = new();
    public SpotlightSettings Spotlight { get; set; } = new();
    public ClipboardSettings Clipboard { get; set; } = new();
    public OsdSettings Osd { get; set; } = new();
    public CaptureSettings Capture { get; set; } = new();
    public ScratchpadSettings Scratchpad { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public StartupSettings Startup { get; set; } = new();
    public Dictionary<string, bool> EnabledWidgets { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["system-menu"] = true,
        ["active-app"] = true,
        ["workspaces"] = true,
        ["media-notch"] = true,
        ["control-center"] = true
    };

    public bool IsWidgetEnabled(string widgetId) =>
        !EnabledWidgets.TryGetValue(widgetId, out bool enabled) || enabled;
}

public sealed class TopBarSettings
{
    public int HeightPx { get; set; } = 32;
    public TopBarVisualStyle Style { get; set; } = TopBarVisualStyle.FrostedRail;
    public bool ReserveAppBarSpace { get; set; } = true;
    public bool HideOnFullscreen { get; set; } = true;
    public string ClockFormat { get; set; } = "ddd, HH:mm";
}

public sealed class NotchSettings
{
    public NotchIdleMode IdleMode { get; set; } = NotchIdleMode.MinimalPill;
    public bool EnableSyncedLyrics { get; set; } = true;
    public bool ExpandOnHover { get; set; } = true;
    public int HoverExpandDelayMs { get; set; } = 140;
}

public sealed class DockSettings
{
    public bool Enabled { get; set; } = true;
    public bool ReplaceWindowsTaskbar { get; set; } = true;
    public bool RestoreTaskbarOnExitOrKill { get; set; } = true;
    public DockVisibilityMode VisibilityMode { get; set; } = DockVisibilityMode.SmartDodge;
    public int IconSizePx { get; set; } = 36;
    public int BottomMarginPx { get; set; } = 8;
    public bool EnableHoverMagnification { get; set; } = true;
    public List<PinnedAppEntry> PinnedApps { get; set; } = CreateDefaultPinnedApps();

    private static List<PinnedAppEntry> CreateDefaultPinnedApps()
    {
        var list = new List<PinnedAppEntry>
        {
            new("explorer", "Explorer", @"C:\Windows\explorer.exe", null)
        };

        // Smart-detect an installed browser so the default minimal dock never shows a broken icon
        string[] browserCandidates =
        [
            @"C:\Program Files\Zen Browser\zen.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Mozilla Firefox\firefox.exe"
        ];
        foreach (string path in browserCandidates)
        {
            if (File.Exists(path))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                list.Add(new(name.ToLowerInvariant(), char.ToUpperInvariant(name[0]) + name[1..], path, null));
                break;
            }
        }

        list.Add(new("notepad", "Notepad", @"C:\Windows\System32\notepad.exe", null));
        return list;
    }
}

public sealed record PinnedAppEntry(
    string Id,
    string Name,
    string ExecutablePath,
    string? Arguments = null);

public sealed class ThemeSettings
{
    public ThemeModePreference Mode { get; set; } = ThemeModePreference.AdaptiveWallpaper;
    public double GlassOpacity { get; set; } = 0.76;
    public double SpecularRimIntensity { get; set; } = 1.0;
    public bool RespectReduceMotion { get; set; } = true;
}

public interface ISettingsStore : IDisposable
{
    string SettingsFilePath { get; }
    ShellSettings Current { get; }
    event EventHandler<ShellSettings>? SettingsChanged;
    void Save(ShellSettings settings);
    void Reload();
}

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly FileSystemWatcher? _watcher;
    private readonly object _sync = new();
    private DateTime _lastSelfWriteUtc = DateTime.MinValue;
    private Timer? _debounceTimer;

    public string SettingsFilePath { get; }
    public ShellSettings Current { get; private set; }
    public event EventHandler<ShellSettings>? SettingsChanged;

    public JsonSettingsStore(string? customPath = null)
    {
        string dir = customPath is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Verre")
            : Path.GetDirectoryName(customPath) ?? ".";

        Directory.CreateDirectory(dir);
        SettingsFilePath = customPath ?? Path.Combine(dir, "settings.json");
        EnsureSchemaCopied(dir);
        Current = LoadOrCreateDefault();

        try
        {
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(SettingsFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
        }
        catch
        {
            // File watcher is best-effort; manual reload still works.
        }
    }

    private ShellSettings LoadOrCreateDefault()
    {
        if (!File.Exists(SettingsFilePath))
        {
            var defaults = new ShellSettings();
            SaveInternal(defaults);
            return defaults;
        }

        try
        {
            string json = File.ReadAllText(SettingsFilePath);
            return JsonSerializer.Deserialize<ShellSettings>(json, SerializerOptions) ?? new ShellSettings();
        }
        catch
        {
            return new ShellSettings();
        }
    }

    public void Save(ShellSettings settings)
    {
        lock (_sync)
        {
            Current = settings;
            SaveInternal(settings);
        }
        SettingsChanged?.Invoke(this, settings);
    }

    private void SaveInternal(ShellSettings settings)
    {
        _lastSelfWriteUtc = DateTime.UtcNow;
        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(SettingsFilePath, json);
    }

    public void Reload()
    {
        ShellSettings loaded;
        lock (_sync)
        {
            loaded = LoadOrCreateDefault();
            Current = loaded;
        }
        SettingsChanged?.Invoke(this, loaded);
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e)
    {
        if ((DateTime.UtcNow - _lastSelfWriteUtc).TotalMilliseconds < 400)
            return;

        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ =>
        {
            try
            {
                Reload();
            }
            catch
            {
                // Ignore transient file-lock during external editor save.
            }
        }, null, 200, Timeout.Infinite);
    }

    private static void EnsureSchemaCopied(string targetDir)
    {
        try
        {
            string dest = Path.Combine(targetDir, "verre-settings.schema.json");
            string bundled = Path.Combine(AppContext.BaseDirectory, "verre-settings.schema.json");
            if (File.Exists(bundled))
                File.Copy(bundled, dest, overwrite: true);
        }
        catch
        {
            // Non-critical editor helper.
        }
    }

    public void Dispose()
    {
        _debounceTimer?.Dispose();
        _watcher?.Dispose();
    }
}
