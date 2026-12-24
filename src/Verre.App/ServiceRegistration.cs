using Microsoft.Extensions.DependencyInjection;
using Verre.App.Logging;
using Verre.Core.Clipboard;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Focus;
using Verre.Core.Lyrics;
using Verre.Core.Osd;
using Verre.Core.Spotlight;
using Verre.Modules.ActiveApp;
using Verre.Modules.AltTab;
using Verre.Modules.Audio;
using Verre.Modules.Battery;
using Verre.Modules.Capture;
using Verre.Modules.Clipboard;
using Verre.Modules.ClockCalendar;
using Verre.Modules.ControlCenter;
using Verre.Modules.Dock;
using Verre.Modules.MediaNotch;
using Verre.Modules.Scratchpad;
using Verre.Modules.Settings;
using Verre.Modules.Spotlight;
using Verre.Modules.SystemMenu;
using Verre.Modules.Telemetry;
using Verre.Modules.Workspaces;
using Verre.Win32.Audio;
using Verre.Win32.Capture;
using Verre.Win32.Clipboard;
using Verre.Win32.Display;
using Verre.Win32.Input;
using Verre.Win32.Media;
using Verre.Win32.Search;
using Verre.Win32.Shell;
using Verre.Win32.SystemInfo;
using Verre.Win32.Workspaces;

namespace Verre.App;

/// <summary>
/// Central composition root. To add a new top-bar widget, register one line under
/// "Pluggable Top-Bar Widgets" below — zero changes needed in existing modules.
/// </summary>
public static class ServiceRegistration
{
    public static ServiceProvider Build(IShellActions shellActions)
    {
        var services = new ServiceCollection();

        // Core services
        services.AddSingleton<IShellLogger, FileShellLogger>();
        services.AddSingleton<ISettingsStore>(_ => new JsonSettingsStore());
        services.AddSingleton<IShellActions>(shellActions);
        services.AddSingleton<ILyricsProvider, LrcLibProvider>();
        services.AddSingleton<IOsdBus, OsdBus>();
        services.AddSingleton<FocusTimerEngine>();
        services.AddSingleton<FrecencyStore>();
        services.AddSingleton<ISnippetStore, SnippetStore>();

        // Isolated Win32 OS interop implementations
        services.AddSingleton<AppBarManager>();
        services.AddSingleton<IWindowEffectsService, WindowEffectsService>();
        services.AddSingleton<ITaskbarGuard, TaskbarGuard>();
        services.AddSingleton<IFullscreenDetector, FullscreenDetector>();
        services.AddSingleton<IWallpaperSampler, WallpaperColorSampler>();
        services.AddSingleton<IIconProvider, Win32IconProvider>();
        services.AddSingleton<IForegroundWindowService, ForegroundWindowService>();
        services.AddSingleton<IWorkspaceService, CloakWorkspaceService>();
        services.AddSingleton<IGlobalInputService, GlobalInputService>();
        services.AddSingleton<IEverythingSearchService, EverythingIpcService>();
        services.AddSingleton<IInstalledAppsService, InstalledAppsService>();
        services.AddSingleton<IBrowserBookmarksService, BrowserBookmarksService>();
        services.AddSingleton<IClipboardHistoryService, ClipboardHistoryService>();
        services.AddSingleton<IRunningAppsService, RunningAppsService>();
        services.AddSingleton<IMediaService, SmtcMediaService>();
        services.AddSingleton<IAudioMixerService, WasapiAudioService>();
        services.AddSingleton<IAudioOutputDeviceService, AudioOutputDeviceService>();
        services.AddSingleton<IBrightnessService, MonitorBrightnessService>();
        services.AddSingleton<ISystemStatusService, SystemStatusService>();
        services.AddSingleton<IPrivacyMonitorService, PrivacyMonitorService>();
        services.AddSingleton<ICaffeineService, CaffeineService>();
        services.AddSingleton<ISystemTelemetryService, SystemTelemetryService>();
        services.AddSingleton<IScreenCaptureService, ScreenCaptureOcrService>();
        services.AddSingleton<IStartupService, StartupRegistryService>();
        services.AddSingleton<ITrayIconService, Win32TrayIconService>();
        services.AddSingleton<IVirtualDesktopService, VirtualDesktopService>();

        // Spotlight coordinator & overlays
        services.AddSingleton(sp => new SpotlightSearchCoordinator(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IInstalledAppsService>(),
            sp.GetRequiredService<IEverythingSearchService>(),
            sp.GetRequiredService<IBrowserBookmarksService>(),
            sp.GetRequiredService<IClipboardHistoryService>(),
            sp.GetRequiredService<ISnippetStore>(),
            sp.GetRequiredService<IWorkspaceService>(),
            sp.GetRequiredService<ITaskbarGuard>(),
            sp.GetRequiredService<ISystemStatusService>(),
            sp.GetRequiredService<IOsdBus>(),
            sp.GetRequiredService<FrecencyStore>(),
            shellActions.OpenSettings));

        // Pluggable Top-Bar Widgets (Left / Center / Right)
        services.AddSingleton<ITopBarWidget, SystemMenuWidget>();
        services.AddSingleton<ITopBarWidget, ActiveAppWidget>();
        services.AddSingleton<ITopBarWidget, WorkspacesWidget>();
        services.AddSingleton<ITopBarWidget, MediaNotchWidget>();
        services.AddSingleton<ITopBarWidget, TelemetryWidget>();
        services.AddSingleton<ITopBarWidget, AudioWidget>();
        services.AddSingleton<ITopBarWidget, BatteryWidget>();
        services.AddSingleton<ITopBarWidget, ControlCenterWidget>();
        services.AddSingleton<ITopBarWidget, ClockCalendarWidget>();

        // Shell windows & overlays
        services.AddSingleton<TopBarWindow>();
        services.AddSingleton<DockWindow>();
        services.AddSingleton<AltTabSwitcherWindow>();
        services.AddSingleton<SpotlightWindow>();
        services.AddSingleton<ClipboardHistoryWindow>();
        services.AddSingleton<ScratchpadWindow>();
        services.AddSingleton<CaptureSuiteCoordinator>();
        services.AddTransient<SettingsWindow>();

        return services.BuildServiceProvider();
    }
}
