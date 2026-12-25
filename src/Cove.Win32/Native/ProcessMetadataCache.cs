using System.Collections.Concurrent;
using System.Diagnostics;

namespace Cove.Win32.Native;

/// <summary>
/// Shared, PID-reuse-safe process executable path and friendly display-name cache.
/// Uses OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION) + GetProcessTimes + QueryFullProcessImageNameW
/// with stack-allocated buffers so callers avoid Process.MainModule (EnumProcessModules / elevated
/// Win32Exception storms) and repeated FileVersionInfo PE disk I/O.
/// </summary>
internal static class ProcessMetadataCache
{
    private const int MaxPidEntries = 512;
    private const int MaxFriendlyEntries = 512;

    private static readonly ConcurrentDictionary<uint, (long CreationTime, string ExePath)> PidPathCache = new();
    private static readonly ConcurrentDictionary<string, string> FriendlyNameCache = new(StringComparer.OrdinalIgnoreCase);

    public static unsafe string? TryGetExecutablePath(uint pid)
    {
        if (pid == 0)
            return null;

        nint hProc = Win32Interop.OpenProcess(Win32Interop.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0)
        {
            PidPathCache.TryRemove(pid, out _);
            return null;
        }

        try
        {
            long creationTime = 0;
            bool hasTimes = Win32Interop.GetProcessTimes(hProc, out creationTime, out _, out _, out _);

            if (hasTimes && PidPathCache.TryGetValue(pid, out var cached) && cached.CreationTime == creationTime)
                return cached.ExePath;

            char* buf = stackalloc char[1024];
            int size = 1024;
            if (!Win32Interop.QueryFullProcessImageName(hProc, 0, buf, ref size) || size <= 0)
                return null;

            string path = new string(buf, 0, size);
            if (hasTimes)
            {
                if (PidPathCache.Count >= MaxPidEntries)
                    TrimPidCache();
                PidPathCache[pid] = (creationTime, path);
            }
            return path;
        }
        catch
        {
            return null;
        }
        finally
        {
            Win32Interop.CloseHandle(hProc);
        }
    }

    public static string GetFriendlyName(string? exePath, string? fallbackProcessName = null)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            if (FriendlyNameCache.TryGetValue(exePath, out string? cached))
                return cached;

            string resolved = ResolveFriendlyNameFromDisk(exePath, fallbackProcessName);
            if (FriendlyNameCache.Count >= MaxFriendlyEntries)
                TrimFriendlyCache();
            FriendlyNameCache[exePath] = resolved;
            return resolved;
        }

        return Capitalize(fallbackProcessName);
    }

    public static (string? ExePath, string ProcessName, string FriendlyName) Resolve(uint pid, string? fallbackTitle = null)
    {
        string? exePath = TryGetExecutablePath(pid);
        string procName = !string.IsNullOrWhiteSpace(exePath)
            ? Path.GetFileNameWithoutExtension(exePath)
            : string.Empty;

        if (string.IsNullOrEmpty(procName))
        {
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch { }
        }

        string friendly = !string.IsNullOrWhiteSpace(exePath)
            ? GetFriendlyName(exePath, procName)
            : !string.IsNullOrWhiteSpace(procName)
                ? Capitalize(procName)
                : (!string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle : $"App #{pid}");

        return (exePath, procName, friendly);
    }

    private static string ResolveFriendlyNameFromDisk(string exePath, string? fallbackProcessName)
    {
        try
        {
            var ver = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(ver.FileDescription) && ver.FileDescription.Length <= 28)
                return ver.FileDescription.Trim();
            if (!string.IsNullOrWhiteSpace(ver.ProductName) && ver.ProductName.Length <= 28)
                return ver.ProductName.Trim();
        }
        catch { }

        string stem = !string.IsNullOrWhiteSpace(fallbackProcessName)
            ? fallbackProcessName
            : Path.GetFileNameWithoutExtension(exePath);
        return Capitalize(stem);
    }

    public static string Capitalize(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "App" : char.ToUpperInvariant(s[0]) + s[1..];

    private static void TrimPidCache()
    {
        int removed = 0;
        int target = MaxPidEntries / 4;
        foreach (uint key in PidPathCache.Keys)
        {
            if (PidPathCache.TryRemove(key, out _) && ++removed >= target)
                break;
        }
    }

    private static void TrimFriendlyCache()
    {
        int removed = 0;
        int target = MaxFriendlyEntries / 4;
        foreach (string key in FriendlyNameCache.Keys)
        {
            if (FriendlyNameCache.TryRemove(key, out _) && ++removed >= target)
                break;
        }
    }
}
