using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Verre.Core.Contracts;
using Windows.Management.Deployment;

namespace Verre.Win32.Search;

/// <summary>
/// Fast in-memory installed application catalog combining Start Menu .lnk shortcuts,
/// Registry App Paths, and Windows 11 UWP/MSIX Store Apps with live FileSystemWatcher updates.
/// </summary>
public sealed class InstalledAppsService : IInstalledAppsService
{
    private readonly IShellLogger _logger;
    private readonly List<FileSystemWatcher> _watchers = new();
    private volatile IReadOnlyList<InstalledAppEntry> _apps = Array.Empty<InstalledAppEntry>();
    private Timer? _debounceTimer;
    private bool _disposed;

    public InstalledAppsService(IShellLogger logger)
    {
        _logger = logger;
        SetupWatchers();
        RefreshAsync();
    }

    public IReadOnlyList<InstalledAppEntry> GetApps() => _apps;

    public void RefreshAsync()
    {
        _ = Task.Run(BuildIndexAsync);
    }

    public void Launch(InstalledAppEntry app, bool runAsAdmin = false)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = app.IsUwpApp ? "explorer.exe" : app.LaunchTarget,
                Arguments = app.IsUwpApp ? app.LaunchTarget : string.Empty,
                WorkingDirectory = !string.IsNullOrWhiteSpace(app.WorkingDirectory) && Directory.Exists(app.WorkingDirectory)
                    ? app.WorkingDirectory
                    : string.Empty,
                UseShellExecute = true
            };

            if (runAsAdmin && !app.IsUwpApp)
                psi.Verb = "runas";

            Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(InstalledAppsService), $"Could not launch '{app.Name}': {ex.Message}");
        }
    }

    private async Task BuildIndexAsync()
    {
        try
        {
            var byName = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);

            // 1. Start Menu .lnk shortcuts (User + Common)
            string[] startMenuRoots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            ];

            foreach (string root in startMenuRoots)
            {
                if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
                IEnumerable<string> links;
                try
                {
                    links = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
                }
                catch { continue; }

                foreach (string lnk in links)
                {
                    string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                    if (string.IsNullOrWhiteSpace(name) || IsNoiseShortcut(name))
                        continue;

                    string? resolved = TryResolveShortcutTarget(lnk);
                    if (!string.IsNullOrWhiteSpace(resolved) && IsNoiseTarget(resolved))
                        continue;

                    string iconPath = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : lnk;
                    string? workDir = !string.IsNullOrWhiteSpace(resolved) ? Path.GetDirectoryName(resolved) : null;

                    byName.TryAdd(name, new InstalledAppEntry(
                        Id: $"app:{name.ToLowerInvariant()}",
                        Name: name,
                        LaunchTarget: lnk,
                        IconPath: iconPath,
                        WorkingDirectory: workDir,
                        IsUwpApp: false));
                }
            }

            // 2. Registry App Paths (e.g., chrome, code, winword, verre)
            IndexRegistryAppPaths(Registry.CurrentUser, byName);
            IndexRegistryAppPaths(Registry.LocalMachine, byName);

            // Publish fast Start Menu + Registry apps immediately so Spotlight has instant results in <50ms
            _apps = byName.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();

            // 3. Windows 11 UWP / MSIX Store Apps (merged right after)
            await IndexUwpAppsAsync(byName).ConfigureAwait(false);

            _apps = byName.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _logger.Info(nameof(InstalledAppsService), $"Indexed {_apps.Count} installed apps.");
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(InstalledAppsService), $"App indexing failed: {ex.Message}");
        }
    }

    private static void IndexRegistryAppPaths(RegistryKey hive, Dictionary<string, InstalledAppEntry> byName)
    {
        try
        {
            using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
            if (key is null) return;

            foreach (string subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName);
                    string? rawPath = sub?.GetValue(null) as string;
                    if (string.IsNullOrWhiteSpace(rawPath)) continue;

                    string clean = rawPath.Trim().Trim('"');
                    if (!File.Exists(clean)) continue;

                    string name = Path.GetFileNameWithoutExtension(subName);
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    string friendly = char.ToUpperInvariant(name[0]) + name[1..];

                    byName.TryAdd(friendly, new InstalledAppEntry(
                        Id: $"app:{friendly.ToLowerInvariant()}",
                        Name: friendly,
                        LaunchTarget: clean,
                        IconPath: clean,
                        WorkingDirectory: Path.GetDirectoryName(clean),
                        IsUwpApp: false));
                }
                catch { }
            }
        }
        catch { }
    }

    private static async Task IndexUwpAppsAsync(Dictionary<string, InstalledAppEntry> byName)
    {
        try
        {
            var pm = new PackageManager();
            foreach (var pkg in pm.FindPackagesForUser(string.Empty))
            {
                if (pkg.IsFramework || pkg.IsResourcePackage) continue;
                try
                {
                    var entries = await pkg.GetAppListEntriesAsync();
                    foreach (var entry in entries)
                    {
                        string display = entry.DisplayInfo?.DisplayName?.Trim() ?? string.Empty;
                        string aumid = entry.AppUserModelId?.Trim() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(display) || string.IsNullOrWhiteSpace(aumid))
                            continue;

                        if (IsNoiseShortcut(display))
                            continue;

                        byName.TryAdd(display, new InstalledAppEntry(
                            Id: $"uwp:{aumid.ToLowerInvariant()}",
                            Name: display,
                            LaunchTarget: $@"shell:AppsFolder\{aumid}",
                            IconPath: null,
                            WorkingDirectory: null,
                            IsUwpApp: true));
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static bool IsNoiseShortcut(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("uninstall") ||
               lower.Contains("readme") ||
               lower.Contains("help") ||
               lower.Contains("website") ||
               lower.Contains("documentation") ||
               lower.Contains("license");
    }

    private static bool IsNoiseTarget(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext is ".url" or ".chm" or ".txt" or ".html" or ".pdf";
    }

    private static string? TryResolveShortcutTarget(string lnkPath)
    {
        try
        {
            var shellLink = (IShellLinkW)new ShellLink();
            var persistFile = (IPersistFile)shellLink;
            persistFile.Load(lnkPath, 0);
            var sb = new StringBuilder(520);
            shellLink.GetPath(sb, sb.Capacity, nint.Zero, 0);
            string resolved = sb.ToString().Trim();
            return string.IsNullOrWhiteSpace(resolved) ? null : resolved;
        }
        catch
        {
            return null;
        }
    }

    private void SetupWatchers()
    {
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
        ];

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            try
            {
                var w = new FileSystemWatcher(root, "*.lnk")
                {
                    IncludeSubdirectories = true,
                    EnableRaisingEvents = true
                };
                w.Created += OnStartMenuChanged;
                w.Deleted += OnStartMenuChanged;
                w.Renamed += OnStartMenuChanged;
                _watchers.Add(w);
            }
            catch { }
        }
    }

    private void OnStartMenuChanged(object sender, FileSystemEventArgs e)
    {
        _debounceTimer?.Dispose();
        _debounceTimer = new Timer(_ => RefreshAsync(), null, 1500, Timeout.Infinite);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _debounceTimer?.Dispose();
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, nint pfd, uint fFlags);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
    }
}
