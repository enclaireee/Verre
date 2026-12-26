using System.Text.Json;
using System.Text.Json.Serialization;

namespace Cove.Core.Config;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TopBarVisualStyle
{
    /// <summary>Modern Waybar/SketchyBar-inspired floating glass pills wrapping left, center, and right clusters.</summary>
    FloatingIslands,
    /// <summary>Ultra-minimal full-width translucent strip with subtle wallpaper-adaptive tint and hairline bottom specular edge.</summary>
    FrostedRail,
    /// <summary>Completely bare transparent top rail so only crisp text/icons and the center notch float over wallpaper.</summary>
    BareTransparent
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DockVisualStyle
{
    /// <summary>Rounded concentric frosted glass pill floating above the bottom screen edge.</summary>
    FloatingCapsule,
    /// <summary>Low-profile edge-anchored glass shelf with soft rounded upper corners.</summary>
    DockedGlass,
    /// <summary>Ultra-minimal bare floating icons with subtle hover halos and zero container box.</summary>
    MinimalIcons
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AccentPreset
{
    AdaptiveWallpaper,
    CoveWarm,
    SkyBlue,
    Indigo,
    Sage,
    Amber,
    Rose,
    Monochrome
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum NotchVisualStyle
{
    /// <summary>Authentic MacBook-style obsidian notch anchored flush to the top edge with concave ears.</summary>
    MacNotch,
    /// <summary>iOS-style floating Dynamic Island capsule with subtle top margin.</summary>
    FloatingPill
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
public enum DockMiddleClickAction
{
    /// <summary>Open a new window/instance of the clicked application (default).</summary>
    NewWindow,
    /// <summary>Close all open windows of the clicked application.</summary>
    CloseApp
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
    public string Schema { get; set; } = "./cove-settings.schema.json";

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
    public CalendarSettings Calendar { get; set; } = new();
    public AiUsageSettings AiUsage { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public StartupSettings Startup { get; set; } = new();
    public Dictionary<string, bool> EnabledWidgets { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["system-menu"] = true,
        ["active-app"] = true,
        ["workspaces"] = true,
        ["media-notch"] = true,
        ["telemetry"] = false,
        ["ai-usage"] = false,
        ["system-tray"] = true,
        ["audio-quick"] = true,
        ["battery-status"] = true,
        ["control-center"] = true,
        ["clock-calendar"] = true
    };

    public bool IsWidgetEnabled(string widgetId) =>
        !EnabledWidgets.TryGetValue(widgetId, out bool enabled) || enabled;
}

public sealed class TopBarSettings
{
    public int HeightPx { get; set; } = 30;
    public TopBarVisualStyle Style { get; set; } = TopBarVisualStyle.FrostedRail;
    public int TopMarginPx { get; set; } = 4;
    public int HorizontalPaddingPx { get; set; } = 8;
    public int IslandCornerRadiusPx { get; set; } = 12;
    public bool ShowBatteryPercent { get; set; } = true;
    public bool ShowLiveTelemetry { get; set; } = false;
    public bool ReserveAppBarSpace { get; set; } = true;
    public bool HideOnFullscreen { get; set; } = true;
    public string ClockFormat { get; set; } = "ddd MMM d  HH:mm";
    public bool EnableSystemTrayHost { get; set; } = true;
    public List<string> PinnedTrayIcons { get; set; } = new();
}

public sealed class NotchSettings
{
    public NotchVisualStyle Style { get; set; } = NotchVisualStyle.MacNotch;
    public NotchIdleMode IdleMode { get; set; } = NotchIdleMode.MinimalPill;
    public bool EnableSyncedLyrics { get; set; } = true;
    public bool ShowPrivacyIndicators { get; set; } = true;
    public bool EnableOtpDetection { get; set; } = true;
    public bool EnableScreenshotLanding { get; set; } = true;
    public int ScreenshotLandingDurationMs { get; set; } = 8000;
    public bool ExpandOnHover { get; set; } = true;
    public int HoverExpandDelayMs { get; set; } = 140;
}

public sealed class DockSettings
{
    public bool Enabled { get; set; } = true;
    public bool ReplaceWindowsTaskbar { get; set; } = true;
    public bool RestoreTaskbarOnExitOrKill { get; set; } = true;
    public DockVisualStyle Style { get; set; } = DockVisualStyle.FloatingCapsule;
    public DockVisibilityMode VisibilityMode { get; set; } = DockVisibilityMode.SmartDodge;
    public int IconSizePx { get; set; } = 38;
    public int ItemSpacingPx { get; set; } = 8;
    public int CornerRadiusPx { get; set; } = 18;
    public int BottomMarginPx { get; set; } = 8;
    public bool EnableHoverMagnification { get; set; } = true;
    public double MagnificationStrength { get; set; } = 1.28;
    public bool ShowRunningIndicators { get; set; } = true;
    public bool ShowTooltips { get; set; } = true;
    public bool ShowHoverWindowPreviews { get; set; } = true;
    public bool EnableDockMediaControls { get; set; } = true;
    public DockMiddleClickAction MiddleClickAction { get; set; } = DockMiddleClickAction.NewWindow;
    public bool ShowLauncherButton { get; set; } = true;
    public bool ShowBorder { get; set; } = true;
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
    public AccentPreset Accent { get; set; } = AccentPreset.AdaptiveWallpaper;
    public double GlassOpacity { get; set; } = 0.78;
    public double SpecularRimIntensity { get; set; } = 1.0;
    public bool RespectReduceMotion { get; set; } = true;
}

public interface ISettingsStore : IDisposable
{
    string SettingsFilePath { get; }
    ShellSettings Current { get; }
    event EventHandler<ShellSettings>? SettingsChanged;
    void Save(ShellSettings settings);
    void NotifyPreview(ShellSettings settings) => Save(settings);
    void PersistCurrent() => Save(Current);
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
    private readonly Timer _debounceTimer;
    private DateTime _lastSelfWriteUtc = DateTime.MinValue;
    private string? _lastCorruptFingerprint;
    private bool _disposed;

    public string SettingsFilePath { get; }
    public ShellSettings Current { get; private set; }
    public event EventHandler<ShellSettings>? SettingsChanged;

    public JsonSettingsStore(string? customPath = null)
    {
        string dir = customPath is null
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cove")
            : Path.GetDirectoryName(customPath) ?? ".";

        Directory.CreateDirectory(dir);
        SettingsFilePath = customPath ?? Path.Combine(dir, "settings.json");
        if (customPath is null)
            TryMigrateLegacySettings(SettingsFilePath);
        EnsureSchemaCopied(dir);
        Current = LoadOrCreateDefault();

        _debounceTimer = new Timer(_ =>
        {
            try
            {
                ReloadFromExternalChange();
            }
            catch
            {
                // Ignore transient file-lock during external editor save.
            }
        }, null, Timeout.Infinite, Timeout.Infinite);

        try
        {
            _watcher = new FileSystemWatcher(dir, Path.GetFileName(SettingsFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _watcher.Changed += OnFileChanged;
            _watcher.Created += OnFileChanged;
            _watcher.Renamed += OnFileRenamed;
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

        if (TryReadSettingsFile(out var loaded))
            return loaded;

        BackupCorruptSettingsIfNeeded();
        return new ShellSettings();
    }

    private bool TryReadSettingsFile(out ShellSettings settings)
    {
        settings = default!;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var stream = new FileStream(SettingsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length == 0)
                {
                    if (attempt < 2)
                    {
                        Thread.Sleep(25);
                        continue;
                    }
                    return false;
                }

                var parsed = JsonSerializer.Deserialize<ShellSettings>(stream, SerializerOptions);
                if (parsed is null)
                    return false;

                settings = parsed;
                return true;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(30);
            }
            catch (UnauthorizedAccessException) when (attempt < 2)
            {
                Thread.Sleep(30);
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private void BackupCorruptSettingsIfNeeded()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return;

            var fi = new FileInfo(SettingsFilePath);
            if (fi.Length == 0)
                return;

            string fp = $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}";
            if (string.Equals(fp, _lastCorruptFingerprint, StringComparison.Ordinal))
                return;

            _lastCorruptFingerprint = fp;
            string backupPath = $"{SettingsFilePath}.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.bak";
            File.Copy(SettingsFilePath, backupPath, overwrite: true);
        }
        catch
        {
            // Non-critical safety backup.
        }
    }

    public void Save(ShellSettings settings)
    {
        lock (_sync)
        {
            if (_disposed) return;
            Current = settings;
            SaveInternal(settings);
        }
        SettingsChanged?.Invoke(this, settings);
    }

    public void NotifyPreview(ShellSettings settings)
    {
        lock (_sync)
        {
            if (_disposed) return;
            Current = settings;
        }
        SettingsChanged?.Invoke(this, settings);
    }

    public void PersistCurrent()
    {
        lock (_sync)
        {
            if (_disposed) return;
            SaveInternal(Current);
        }
    }

    private void SaveInternal(ShellSettings settings)
    {
        _lastSelfWriteUtc = DateTime.UtcNow;
        string json = JsonSerializer.Serialize(settings, SerializerOptions);
        string dir = Path.GetDirectoryName(SettingsFilePath) ?? ".";
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(SettingsFilePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, json);

            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    File.Move(tempPath, SettingsFilePath, overwrite: true);
                    _lastSelfWriteUtc = DateTime.UtcNow;
                    return;
                }
                catch (IOException) when (attempt < 3)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
                catch (UnauthorizedAccessException) when (attempt < 3)
                {
                    Thread.Sleep(20 * (attempt + 1));
                }
            }

            // Final fallback if atomic rename is blocked by an exclusive lock from an external tool
            File.WriteAllText(SettingsFilePath, json);
            _lastSelfWriteUtc = DateTime.UtcNow;
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch { }
        }
    }

    public void Reload()
    {
        ShellSettings loaded;
        lock (_sync)
        {
            if (_disposed) return;
            if (!TryReadSettingsFile(out loaded))
            {
                // Preserve current in-memory settings if the file is transiently locked or mid-edit
                if (File.Exists(SettingsFilePath))
                {
                    BackupCorruptSettingsIfNeeded();
                    return;
                }
                loaded = LoadOrCreateDefault();
            }
            Current = loaded;
        }
        SettingsChanged?.Invoke(this, loaded);
    }

    private void ReloadFromExternalChange()
    {
        ShellSettings loaded;
        lock (_sync)
        {
            if (_disposed) return;
            if ((DateTime.UtcNow - _lastSelfWriteUtc).TotalMilliseconds < 400)
                return;
            if (!TryReadSettingsFile(out loaded))
                return;
            Current = loaded;
        }
        SettingsChanged?.Invoke(this, loaded);
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e) => ScheduleExternalReload();

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        if (string.Equals(e.FullPath, SettingsFilePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(e.FullPath), Path.GetFileName(SettingsFilePath), StringComparison.OrdinalIgnoreCase))
        {
            ScheduleExternalReload();
        }
    }

    private void ScheduleExternalReload()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if ((DateTime.UtcNow - _lastSelfWriteUtc).TotalMilliseconds < 400)
                return;

            try { _debounceTimer.Change(200, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
    }

    private static void TryMigrateLegacySettings(string targetPath)
    {
        try
        {
            if (File.Exists(targetPath))
                return;

            string legacyPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Verre",
                "settings.json");

            if (!File.Exists(legacyPath))
                return;

            string json = File.ReadAllText(legacyPath)
                .Replace("./verre-settings.schema.json", "./cove-settings.schema.json", StringComparison.OrdinalIgnoreCase);
            File.WriteAllText(targetPath, json);
        }
        catch
        {
            // Non-critical one-time migration helper.
        }
    }

    private static void EnsureSchemaCopied(string targetDir)
    {
        try
        {
            string dest = Path.Combine(targetDir, "cove-settings.schema.json");
            string bundled = Path.Combine(AppContext.BaseDirectory, "cove-settings.schema.json");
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
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer.Dispose();
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Changed -= OnFileChanged;
                _watcher.Created -= OnFileChanged;
                _watcher.Renamed -= OnFileRenamed;
                _watcher.Dispose();
            }
        }
    }
}
