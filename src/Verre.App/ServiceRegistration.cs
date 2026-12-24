using Microsoft.Extensions.DependencyInjection;
using Verre.App.Logging;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Lyrics;
using Verre.Modules.ActiveApp;
using Verre.Modules.ControlCenter;
using Verre.Modules.Dock;
using Verre.Modules.MediaNotch;
using Verre.Modules.Settings;
using Verre.Modules.SystemMenu;
using Verre.Modules.Workspaces;
using Verre.Win32.Audio;
using Verre.Win32.Display;
using Verre.Win32.Media;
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
    public static ServiceProvider Build(Action openSettings, Action requestQuit)
    {
        var services = new ServiceCollection();

        // Core services
        services.AddSingleton<IShellLogger, FileShellLogger>();
        services.AddSingleton<ISettingsStore>(_ => new JsonSettingsStore());
        services.AddSingleton<ILyricsProvider, LrcLibProvider>();

        // Isolated Win32 OS interop implementations
        services.AddSingleton<AppBarManager>();
        services.AddSingleton<ITaskbarGuard, TaskbarGuard>();
        services.AddSingleton<IFullscreenDetector, FullscreenDetector>();
        services.AddSingleton<IWallpaperSampler, WallpaperColorSampler>();
        services.AddSingleton<IIconProvider, Win32IconProvider>();
        services.AddSingleton<IRunningAppsService, RunningAppsService>();
        services.AddSingleton<IMediaService, SmtcMediaService>();
        services.AddSingleton<IAudioMixerService, WasapiAudioService>();
        services.AddSingleton<IBrightnessService, MonitorBrightnessService>();
        services.AddSingleton<ISystemStatusService, SystemStatusService>();
        services.AddSingleton<IForegroundWindowService, ForegroundWindowService>();
        services.AddSingleton<IVirtualDesktopService, VirtualDesktopService>();

        // Pluggable Top-Bar Widgets (Left / Center / Right)
        services.AddSingleton<ITopBarWidget>(sp => new SystemMenuWidget(
            sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<ITaskbarGuard>(),
            sp.GetRequiredService<ISystemStatusService>(),
            openSettings,
            requestQuit));
        services.AddSingleton<ITopBarWidget, ActiveAppWidget>();
        services.AddSingleton<ITopBarWidget, WorkspacesWidget>();
        services.AddSingleton<ITopBarWidget, MediaNotchWidget>();
        services.AddSingleton<ITopBarWidget, ControlCenterWidget>();

        // Shell windows
        services.AddSingleton<TopBarWindow>();
        services.AddSingleton<DockWindow>();
        services.AddTransient<SettingsWindow>();

        return services.BuildServiceProvider();
    }
}
