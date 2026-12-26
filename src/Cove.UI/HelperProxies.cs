using System.Windows;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Ipc;
using Cove.Win32.Shell;

namespace Cove.UI;

internal sealed class HelperNullLogger : IShellLogger
{
    public void Info(string source, string message) { }
    public void Warn(string source, string message) { }
    public void Error(string source, string message, Exception? ex = null) { }
}

/// <summary>
/// Wraps JsonSettingsStore in Cove.UI.exe so slider drags stream lightweight
/// settings-preview IPC frames to Cove.exe immediately while Save/PersistCurrent
/// writes %APPDATA%\Cove\settings.json atomically.
/// </summary>
internal sealed class HelperSettingsStore : ISettingsStore
{
    private readonly JsonSettingsStore _inner = new();

    public string SettingsFilePath => _inner.SettingsFilePath;
    public ShellSettings Current => _inner.Current;

    public event EventHandler<ShellSettings>? SettingsChanged
    {
        add => _inner.SettingsChanged += value;
        remove => _inner.SettingsChanged -= value;
    }

    public void Save(ShellSettings settings)
    {
        _inner.Save(settings);
        SendPreviewAsync(settings);
    }

    public void NotifyPreview(ShellSettings settings)
    {
        _inner.NotifyPreview(settings);
        SendPreviewAsync(settings);
    }

    public void PersistCurrent() => _inner.PersistCurrent();
    public void Reload() => _inner.Reload();

    private static void SendPreviewAsync(ShellSettings settings)
    {
        string payload = CoveIpcProtocol.EncodeSettingsPreview(settings);
        _ = Task.Run(() => UiHelperClient.TrySendToShell(payload, timeoutMs: 120));
    }

    public void Dispose() => _inner.Dispose();
}

internal sealed class IpcOsdBusProxy : IOsdBus
{
    public event EventHandler<OsdNotification>? Notified;

    public void Publish(OsdNotification notification)
    {
        Notified?.Invoke(this, notification);
        string payload = CoveIpcProtocol.EncodeOsd(notification);
        _ = Task.Run(() => UiHelperClient.TrySendToShell(payload, timeoutMs: 150));
    }
}

internal sealed class IpcScreenshotLandingBusProxy : IScreenshotLandingBus
{
    public event EventHandler<ScreenshotLandingItem>? ScreenshotLanded;

    public void Publish(ScreenshotLandingItem item)
    {
        ScreenshotLanded?.Invoke(this, item);
        string payload = CoveIpcProtocol.EncodeScreenshotLanded(item);
        _ = Task.Run(() => UiHelperClient.TrySendToShell(payload, timeoutMs: 150));
    }
}

internal sealed class IpcShellActionsProxy(App helperApp) : IShellActions
{
    private static void SendAction(string name) =>
        _ = Task.Run(() => UiHelperClient.TrySendToShell(CoveIpcProtocol.PrefixShellAction + name, timeoutMs: 250));

    public void OpenSpotlight() => SendAction("open-spotlight");
    public void OpenClipboard() => SendAction("open-clipboard");
    public void OpenScratchpad() => helperApp.Dispatcher.BeginInvoke(() => helperApp.OpenScratchpad());
    public void StartOcrCapture() => helperApp.Dispatcher.BeginInvoke(() => helperApp.StartOcrCapture());
    public void StartColorPicker() => helperApp.Dispatcher.BeginInvoke(() => helperApp.StartColorPicker());
    public void StartRegionCapture() => helperApp.Dispatcher.BeginInvoke(() => helperApp.StartRegionCapture());
    public void OpenScreenshotMarkup(string imagePath) => helperApp.Dispatcher.BeginInvoke(() => helperApp.OpenMarkup(imagePath));
    public void OpenSettings() => helperApp.Dispatcher.BeginInvoke(() => helperApp.OpenSettings(null));
    public void RequestRestart() => SendAction("restart");
    public void RequestQuit() => SendAction("quit");
}

internal sealed class IpcTaskbarGuardProxy(ISettingsStore settingsStore) : ITaskbarGuard
{
    public bool IsNativeTaskbarHidden => settingsStore.Current.Dock.Enabled && settingsStore.Current.Dock.ReplaceWindowsTaskbar;

    public void HideNativeTaskbar() => Send("hide-taskbar");
    public void RestoreNativeTaskbar() => Send("restore-taskbar");
    public void ToggleNativeTaskbar() => Send("toggle-taskbar");
    public void ReapplyWorkAreaIfHidden(bool refreshClippedMaximized = false) { }
    public void ResyncAfterExplorerRestart() { }
    public void Dispose() { }

    private static void Send(string action) =>
        _ = Task.Run(() => UiHelperClient.TrySendToShell(CoveIpcProtocol.PrefixShellAction + action, timeoutMs: 250));
}

internal sealed class IpcWorkspaceServiceProxy : IWorkspaceService
{
    public int ActiveWorkspace => 1;
    public event EventHandler<WorkspaceSnapshot>? WorkspaceChanged { add { } remove { } }
    public WorkspaceSnapshot GetSnapshot() => new(1, Array.Empty<WorkspaceInfo>(), Array.Empty<WorkspaceWindowInfo>());
    public void Start() { }
    public void SwitchToWorkspace(int workspaceOneBased) { }
    public void SwitchRelative(int delta) { }
    public void MoveWindowToWorkspace(nint hwnd, int workspaceOneBased, bool follow) { }
    public void MoveForegroundToWorkspace(int workspaceOneBased) { }
    public void ToggleSticky(nint hwnd) { }
    public void ToggleStickyForeground() { }
    public void ToggleAutoTiling(int? workspaceOneBased = null) =>
        _ = Task.Run(() => UiHelperClient.TrySendToShell(CoveIpcProtocol.PrefixShellAction + "toggle-autotile", timeoutMs: 250));
    public void ToggleFloating(nint hwnd) { }
    public void ToggleFloatingForeground() { }
    public void SnapForegroundWindow(WindowSnapDirection direction) { }
    public void RetileCurrentWorkspace() { }
    public void ActivateWindow(nint hwnd) { }
    public void CloseWindow(nint hwnd) { }
    public void MinimizeWindow(nint hwnd) { }
    public void RestoreAllWindows() =>
        _ = Task.Run(() => UiHelperClient.TrySendToShell(CoveIpcProtocol.PrefixShellAction + "restore-workspaces", timeoutMs: 250));
    public void RenameWorkspace(int workspaceOneBased, string? name) { }
    public byte[]? GetCachedThumbnailPng(nint hwnd) => null;
    public int? GetWorkspaceForWindow(nint hwnd) => null;
    public bool IsWindowOnActiveWorkspace(nint hwnd) => true;
    public IReadOnlyList<WorkspaceWindowInfo> GetSwitcherWindows(bool allWorkspaces, string? sameAppExecutable = null) =>
        Array.Empty<WorkspaceWindowInfo>();
    public void Dispose() { }
}

/// <summary>
/// Minimal WPF Clipboard adapter for Cove.UI.exe (CopyText / CopyImageFile without running a background clipboard monitor).
/// </summary>
internal sealed class HelperClipboardAdapter : IClipboardHistoryService
{
    public event EventHandler? HistoryChanged { add { } remove { } }
    public bool IsPaused { get; set; }
    public void Start() { }
    public void RememberForegroundBeforePopup() { }
    public IReadOnlyList<ClipboardEntry> GetEntries() => Array.Empty<ClipboardEntry>();
    public void TogglePin(string id) { }
    public void DeleteEntry(string id) { }
    public void ClearUnpinned() { }
    public void PasteEntry(ClipboardEntry entry, bool plainTextOnly = false) { }
    public void PasteTextDirectly(string text) => CopyText(text);

    public void CopyText(string text)
    {
        try
        {
            Application.Current?.Dispatcher.Invoke(() => System.Windows.Clipboard.SetText(text));
        }
        catch { }
    }

    public void CopyImageFile(string imagePath)
    {
        try
        {
            if (!System.IO.File.Exists(imagePath)) return;
            Application.Current?.Dispatcher.Invoke(() =>
            {
                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(imagePath);
                bmp.EndInit();
                bmp.Freeze();
                System.Windows.Clipboard.SetImage(bmp);
            });
        }
        catch { }
    }

    public void Dispose() { }
}
