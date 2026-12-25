namespace Cove.Core.Contracts;

public readonly record struct ScreenRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

public enum WindowSnapDirection
{
    Left,
    Right,
    Up,
    Down,
    Center,
    Maximize
}

public sealed record WorkspaceWindowInfo(
    nint Handle,
    int ProcessId,
    string AppName,
    string WindowTitle,
    string? ExecutablePath,
    int WorkspaceIndex,
    bool IsSticky,
    bool IsFloating,
    bool IsMinimized,
    bool IsCloaked,
    bool IsFocused);

public sealed record WorkspaceInfo(
    int Index,
    string Label,
    bool IsActive,
    bool IsOccupied,
    bool IsAutoTiling,
    int WindowCount);

public sealed record WorkspaceSnapshot(
    int ActiveWorkspace,
    IReadOnlyList<WorkspaceInfo> Workspaces,
    IReadOnlyList<WorkspaceWindowInfo> AllWindows);

public interface IWorkspaceService : IDisposable
{
    int ActiveWorkspace { get; }
    WorkspaceSnapshot GetSnapshot();
    event EventHandler<WorkspaceSnapshot>? WorkspaceChanged;

    void Start();
    void SwitchToWorkspace(int workspaceOneBased);
    void SwitchRelative(int delta);
    void MoveWindowToWorkspace(nint hwnd, int workspaceOneBased, bool follow);
    void MoveForegroundToWorkspace(int workspaceOneBased);
    void ToggleSticky(nint hwnd);
    void ToggleStickyForeground();
    void ToggleAutoTiling(int? workspaceOneBased = null);
    void ToggleFloating(nint hwnd);
    void ToggleFloatingForeground();
    void SnapForegroundWindow(WindowSnapDirection direction);
    void RetileCurrentWorkspace();
    void ActivateWindow(nint hwnd);
    void CloseWindow(nint hwnd);
    void MinimizeWindow(nint hwnd);
    void RestoreAllWindows();
    void RenameWorkspace(int workspaceOneBased, string? name);
    byte[]? GetCachedThumbnailPng(nint hwnd);
    int? GetWorkspaceForWindow(nint hwnd);
    bool IsWindowOnActiveWorkspace(nint hwnd);
    IReadOnlyList<WorkspaceWindowInfo> GetSwitcherWindows(bool allWorkspaces, string? sameAppExecutable = null);
}

public enum OsdKind
{
    Volume,
    Brightness,
    Workspace,
    AutoTile,
    Caffeine,
    CapsLock,
    Toast
}

public sealed record OsdNotification(
    OsdKind Kind,
    string IconGlyph,
    string Title,
    string? Subtitle = null,
    double? Progress01 = null,
    int DurationMs = 1200);

public interface IOsdBus
{
    event EventHandler<OsdNotification>? Notified;
    void Publish(OsdNotification notification);
}

public sealed record DisplayMonitorInfo(
    nint Handle,
    string DeviceName,
    bool IsPrimary,
    ScreenRect BoundsPx,
    ScreenRect WorkAreaPx,
    double DpiScale);

public interface IWindowEffectsService
{
    void ApplyToolWindowStyle(nint hwnd, bool noActivate = false, bool clickThrough = false);
    void SetRoundedCorners(nint hwnd, bool round = true);
    void EnableAcrylicBlur(nint hwnd, byte alpha, byte r, byte g, byte b);
    void DisableBlur(nint hwnd);
    void ForceFocusWindow(nint hwnd);
    DisplayMonitorInfo GetPrimaryMonitor();
    DisplayMonitorInfo GetMonitorForCursor();
    DisplayMonitorInfo GetMonitorByHandle(nint monitorHandle);
    IReadOnlyList<DisplayMonitorInfo> GetAllMonitors();
    nint RegisterDwmThumbnail(nint destinationHwnd, nint sourceHwnd);
    bool UpdateDwmThumbnail(nint thumbnailHandle, ScreenRect destinationRectPx, byte opacity = 255, ScreenRect? sourceRectPx = null);
    bool TryQueryDwmThumbnailSourceSize(nint thumbnailHandle, out int width, out int height);
    void UnregisterDwmThumbnail(nint thumbnailHandle);
    byte[]? CaptureWindowThumbnailPng(nint sourceHwnd, int maxWidth = 360);
}
