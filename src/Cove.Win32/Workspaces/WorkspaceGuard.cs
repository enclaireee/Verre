using System.Text.Json;
using Cove.Core.Contracts;
using Cove.Win32.Native;

namespace Cove.Win32.Workspaces;

/// <summary>
/// Triple-safe crash-recovery guard for Linux-style cloaked workspaces.
/// Persists every cloaked/hidden HWND to %APPDATA%\Cove\workspace-guard.json and guarantees
/// unconditional restoration on Dispose, ProcessExit, UnhandledException, next launch, or Ctrl+Alt+Shift+W.
/// </summary>
public sealed class WorkspaceGuard : IDisposable
{
    private readonly IShellLogger _logger;
    private readonly string _guardFilePath;
    private readonly object _sync = new();
    private readonly HashSet<nint> _cloakedHandles = new();
    private readonly HashSet<nint> _fallbackHiddenHandles = new();
    private bool _disposed;

    public WorkspaceGuard(IShellLogger logger)
    {
        _logger = logger;
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cove");
        Directory.CreateDirectory(dir);
        _guardFilePath = Path.Combine(dir, "workspace-guard.json");

        AppDomain.CurrentDomain.ProcessExit += OnEmergencyExit;
        AppDomain.CurrentDomain.UnhandledException += OnEmergencyExit;
    }

    public void RecoverFromPreviousCrash()
    {
        try
        {
            if (!File.Exists(_guardFilePath))
                return;

            string json = File.ReadAllText(_guardFilePath);
            var state = JsonSerializer.Deserialize<GuardState>(json);
            if (state is null)
                return;

            int restored = 0;
            foreach (long raw in state.CloakedHandles)
            {
                nint hwnd = (nint)raw;
                if (hwnd != 0 && Win32Interop.IsWindow(hwnd))
                {
                    Win32Interop.SetWindowCloak(hwnd, false);
                    restored++;
                }
            }

            foreach (long raw in state.FallbackHiddenHandles)
            {
                nint hwnd = (nint)raw;
                if (hwnd != 0 && Win32Interop.IsWindow(hwnd))
                {
                    Win32Interop.ShowWindow(hwnd, Win32Interop.SW_SHOW);
                    restored++;
                }
            }

            if (restored > 0)
                _logger.Warn(nameof(WorkspaceGuard), $"Recovered {restored} window(s) from prior unclean exit.");

            DeleteGuardFile();
        }
        catch (Exception ex)
        {
            _logger.Warn(nameof(WorkspaceGuard), $"Crash recovery skipped: {ex.Message}");
        }
    }

    public bool CloakWindow(nint hwnd)
    {
        if (hwnd == 0 || !Win32Interop.IsWindow(hwnd))
            return false;

        bool cloaked = Win32Interop.SetWindowCloak(hwnd, true) && Win32Interop.IsWindowCloaked(hwnd);
        lock (_sync)
        {
            if (cloaked)
            {
                bool changed = _cloakedHandles.Add(hwnd);
                changed |= _fallbackHiddenHandles.Remove(hwnd);
                if (changed)
                    PersistUnsafe();
                return true;
            }

            // Fallback for legacy Win32 windows that decline WCA_CLOAK
            if (Win32Interop.SetWindowPos(hwnd, 0, 0, 0, 0, 0,
                Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOZORDER |
                Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_HIDEWINDOW))
            {
                if (_fallbackHiddenHandles.Add(hwnd))
                    PersistUnsafe();
                return true;
            }
        }

        return false;
    }

    public void UncloakWindow(nint hwnd)
    {
        if (hwnd == 0) return;

        bool wasCloaked;
        bool wasFallback;
        lock (_sync)
        {
            wasCloaked = _cloakedHandles.Remove(hwnd);
            wasFallback = _fallbackHiddenHandles.Remove(hwnd);
            if (wasCloaked || wasFallback)
                PersistUnsafe();
        }

        if (!Win32Interop.IsWindow(hwnd))
            return;

        if (wasCloaked || Win32Interop.IsWindowCloaked(hwnd))
            Win32Interop.SetWindowCloak(hwnd, false);

        if (wasFallback || !Win32Interop.IsWindowVisible(hwnd))
        {
            Win32Interop.SetWindowPos(hwnd, 0, 0, 0, 0, 0,
                Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOZORDER |
                Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_SHOWWINDOW);
        }
    }

    /// <summary>
    /// Executes a workspace switch (uncloak incoming -> focus candidate -> cloak outgoing)
    /// while performing at most one atomic crash-guard persistence write for the entire batch.
    /// </summary>
    public void ApplyWorkspaceSwitch(
        IReadOnlyList<nint> windowsToUncloak,
        nint focusCandidate,
        IReadOnlyList<nint> windowsToCloak)
    {
        bool dirty = false;

        // 1. UNCLOAK target workspace windows FIRST to guarantee zero desktop flash
        for (int i = 0; i < windowsToUncloak.Count; i++)
        {
            nint hwnd = windowsToUncloak[i];
            if (hwnd == 0) continue;

            bool wasCloaked;
            bool wasFallback;
            lock (_sync)
            {
                wasCloaked = _cloakedHandles.Remove(hwnd);
                wasFallback = _fallbackHiddenHandles.Remove(hwnd);
                if (wasCloaked || wasFallback)
                    dirty = true;
            }

            if (!Win32Interop.IsWindow(hwnd)) continue;

            if (wasCloaked || Win32Interop.IsWindowCloaked(hwnd))
                Win32Interop.SetWindowCloak(hwnd, false);

            if (wasFallback || !Win32Interop.IsWindowVisible(hwnd))
            {
                Win32Interop.SetWindowPos(hwnd, 0, 0, 0, 0, 0,
                    Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOZORDER |
                    Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_SHOWWINDOW);
            }
        }

        // 2. Focus target workspace's MRU window
        if (focusCandidate != 0 && Win32Interop.IsWindow(focusCandidate))
            Win32Interop.ForceSetForegroundWindow(focusCandidate);

        // 3. CLOAK outgoing workspace windows AFTER target windows are mapped
        for (int i = 0; i < windowsToCloak.Count; i++)
        {
            nint hwnd = windowsToCloak[i];
            if (hwnd == 0 || !Win32Interop.IsWindow(hwnd)) continue;

            bool cloaked = Win32Interop.SetWindowCloak(hwnd, true) && Win32Interop.IsWindowCloaked(hwnd);
            lock (_sync)
            {
                if (cloaked)
                {
                    if (_cloakedHandles.Add(hwnd) | _fallbackHiddenHandles.Remove(hwnd))
                        dirty = true;
                }
                else if (Win32Interop.SetWindowPos(hwnd, 0, 0, 0, 0, 0,
                    Win32Interop.SWP_NOMOVE | Win32Interop.SWP_NOSIZE | Win32Interop.SWP_NOZORDER |
                    Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_HIDEWINDOW))
                {
                    if (_fallbackHiddenHandles.Add(hwnd))
                        dirty = true;
                }
            }
        }

        if (dirty)
        {
            lock (_sync)
                PersistUnsafe();
        }
    }

    public bool IsManagedHidden(nint hwnd)
    {
        lock (_sync)
        {
            return _cloakedHandles.Contains(hwnd) || _fallbackHiddenHandles.Contains(hwnd);
        }
    }

    public void RestoreAll()
    {
        List<nint> cloaked;
        List<nint> hidden;
        lock (_sync)
        {
            cloaked = _cloakedHandles.ToList();
            hidden = _fallbackHiddenHandles.ToList();
            _cloakedHandles.Clear();
            _fallbackHiddenHandles.Clear();
        }

        foreach (nint hwnd in cloaked)
        {
            if (Win32Interop.IsWindow(hwnd))
                Win32Interop.SetWindowCloak(hwnd, false);
        }

        foreach (nint hwnd in hidden)
        {
            if (Win32Interop.IsWindow(hwnd))
                Win32Interop.ShowWindow(hwnd, Win32Interop.SW_SHOW);
        }

        DeleteGuardFile();
        if (cloaked.Count + hidden.Count > 0)
            _logger.Info(nameof(WorkspaceGuard), $"Restored {cloaked.Count + hidden.Count} cloaked/hidden workspace window(s).");
    }

    private void PersistUnsafe()
    {
        try
        {
            if (_cloakedHandles.Count == 0 && _fallbackHiddenHandles.Count == 0)
            {
                DeleteGuardFile();
                return;
            }

            var payload = new GuardState(
                _cloakedHandles.Select(h => (long)h).ToList(),
                _fallbackHiddenHandles.Select(h => (long)h).ToList());
            string json = JsonSerializer.Serialize(payload);
            string tempPath = $"{_guardFilePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _guardFilePath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
            }
        }
        catch
        {
            // Best-effort crash persistence
        }
    }

    private void DeleteGuardFile()
    {
        try
        {
            if (File.Exists(_guardFilePath))
                File.Delete(_guardFilePath);
        }
        catch { }
    }

    private void OnEmergencyExit(object? sender, EventArgs e)
    {
        RestoreAll();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RestoreAll();
        AppDomain.CurrentDomain.ProcessExit -= OnEmergencyExit;
        AppDomain.CurrentDomain.UnhandledException -= OnEmergencyExit;
    }

    private sealed record GuardState(List<long> CloakedHandles, List<long> FallbackHiddenHandles);
}
