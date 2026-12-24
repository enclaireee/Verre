using System.Diagnostics;
using System.Drawing;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;
using Verre.Modules.Dock;
using Verre.Modules.Settings;
using WinForms = System.Windows.Forms;

namespace Verre.App;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\Verre.Shell.SingleInstance";
    private const string ActivateSignalName = @"Local\Verre.Shell.OpenSettings";

    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private EventWaitHandle? _activateSignal;
    private RegisteredWaitHandle? _activateWaitHandle;
    private ServiceProvider? _services;
    private WinForms.NotifyIcon? _trayIcon;
    private CancellationTokenSource? _cts;
    private TopBarWindow? _topBar;
    private DockWindow? _dock;
    private SettingsWindow? _settingsWindow;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Enforce strict single-instance execution so multiple Verre bars/AppBars never stack.
        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
        }
        catch (AbandonedMutexException ex)
        {
            _singleInstanceMutex = ex.Mutex;
            createdNew = true;
        }

        if (!createdNew)
        {
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;

            // Signal the running instance to open/focus Settings so launching Verre again gives clear feedback.
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ActivateSignalName);
                signal.Set();
            }
            catch
            {
                // Existing instance may still be starting or shutting down.
            }

            Shutdown();
            return;
        }

        _ownsSingleInstanceMutex = true;
        _activateSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateSignalName);
        _activateWaitHandle = ThreadPool.RegisterWaitForSingleObject(
            _activateSignal,
            (_, _) => OpenSettingsWindow(),
            state: null,
            millisecondsTimeOutInterval: -1,
            executeOnlyOnce: false);

        _cts = new CancellationTokenSource();

        // Guarantee native taskbar restoration on any unhandled UI exception
        DispatcherUnhandledException += (_, args) =>
        {
            _services?.GetService<ITaskbarGuard>()?.RestoreNativeTaskbar();
            _services?.GetService<IShellLogger>()?.Error(nameof(App), "Unhandled UI exception", args.Exception);
        };

        _services = ServiceRegistration.Build(OpenSettingsWindow, RequestQuit);

        var settingsStore = _services.GetRequiredService<ISettingsStore>();
        var wallpaperSampler = _services.GetRequiredService<IWallpaperSampler>();
        var taskbarGuard = _services.GetRequiredService<ITaskbarGuard>();
        var fullscreenDetector = _services.GetRequiredService<IFullscreenDetector>();
        var logger = _services.GetRequiredService<IShellLogger>();

        // 1. Sample wallpaper and hydrate adaptive Tahoe Liquid Rim tokens
        ApplyAdaptiveTheme(wallpaperSampler, settingsStore.Current);
        settingsStore.SettingsChanged += (_, updated) =>
            Dispatcher.BeginInvoke(() =>
            {
                ApplyAdaptiveTheme(wallpaperSampler, updated);
                SyncTaskbarReplacement(taskbarGuard, updated);
            });

        SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.Color or UserPreferenceCategory.General)
                Dispatcher.BeginInvoke(() => ApplyAdaptiveTheme(wallpaperSampler, settingsStore.Current));
        };

        SystemEvents.DisplaySettingsChanged += (_, _) =>
        {
            _topBar?.ReapplyLayout();
            _dock?.Dispatcher.BeginInvoke(() => _dock.RepositionCentered());
        };

        SystemEvents.SessionSwitch += (_, args) =>
        {
            if (args.Reason == SessionSwitchReason.SessionUnlock)
                _topBar?.ReapplyLayout();
        };

        // 2. Initialize persistent system tray safety icon
        SetupTrayIcon(settingsStore, taskbarGuard);

        // 3. Launch minimal Top Bar + Bottom Dock replacement
        _topBar = _services.GetRequiredService<TopBarWindow>();
        _topBar.Show();
        await _topBar.MountAndStartWidgetsAsync(_cts.Token);

        _dock = _services.GetRequiredService<DockWindow>();
        await _dock.StartAsync(_cts.Token);

        // 4. Safely replace Windows taskbar if enabled in settings
        SyncTaskbarReplacement(taskbarGuard, settingsStore.Current);

        // 5. Fullscreen game/video detector
        fullscreenDetector.FullscreenStateChanged += (_, isFullscreen) =>
        {
            _topBar?.SetFullscreenHidden(isFullscreen);
            _dock?.SetFullscreenHidden(isFullscreen);
        };
        fullscreenDetector.Start();

        if (e.Args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase)))
        {
            OpenSettingsWindow();
        }

        logger.Info(nameof(App), "Verre Shell started cleanly.");
    }

    private void ApplyAdaptiveTheme(IWallpaperSampler sampler, ShellSettings settings)
    {
        var sample = sampler.SamplePrimaryMonitor();
        AdaptiveThemeManager.Apply(Resources, sample, settings.Theme);
    }

    private static void SyncTaskbarReplacement(ITaskbarGuard guard, ShellSettings settings)
    {
        if (settings.Dock.Enabled && settings.Dock.ReplaceWindowsTaskbar)
        {
            if (!guard.IsNativeTaskbarHidden)
                guard.HideNativeTaskbar();
        }
        else if (guard.IsNativeTaskbarHidden)
        {
            guard.RestoreNativeTaskbar();
        }
    }

    private void SetupTrayIcon(ISettingsStore settingsStore, ITaskbarGuard taskbarGuard)
    {
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Open Settings…", null, (_, _) => OpenSettingsWindow());
        menu.Items.Add("Open settings.json", null, (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(settingsStore.SettingsFilePath) { UseShellExecute = true }); } catch { }
        });
        menu.Items.Add("Reload settings.json", null, (_, _) => settingsStore.Reload());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Toggle Native Taskbar (Ctrl+Alt+Shift+T)", null, (_, _) => taskbarGuard.ToggleNativeTaskbar());
        menu.Items.Add("Restore Native Taskbar Now", null, (_, _) => taskbarGuard.RestoreNativeTaskbar());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Quit Verre (Restores Taskbar)", null, (_, _) => RequestQuit());

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = CreateMinimalPrismIcon(),
            Text = "Verre Shell — Click for Settings, right-click for menu",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => OpenSettingsWindow();
    }

    private static Icon CreateMinimalPrismIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        using var pen = new Pen(Color.FromArgb(245, 247, 250), 2.8f);
        PointF[] diamond = [new(16, 3), new(29, 16), new(16, 29), new(3, 16)];
        g.DrawPolygon(pen, diamond);
        nint hIcon = bmp.GetHicon();
        return (Icon)Icon.FromHandle(hIcon).Clone();
    }

    private void OpenSettingsWindow()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_services is null) return;
            if (_settingsWindow is { IsLoaded: true })
            {
                if (_settingsWindow.WindowState == WindowState.Minimized)
                    _settingsWindow.WindowState = WindowState.Normal;
                _settingsWindow.Activate();
                return;
            }

            _settingsWindow = _services.GetRequiredService<SettingsWindow>();
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
            _settingsWindow.Topmost = true;
            _settingsWindow.Activate();
            _settingsWindow.Topmost = false;
        });
    }

    private void RequestQuit()
    {
        Dispatcher.BeginInvoke(() => Shutdown());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (!_ownsSingleInstanceMutex)
                return;

            _cts?.Cancel();
            _services?.GetService<ITaskbarGuard>()?.RestoreNativeTaskbar();
            _topBar?.Close();
            _dock?.Dispose();
            if (_trayIcon is not null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            _services?.Dispose();
        }
        finally
        {
            _activateWaitHandle?.Unregister(null);
            _activateWaitHandle = null;
            _activateSignal?.Dispose();
            _activateSignal = null;

            if (_ownsSingleInstanceMutex)
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
                _ownsSingleInstanceMutex = false;
            }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;

            base.OnExit(e);
        }
    }
}
