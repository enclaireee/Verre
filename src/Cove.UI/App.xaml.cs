using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Ipc;
using Cove.Core.Theme;
using Cove.DesignSystem.Controls;
using Cove.Modules.Capture;
using Cove.Modules.MediaNotch;
using Cove.Modules.Scratchpad;
using Cove.Modules.Settings;
using Cove.Win32.Capture;
using Cove.Win32.Display;
using Cove.Win32.Shell;
using Cove.Win32.SystemInfo;
using Cove.Win32.Updates;

namespace Cove.UI;

/// <summary>
/// On-demand WPF Heavy-UI Helper process (Cove.UI.exe).
/// Hosts SettingsWindow, ScratchpadWindow, ScreenshotMarkupWindow, and QuickCaptureSuite.
/// Exits automatically when all helper windows close (ShutdownMode=OnLastWindowClose) so
/// WPF/D3D9 memory drops back to 0 MB whenever these windows are not open.
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _cts;

    private HelperSettingsStore? _settingsStore;
    private WindowEffectsService? _windowEffects;
    private WallpaperColorSampler? _wallpaperSampler;
    private BitmapIconCache? _iconCache;
    private IpcOsdBusProxy? _osdBus;
    private IpcScreenshotLandingBusProxy? _screenshotBus;
    private HelperClipboardAdapter? _clipboard;
    private ScreenCaptureOcrService? _screenCapture;
    private StartupRegistryService? _startupService;
    private AppUpdateService? _updateService;
    private IpcTaskbarGuardProxy? _taskbarGuard;
    private IpcWorkspaceServiceProxy? _workspaceProxy;
    private IpcShellActionsProxy? _shellActions;
    private CaptureSuiteCoordinator? _captureSuite;

    private SettingsWindow? _settingsWindow;
    private ScratchpadWindow? _scratchpadWindow;
    private ScreenshotMarkupWindow? _markupWindow;
    private ThemeSample _cachedWallpaperSample = CoveThemePalette.DefaultStartupSample;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string initialCommand = BuildCommandFromArgs(e.Args);

        bool createdNew;
        try
        {
            _singleInstanceMutex = new Mutex(initiallyOwned: true, CoveIpcProtocol.UiHelperMutexName, out createdNew);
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
            ForwardToRunningHelper(initialCommand);
            Shutdown(0);
            return;
        }

        _ownsMutex = true;
        _cts = new CancellationTokenSource();

        var logger = new HelperNullLogger();
        _settingsStore = new HelperSettingsStore();
        _windowEffects = new WindowEffectsService();
        WindowEffectsBridge.Register(_windowEffects);

        _wallpaperSampler = new WallpaperColorSampler(logger);
        _iconCache = new BitmapIconCache(new Win32IconProvider());
        _osdBus = new IpcOsdBusProxy();
        _screenshotBus = new IpcScreenshotLandingBusProxy();
        _clipboard = new HelperClipboardAdapter();
        _screenCapture = new ScreenCaptureOcrService(logger);
        _startupService = new StartupRegistryService();
        _updateService = new AppUpdateService(_settingsStore, _osdBus, logger, isTryMode: false);
        _taskbarGuard = new IpcTaskbarGuardProxy(_settingsStore);
        _workspaceProxy = new IpcWorkspaceServiceProxy();
        _shellActions = new IpcShellActionsProxy(this);
        _captureSuite = new CaptureSuiteCoordinator(_screenCapture, _windowEffects, _clipboard, _settingsStore, _osdBus, _screenshotBus);

        // Apply instant startup theme tokens, then refine asynchronously from wallpaper
        AdaptiveThemeManager.Apply(Resources, _cachedWallpaperSample, _settingsStore.Current.Theme);
        _settingsStore.SettingsChanged += (_, updated) =>
            Dispatcher.BeginInvoke(() => AdaptiveThemeManager.Apply(Resources, _cachedWallpaperSample, updated.Theme));

        _ = Task.Run(() =>
        {
            try
            {
                var sample = _wallpaperSampler.SamplePrimaryMonitor();
                _cachedWallpaperSample = sample;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_settingsStore is not null)
                        AdaptiveThemeManager.Apply(Resources, sample, _settingsStore.Current.Theme);
                });
            }
            catch { }
        });

        _ = RunHelperIpcLoopAsync(_cts.Token);

        HandleCommand(initialCommand);
    }

    private static string BuildCommandFromArgs(string[] args)
    {
        if (args.Length == 0)
            return CoveIpcProtocol.CmdOpenSettings;

        string flag = args[0].Trim();
        if (string.Equals(flag, "--markup", StringComparison.OrdinalIgnoreCase) && args.Length >= 2)
            return CoveIpcProtocol.CmdOpenMarkupPrefix + args[1];

        if (string.Equals(flag, "--settings", StringComparison.OrdinalIgnoreCase) && args.Length >= 2)
            return $"{CoveIpcProtocol.CmdOpenSettings}|{args[1]}";

        return flag.ToLowerInvariant();
    }

    private static void ForwardToRunningHelper(string cmd)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", CoveIpcProtocol.UiHelperPipeName, PipeDirection.Out);
            client.Connect(timeout: 800);
            byte[] bytes = Encoding.UTF8.GetBytes(cmd);
            client.Write(bytes, 0, bytes.Length);
            client.Flush();
        }
        catch { }
    }

    private async Task RunHelperIpcLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    CoveIpcProtocol.UiHelperPipeName,
                    PipeDirection.In,
                    maxNumberOfServerInstances: 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string cmd = (await reader.ReadToEndAsync(ct).ConfigureAwait(false)).Trim();
                if (!string.IsNullOrEmpty(cmd))
                    _ = Dispatcher.BeginInvoke(() => HandleCommand(cmd));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(120, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private void HandleCommand(string raw)
    {
        if (raw.StartsWith(CoveIpcProtocol.CmdOpenMarkupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            OpenMarkup(raw[CoveIpcProtocol.CmdOpenMarkupPrefix.Length..]);
            return;
        }

        if (raw.StartsWith(CoveIpcProtocol.CmdOpenSettings + "|", StringComparison.OrdinalIgnoreCase))
        {
            OpenSettings(raw[(CoveIpcProtocol.CmdOpenSettings.Length + 1)..]);
            return;
        }

        switch (raw.ToLowerInvariant())
        {
            case CoveIpcProtocol.CmdCloseSettings:
                _settingsWindow?.Close();
                break;
            case CoveIpcProtocol.CmdOpenScratchpad:
                OpenScratchpad();
                break;
            case CoveIpcProtocol.CmdStartOcr:
                StartOcrCapture();
                break;
            case CoveIpcProtocol.CmdStartColorPicker:
                StartColorPicker();
                break;
            case CoveIpcProtocol.CmdStartRegionCapture:
                StartRegionCapture();
                break;
            case CoveIpcProtocol.CmdCloseAll:
                Shutdown(0);
                break;
            default:
                OpenSettings(null);
                break;
        }
    }

    internal void OpenSettings(string? section)
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.SelectSectionById(section);
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            _settingsStore!,
            _taskbarGuard!,
            _workspaceProxy!,
            _startupService!,
            _updateService!,
            _shellActions!,
            _iconCache!,
            ShellWidgetCatalog.BuiltIn);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.SelectSectionById(section);
        _settingsWindow.Show();
        _settingsWindow.Topmost = true;
        _settingsWindow.Activate();
        _settingsWindow.Topmost = false;
    }

    internal void OpenScratchpad()
    {
        if (_scratchpadWindow is { IsLoaded: true })
        {
            _scratchpadWindow.Toggle();
            return;
        }

        _scratchpadWindow = new ScratchpadWindow(_settingsStore!, _clipboard!, _osdBus!)
        {
            CloseOnDismiss = true
        };
        _scratchpadWindow.Closed += (_, _) => _scratchpadWindow = null;
        _scratchpadWindow.Toggle();
    }

    internal void OpenMarkup(string imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return;

        if (_markupWindow is { IsLoaded: true })
            _markupWindow.Close();

        _markupWindow = new ScreenshotMarkupWindow(imagePath, _clipboard!, _osdBus!, exportedPath =>
        {
            if (File.Exists(exportedPath))
            {
                _screenshotBus?.Publish(new ScreenshotLandingItem(
                    Guid.NewGuid().ToString("N"),
                    exportedPath,
                    0, 0, "Cove Markup", DateTimeOffset.UtcNow));
            }
        });
        _markupWindow.Closed += (_, _) => _markupWindow = null;
        _markupWindow.Show();
        _markupWindow.Activate();
    }

    internal void StartOcrCapture() => _captureSuite?.StartOcrCapture();
    internal void StartColorPicker() => _captureSuite?.StartColorPicker();
    internal void StartRegionCapture() => _captureSuite?.StartRegionCapture();

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _cts?.Cancel();
            _captureSuite?.Dispose();
            _updateService?.Dispose();
            _settingsStore?.Dispose();
        }
        finally
        {
            _cts?.Dispose();
            if (_ownsMutex)
            {
                try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
                _ownsMutex = false;
            }
            _singleInstanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}
