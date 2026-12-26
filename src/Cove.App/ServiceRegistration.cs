using Microsoft.Extensions.DependencyInjection;
using Cove.App.Logging;
using Cove.Core.Calendar;
using Cove.Core.Clipboard;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Lyrics;
using Cove.Core.Notifications;
using Cove.Core.Osd;
using Cove.Core.Spotlight;
using Cove.Modules.ActiveApp;
using Cove.Modules.AiUsage;
using Cove.Modules.AltTab;
using Cove.Modules.Audio;
using Cove.Modules.Battery;
using Cove.Modules.Capture;
using Cove.Modules.Clipboard;
using Cove.Modules.ClockCalendar;
using Cove.Modules.ControlCenter;
using Cove.Modules.Dock;
using Cove.Modules.MediaNotch;
using Cove.Modules.Scratchpad;
using Cove.Modules.Settings;
using Cove.Modules.Spotlight;
using Cove.Modules.SystemMenu;
using Cove.Modules.SystemTray;
using Cove.Modules.Telemetry;
using Cove.Modules.Workspaces;
using Cove.Win32.Audio;
using Cove.Win32.Capture;
using Cove.Win32.Clipboard;
using Cove.Win32.Display;
using Cove.Win32.Input;
using Cove.Win32.Media;
using Cove.Win32.Notifications;
using Cove.Win32.Search;
using Cove.Win32.Shell;
using Cove.Win32.SystemInfo;
using Cove.Win32.Updates;
using Cove.Win32.Workspaces;

namespace Cove.App;

/// <summary>
/// Central composition root. To add a new top-bar widget, register one line under
/// "Pluggable Top-Bar Widgets" below — zero changes needed in existing modules.
/// </summary>
public static class ServiceRegistration
{
    public static ServiceProvider Build(IShellActions shellActions, bool isTryMode = false)
    {
        var services = new ServiceCollection();

        // Core services
        services.AddSingleton<IShellLogger, FileShellLogger>();
        services.AddSingleton<ISettingsStore>(_ => new JsonSettingsStore());
        services.AddSingleton<IShellActions>(shellActions);
        services.AddSingleton<ILyricsProvider, LrcLibProvider>();
        services.AddSingleton<IOsdBus, OsdBus>();
        services.AddSingleton<IScreenshotLandingBus, ScreenshotLandingBus>();
        services.AddSingleton<ICalendarAndTodoService>(sp => new CalendarAndTodoStore(sp.GetRequiredService<ISettingsStore>()));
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
        services.AddSingleton<Cove.DesignSystem.Controls.IBitmapIconCache, Cove.DesignSystem.Controls.BitmapIconCache>();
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
        services.AddSingleton<IOtpNotificationService, WindowsNotificationOtpService>();
        services.AddSingleton<ISystemTrayHostService, SystemTrayHostService>();
        services.AddSingleton<ICaffeineService, CaffeineService>();
        services.AddSingleton<ISystemTelemetryService, SystemTelemetryService>();
        services.AddSingleton<IAiUsageService, AiUsageMonitorService>();
        services.AddSingleton<IAppUpdateService>(sp => new AppUpdateService(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IOsdBus>(),
            sp.GetRequiredService<IShellLogger>(),
            isTryMode));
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
            shellActions.OpenSettings,
            shellActions.RequestRestart));

        // Pluggable Top-Bar Widgets (Left / Center / Right)
        services.AddSingleton<ITopBarWidget, SystemMenuWidget>();
        services.AddSingleton<ITopBarWidget, ActiveAppWidget>();
        services.AddSingleton<ITopBarWidget, WorkspacesWidget>();
        services.AddSingleton<ITopBarWidget, MediaNotchWidget>();
        services.AddSingleton<ITopBarWidget, TelemetryWidget>();
        services.AddSingleton<ITopBarWidget, AiUsageWidget>();
        services.AddSingleton<ITopBarWidget, SystemTrayWidget>();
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
