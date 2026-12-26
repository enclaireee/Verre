using Cove.App.Logging;
using Cove.Core.Calendar;
using Cove.Core.Clipboard;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Focus;
using Cove.Core.Ipc;
using Cove.Core.Lyrics;
using Cove.Core.Notifications;
using Cove.Core.Osd;
using Cove.Core.Spotlight;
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
using Microsoft.Extensions.DependencyInjection;

namespace Cove.App;

/// <summary>
/// Central composition root for the zero-WPF Cove.exe shell.
/// Wires pure Cove.Core domain engines and isolated Cove.Win32 OS services only —
/// zero PresentationCore, PresentationFramework, or WindowsBase dependencies.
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
        services.AddSingleton<IUiHelperService, UiHelperClient>();
        services.AddSingleton<ITrayIconService, Win32TrayIconService>();
        services.AddSingleton<IVirtualDesktopService, VirtualDesktopService>();

        // Pure Core Spotlight search coordinator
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

        return services.BuildServiceProvider();
    }
}
