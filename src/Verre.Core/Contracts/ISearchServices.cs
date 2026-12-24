namespace Verre.Core.Contracts;

public sealed record InstalledAppEntry(
    string Id,
    string Name,
    string LaunchTarget,
    string? IconPath,
    string? WorkingDirectory,
    bool IsUwpApp,
    string? Keywords = null);

public interface IInstalledAppsService : IDisposable
{
    IReadOnlyList<InstalledAppEntry> GetApps();
    void RefreshAsync();
    void Launch(InstalledAppEntry app, bool runAsAdmin = false);
}

public sealed record BrowserBookmarkEntry(
    string Id,
    string Title,
    string Url,
    string BrowserName,
    string FolderName);

public interface IBrowserBookmarksService
{
    IReadOnlyList<BrowserBookmarkEntry> GetBookmarks();
}
