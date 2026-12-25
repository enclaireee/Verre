using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Cove.Core.Contracts;
using Windows.Management.Deployment;

namespace Cove.Win32.Search;

/// <summary>
/// Fast in-memory installed application catalog combining Start Menu .lnk shortcuts,
/// Registry App Paths, essential Windows power tools, and UWP/MSIX Store Apps with
/// smart executable deduplication, alias keywords, and live FileSystemWatcher updates.
/// </summary>
public sealed class InstalledAppsService : IInstalledAppsService
{
    private static readonly Dictionary<string, string> BuiltInAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Google Chrome"] = "chrome browser web",
        ["Microsoft Edge"] = "edge browser web",
        ["Visual Studio Code"] = "vscode code editor",
        ["Windows PowerShell"] = "powershell ps shell terminal",
        ["PowerShell 7 (x64)"] = "powershell pwsh ps7 shell terminal",
        ["PowerShell"] = "pwsh ps shell terminal",
        ["Terminal"] = "wt windows terminal console shell cmd",
        ["Windows Terminal"] = "wt terminal console shell",
        ["Command Prompt"] = "cmd console terminal shell",
        ["File Explorer"] = "explorer files finder",
        ["Paint"] = "mspaint draw image",
        ["Notepad"] = "text editor",
        ["Calculator"] = "calc math",
        ["Task Manager"] = "taskmgr processes monitor",
        ["Control Panel"] = "control settings",
        ["Registry Editor"] = "regedit registry",
        ["Snipping Tool"] = "screenshot snip capture"
    };

    private static readonly Dictionary<string, string> RegistryExeToCanonicalName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mspaint"] = "Paint",
        ["chrome"] = "Google Chrome",
        ["msedge"] = "Microsoft Edge",
        ["code"] = "Visual Studio Code",
        ["wt"] = "Terminal",
        ["pbrush"] = "Paint"
    };

    private readonly IShellLogger _logger;
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly object _timerLock = new();
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private volatile IReadOnlyList<InstalledAppEntry> _apps = Array.Empty<InstalledAppEntry>();
    private Timer? _debounceTimer;
    private volatile bool _disposed;

    public InstalledAppsService(IShellLogger logger)
    {
        _logger = logger;
        _debounceTimer = new Timer(_ => RefreshAsync(), null, Timeout.Infinite, Timeout.Infinite);
        SetupWatchers();
        RefreshAsync();
    }

    public IReadOnlyList<InstalledAppEntry> GetApps() => _apps;

    public void RefreshAsync()
    {
        if (_disposed) return;
        _ = Task.Run(BuildIndexAsync);
    }

    public void Launch(InstalledAppEntry app, bool runAsAdmin = false)
    {
        try
        {
            string defaultWorkDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string workDir = !string.IsNullOrWhiteSpace(app.WorkingDirectory) && Directory.Exists(app.WorkingDirectory)
                ? app.WorkingDirectory
                : defaultWorkDir;

            var psi = new ProcessStartInfo
            {
                FileName = app.IsUwpApp ? "explorer.exe" : app.LaunchTarget,
                Arguments = app.IsUwpApp ? app.LaunchTarget : string.Empty,
                WorkingDirectory = app.IsUwpApp ? string.Empty : workDir,
                UseShellExecute = true
            };

            if (runAsAdmin && !app.IsUwpApp)
                psi.Verb = "runas";

            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(InstalledAppsService), $"Could not launch '{app.Name}': {ex.Message}");
        }
    }

    private async Task BuildIndexAsync()
    {
        if (_disposed) return;
        bool acquired = false;
        try
        {
            acquired = await _indexLock.WaitAsync(0).ConfigureAwait(false);
            if (!acquired || _disposed) return;

            var byName = new Dictionary<string, InstalledAppEntry>(StringComparer.OrdinalIgnoreCase);
            var byExePath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // 1. Start Menu .lnk shortcuts (User + Common) — reuse a single ShellLink COM object & buffer
            string[] startMenuRoots =
            [
                Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu)
            ];

            IShellLinkW? shellLink = null;
            IPersistFile? persistFile = null;
            var pathBuf = new StringBuilder(520);
            try
            {
                try
                {
                    shellLink = (IShellLinkW)new ShellLink();
                    persistFile = (IPersistFile)shellLink;
                }
                catch { }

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

                        string? resolved = TryResolveShortcutTarget(lnk, shellLink, persistFile, pathBuf);
                        if (!string.IsNullOrWhiteSpace(resolved) && IsNoiseTarget(resolved))
                            continue;

                        string iconPath = !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved) ? resolved : lnk;
                        string? workDir = !string.IsNullOrWhiteSpace(resolved) ? Path.GetDirectoryName(resolved) : null;
                        string? exeStem = !string.IsNullOrWhiteSpace(resolved) ? Path.GetFileNameWithoutExtension(resolved) : null;

                        if (byName.ContainsKey(name))
                            continue;

                        // Deduplicate different shortcuts pointing to the exact same executable (keep shorter cleaner name)
                        if (!string.IsNullOrWhiteSpace(resolved) && byExePath.TryGetValue(resolved, out string? existingName))
                        {
                            MergeKeywords(byName, existingName, name);
                            continue;
                        }

                        string? keywords = BuildKeywords(name, exeStem);
                        byName[name] = new InstalledAppEntry(
                            Id: $"app:{name.ToLowerInvariant()}",
                            Name: name,
                            LaunchTarget: lnk,
                            IconPath: iconPath,
                            WorkingDirectory: workDir,
                            IsUwpApp: false,
                            Keywords: keywords);

                        if (!string.IsNullOrWhiteSpace(resolved))
                            byExePath.TryAdd(resolved, name);
                    }
                }
            }
            finally
            {
                if (shellLink is not null && Marshal.IsComObject(shellLink))
                    Marshal.ReleaseComObject(shellLink);
            }

            // 2. Registry App Paths (merge as keywords if exe already indexed, otherwise add)
            IndexRegistryAppPaths(Registry.CurrentUser, byName, byExePath);
            IndexRegistryAppPaths(Registry.LocalMachine, byName, byExePath);

            // 3. Ensure core Windows developer/system tools are always discoverable
            EnsureCoreWindowsTools(byName, byExePath);

            // Publish fast Start Menu + Registry apps immediately so Spotlight has instant results in <50ms
            _apps = byName.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();

            // 4. Windows 11 UWP / MSIX Store Apps (merged right after)
            await IndexUwpAppsAsync(byName).ConfigureAwait(false);

            // Remove redundant Win32 registry stubs if modern UWP app exists (e.g. Mspaint when Paint exists)
            PruneKnownDuplicates(byName);

            _apps = byName.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            _logger.Info(nameof(InstalledAppsService), $"Indexed {_apps.Count} installed apps.");
        }
        catch (ObjectDisposedException)
        {
            // Service disposed during indexing
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(InstalledAppsService), $"App indexing failed: {ex.Message}");
        }
        finally
        {
            if (acquired)
            {
                try { _indexLock.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private static void IndexRegistryAppPaths(
        RegistryKey hive,
        Dictionary<string, InstalledAppEntry> byName,
        Dictionary<string, string> byExePath)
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

                    string clean = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
                    if (!File.Exists(clean)) continue;

                    string stem = Path.GetFileNameWithoutExtension(subName);
                    if (string.IsNullOrWhiteSpace(stem) || IsNoiseShortcut(stem)) continue;

                    // If this executable is already indexed via Start Menu, just add its exe stem as an alias
                    if (byExePath.TryGetValue(clean, out string? existingName))
                    {
                        MergeKeywords(byName, existingName, stem);
                        continue;
                    }

                    // If this exe maps to an already-indexed canonical app name (e.g. mspaint -> Paint), merge alias
                    if (RegistryExeToCanonicalName.TryGetValue(stem, out string? canonical) && byName.ContainsKey(canonical))
                    {
                        MergeKeywords(byName, canonical, stem);
                        continue;
                    }

                    string friendly = char.ToUpperInvariant(stem[0]) + stem[1..];
                    if (byName.ContainsKey(friendly))
                    {
                        MergeKeywords(byName, friendly, stem);
                        continue;
                    }

                    byName[friendly] = new InstalledAppEntry(
                        Id: $"app:{friendly.ToLowerInvariant()}",
                        Name: friendly,
                        LaunchTarget: clean,
                        IconPath: clean,
                        WorkingDirectory: Path.GetDirectoryName(clean),
                        IsUwpApp: false,
                        Keywords: BuildKeywords(friendly, stem));

                    byExePath.TryAdd(clean, friendly);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void EnsureCoreWindowsTools(
        Dictionary<string, InstalledAppEntry> byName,
        Dictionary<string, string> byExePath)
    {
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        (string Name, string[] Candidates, string Keywords)[] tools =
        [
            ("PowerShell", [Path.Combine(progFiles, @"PowerShell\7\pwsh.exe"), Path.Combine(sys32, @"WindowsPowerShell\v1.0\powershell.exe")], "pwsh ps powershell terminal shell"),
            ("Windows Terminal", [Path.Combine(localAppData, @"Microsoft\WindowsApps\wt.exe")], "wt terminal console shell"),
            ("Command Prompt", [Path.Combine(sys32, "cmd.exe")], "cmd console terminal shell"),
            ("Task Manager", [Path.Combine(sys32, "Taskmgr.exe")], "taskmgr processes cpu memory"),
            ("Control Panel", [Path.Combine(sys32, "control.exe")], "control settings"),
            ("Registry Editor", [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "regedit.exe")], "regedit registry"),
            ("File Explorer", [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")], "explorer files finder")
        ];

        foreach (var (name, candidates, kw) in tools)
        {
            if (byName.ContainsKey(name))
            {
                MergeKeywords(byName, name, kw);
                continue;
            }

            string? found = candidates.FirstOrDefault(File.Exists);
            if (found is null) continue;

            if (byExePath.TryGetValue(found, out string? existing))
            {
                MergeKeywords(byName, existing, $"{name} {kw}");
                continue;
            }

            byName[name] = new InstalledAppEntry(
                Id: $"app:{name.ToLowerInvariant()}",
                Name: name,
                LaunchTarget: found,
                IconPath: found,
                WorkingDirectory: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                IsUwpApp: false,
                Keywords: kw);

            byExePath.TryAdd(found, name);
        }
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

                        if (byName.ContainsKey(display))
                        {
                            MergeKeywords(byName, display, BuildKeywords(display, null));
                            continue;
                        }

                        byName[display] = new InstalledAppEntry(
                            Id: $"uwp:{aumid.ToLowerInvariant()}",
                            Name: display,
                            LaunchTarget: $@"shell:AppsFolder\{aumid}",
                            IconPath: null,
                            WorkingDirectory: null,
                            IsUwpApp: true,
                            Keywords: BuildKeywords(display, null));
                    }
                }
                catch { }
            }
        }
        catch { }
    }

    private static void PruneKnownDuplicates(Dictionary<string, InstalledAppEntry> byName)
    {
        foreach (var kv in RegistryExeToCanonicalName)
        {
            string stubName = char.ToUpperInvariant(kv.Key[0]) + kv.Key[1..];
            if (!string.Equals(stubName, kv.Value, StringComparison.OrdinalIgnoreCase) &&
                byName.ContainsKey(kv.Value) &&
                byName.Remove(stubName))
            {
                MergeKeywords(byName, kv.Value, kv.Key);
            }
        }
    }

    private static string? BuildKeywords(string name, string? exeStem)
    {
        var parts = new List<string>(2);
        if (BuiltInAliases.TryGetValue(name, out string? alias))
            parts.Add(alias);
        if (!string.IsNullOrWhiteSpace(exeStem) && !string.Equals(exeStem, name, StringComparison.OrdinalIgnoreCase))
            parts.Add(exeStem);

        return parts.Count > 0 ? string.Join(' ', parts) : null;
    }

    private static void MergeKeywords(Dictionary<string, InstalledAppEntry> byName, string key, string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra) || !byName.TryGetValue(key, out var existing))
            return;

        if (!string.IsNullOrWhiteSpace(existing.Keywords) &&
            existing.Keywords.Contains(extra, StringComparison.OrdinalIgnoreCase))
            return;

        string merged = string.IsNullOrWhiteSpace(existing.Keywords)
            ? extra.Trim()
            : $"{existing.Keywords} {extra.Trim()}";
        byName[key] = existing with { Keywords = merged };
    }

    private static bool IsNoiseShortcut(string name)
    {
        string lower = name.ToLowerInvariant();
        return lower.Contains("uninstall") ||
               lower.Contains("readme") ||
               lower.Contains("help") ||
               lower.Contains("website") ||
               lower.Contains("documentation") ||
               lower.Contains("license") ||
               lower.Contains("release notes") ||
               lower.Contains("changelog") ||
               lower.Contains("tap-windows") ||
               lower.Contains("check for update") ||
               lower.StartsWith("about ", StringComparison.Ordinal) ||
               lower.StartsWith("remove ", StringComparison.Ordinal);
    }

    private static bool IsNoiseTarget(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".url" or ".chm" or ".txt" or ".html" or ".htm" or ".pdf")
            return true;

        string file = Path.GetFileName(path).ToLowerInvariant();
        return file.Contains("unins") || file.Contains("tapctl");
    }

    private static string? TryResolveShortcutTarget(
        string lnkPath,
        IShellLinkW? shellLink,
        IPersistFile? persistFile,
        StringBuilder pathBuf)
    {
        if (shellLink is null || persistFile is null)
            return null;

        try
        {
            persistFile.Load(lnkPath, 0);
            pathBuf.Clear();
            shellLink.GetPath(pathBuf, pathBuf.Capacity, nint.Zero, 0);
            string resolved = pathBuf.ToString().Trim();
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
        lock (_timerLock)
        {
            if (_disposed) return;
            try { _debounceTimer?.Change(1500, Timeout.Infinite); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_timerLock)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        foreach (var w in _watchers)
        {
            w.EnableRaisingEvents = false;
            w.Created -= OnStartMenuChanged;
            w.Deleted -= OnStartMenuChanged;
            w.Renamed -= OnStartMenuChanged;
            w.Dispose();
        }
        _watchers.Clear();
        _indexLock.Dispose();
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
