using Verre.Core.Config;
using Verre.Core.Contracts;

namespace Verre.Core.Workspaces;

public sealed record WorkspaceSwitchPlan(
    int PreviousWorkspace,
    int TargetWorkspace,
    IReadOnlyList<nint> WindowsToShow,
    IReadOnlyList<nint> WindowsToCloak,
    nint FocusCandidate);

/// <summary>
/// Pure-C# Linux/Hyprland-style workspace state machine (1..N workspaces, sticky windows,
/// per-workspace MRU focus history, opt-in auto-tiling flags, and app routing rules).
/// </summary>
public sealed class WorkspaceStateMachine
{
    private readonly Dictionary<nint, int> _windowWorkspace = new();
    private readonly HashSet<nint> _stickyWindows = new();
    private readonly HashSet<nint> _floatingWindows = new();
    private readonly HashSet<int> _autoTilingWorkspaces = new();
    private readonly Dictionary<int, List<nint>> _mruByWorkspace = new();
    private readonly List<nint> _globalMru = new();

    public int MaxWorkspaces { get; private set; }
    public int ActiveWorkspace { get; private set; } = 1;

    public WorkspaceStateMachine(int maxWorkspaces = 9, bool defaultAutoTile = false)
    {
        MaxWorkspaces = Math.Clamp(maxWorkspaces, 1, 9);
        if (defaultAutoTile)
        {
            for (int i = 1; i <= MaxWorkspaces; i++)
                _autoTilingWorkspaces.Add(i);
        }
    }

    public void Configure(int maxWorkspaces, bool defaultAutoTile)
    {
        MaxWorkspaces = Math.Clamp(maxWorkspaces, 1, 9);
        if (ActiveWorkspace > MaxWorkspaces)
            ActiveWorkspace = MaxWorkspaces;

        if (defaultAutoTile)
        {
            for (int i = 1; i <= MaxWorkspaces; i++)
                _autoTilingWorkspaces.Add(i);
        }
    }

    public int RegisterWindow(
        nint hwnd,
        string? processName = null,
        IReadOnlyList<AppWorkspaceRule>? rules = null,
        int? explicitWorkspace = null)
    {
        if (hwnd == 0)
            return ActiveWorkspace;

        if (_windowWorkspace.TryGetValue(hwnd, out int existing))
            return existing;

        int assigned = explicitWorkspace is int w
            ? Math.Clamp(w, 1, MaxWorkspaces)
            : ResolveRuleWorkspace(processName, rules) ?? ActiveWorkspace;

        _windowWorkspace[hwnd] = assigned;
        TouchMru(hwnd, assigned);
        return assigned;
    }

    private int? ResolveRuleWorkspace(string? processName, IReadOnlyList<AppWorkspaceRule>? rules)
    {
        if (string.IsNullOrWhiteSpace(processName) || rules is null || rules.Count == 0)
            return null;

        string normalized = Path.GetFileNameWithoutExtension(processName).Trim();
        foreach (var rule in rules)
        {
            if (string.IsNullOrWhiteSpace(rule.ProcessName)) continue;
            string target = Path.GetFileNameWithoutExtension(rule.ProcessName).Trim();
            if (string.Equals(normalized, target, StringComparison.OrdinalIgnoreCase))
                return Math.Clamp(rule.WorkspaceIndex, 1, MaxWorkspaces);
        }

        return null;
    }

    public bool UnregisterWindow(nint hwnd)
    {
        bool removed = _windowWorkspace.Remove(hwnd);
        _stickyWindows.Remove(hwnd);
        _floatingWindows.Remove(hwnd);
        _globalMru.Remove(hwnd);
        foreach (var list in _mruByWorkspace.Values)
            list.Remove(hwnd);
        return removed;
    }

    public void PruneMissingWindows(IReadOnlySet<nint> aliveHandles)
    {
        var stale = _windowWorkspace.Keys.Where(h => !aliveHandles.Contains(h)).ToList();
        foreach (nint h in stale)
            UnregisterWindow(h);
    }

    public void RecordFocus(nint hwnd)
    {
        if (hwnd == 0 || !_windowWorkspace.TryGetValue(hwnd, out int ws))
            return;

        TouchMru(hwnd, ws);
    }

    private void TouchMru(nint hwnd, int workspace)
    {
        _globalMru.Remove(hwnd);
        _globalMru.Insert(0, hwnd);

        if (!_mruByWorkspace.TryGetValue(workspace, out var list))
        {
            list = new List<nint>();
            _mruByWorkspace[workspace] = list;
        }
        list.Remove(hwnd);
        list.Insert(0, hwnd);
    }

    public WorkspaceSwitchPlan SwitchTo(int workspaceOneBased)
    {
        int target = Math.Clamp(workspaceOneBased, 1, MaxWorkspaces);
        int previous = ActiveWorkspace;

        if (target == previous)
        {
            return new WorkspaceSwitchPlan(previous, target, Array.Empty<nint>(), Array.Empty<nint>(), GetFocusCandidate(target));
        }

        ActiveWorkspace = target;

        var toShow = new List<nint>();
        var toCloak = new List<nint>();

        foreach (var kv in _windowWorkspace)
        {
            nint hwnd = kv.Key;
            int ws = kv.Value;
            bool sticky = _stickyWindows.Contains(hwnd);

            if (sticky || ws == target)
                toShow.Add(hwnd);
            else if (ws == previous)
                toCloak.Add(hwnd);
            else
                toCloak.Add(hwnd);
        }

        return new WorkspaceSwitchPlan(previous, target, toShow, toCloak, GetFocusCandidate(target));
    }

    public (int OldWorkspace, int NewWorkspace) MoveWindow(nint hwnd, int targetWorkspaceOneBased)
    {
        int target = Math.Clamp(targetWorkspaceOneBased, 1, MaxWorkspaces);
        int oldWs = _windowWorkspace.TryGetValue(hwnd, out int existing) ? existing : ActiveWorkspace;

        if (_mruByWorkspace.TryGetValue(oldWs, out var oldList))
            oldList.Remove(hwnd);

        _windowWorkspace[hwnd] = target;
        _stickyWindows.Remove(hwnd);
        TouchMru(hwnd, target);

        return (oldWs, target);
    }

    public bool ToggleSticky(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (_stickyWindows.Contains(hwnd))
        {
            _stickyWindows.Remove(hwnd);
            _windowWorkspace[hwnd] = ActiveWorkspace;
            return false;
        }

        _stickyWindows.Add(hwnd);
        if (!_windowWorkspace.ContainsKey(hwnd))
            _windowWorkspace[hwnd] = ActiveWorkspace;
        return true;
    }

    public bool ToggleFloating(nint hwnd)
    {
        if (hwnd == 0) return false;
        if (!_floatingWindows.Add(hwnd))
        {
            _floatingWindows.Remove(hwnd);
            return false;
        }
        return true;
    }

    public bool ToggleAutoTile(int? workspaceOneBased = null)
    {
        int ws = Math.Clamp(workspaceOneBased ?? ActiveWorkspace, 1, MaxWorkspaces);
        if (!_autoTilingWorkspaces.Add(ws))
        {
            _autoTilingWorkspaces.Remove(ws);
            return false;
        }
        return true;
    }

    public bool IsSticky(nint hwnd) => _stickyWindows.Contains(hwnd);
    public bool IsFloating(nint hwnd) => _floatingWindows.Contains(hwnd);
    public bool IsAutoTiling(int workspaceOneBased) => _autoTilingWorkspaces.Contains(workspaceOneBased);

    public int? GetWorkspace(nint hwnd) =>
        _windowWorkspace.TryGetValue(hwnd, out int ws) ? ws : null;

    public bool IsVisibleOnActiveWorkspace(nint hwnd) =>
        _stickyWindows.Contains(hwnd) ||
        (_windowWorkspace.TryGetValue(hwnd, out int ws) && ws == ActiveWorkspace);

    public IReadOnlyList<nint> GetWindowsInWorkspace(int workspaceOneBased, bool includeSticky = true)
    {
        var list = new List<nint>();
        foreach (var kv in _windowWorkspace)
        {
            if (kv.Value == workspaceOneBased || (includeSticky && _stickyWindows.Contains(kv.Key)))
                list.Add(kv.Key);
        }
        return list;
    }

    public IReadOnlyList<nint> GetTileableWindows(int workspaceOneBased, Func<nint, bool>? extraFilter = null)
    {
        var result = new List<nint>();
        foreach (var kv in _windowWorkspace)
        {
            if (kv.Value != workspaceOneBased && !_stickyWindows.Contains(kv.Key))
                continue;
            if (_floatingWindows.Contains(kv.Key))
                continue;
            if (extraFilter is not null && !extraFilter(kv.Key))
                continue;
            result.Add(kv.Key);
        }
        return result;
    }

    public IReadOnlyList<nint> GetMruHandles(bool allWorkspaces)
    {
        if (allWorkspaces)
            return _globalMru.Where(h => _windowWorkspace.ContainsKey(h)).ToList();

        var ordered = new List<nint>();
        foreach (nint h in _globalMru)
        {
            if (IsVisibleOnActiveWorkspace(h))
                ordered.Add(h);
        }
        return ordered;
    }

    public int GetRelativeWorkspace(int delta)
    {
        var occupied = GetOccupiedWorkspaces();
        if (!occupied.Contains(ActiveWorkspace))
            occupied.Add(ActiveWorkspace);
        occupied.Sort();

        if (occupied.Count <= 1)
            return Math.Clamp(ActiveWorkspace + Math.Sign(delta), 1, MaxWorkspaces);

        int idx = occupied.IndexOf(ActiveWorkspace);
        int nextIdx = (idx + Math.Sign(delta) + occupied.Count) % occupied.Count;
        return occupied[nextIdx];
    }

    public List<int> GetOccupiedWorkspaces()
    {
        var set = new HashSet<int>();
        foreach (var kv in _windowWorkspace)
        {
            if (!_stickyWindows.Contains(kv.Key))
                set.Add(kv.Value);
        }
        var list = set.ToList();
        list.Sort();
        return list;
    }

    public int GetWindowCount(int workspaceOneBased)
    {
        int count = 0;
        foreach (var kv in _windowWorkspace)
        {
            if (kv.Value == workspaceOneBased && !_stickyWindows.Contains(kv.Key))
                count++;
        }
        return count;
    }

    public nint GetFocusCandidate(int workspaceOneBased)
    {
        if (_mruByWorkspace.TryGetValue(workspaceOneBased, out var list))
        {
            foreach (nint h in list)
            {
                if (_windowWorkspace.TryGetValue(h, out int ws) && (ws == workspaceOneBased || _stickyWindows.Contains(h)))
                    return h;
            }
        }

        foreach (var kv in _windowWorkspace)
        {
            if (kv.Value == workspaceOneBased)
                return kv.Key;
        }
        return 0;
    }
}

/// <summary>
/// Stateful keyboard window snap geometry calculator (Win+Alt+Arrows) with gap awareness
/// and clean fraction cycling (Left/Right: 1/2 -> 2/3 -> 1/3; Up: Max -> TopHalf; Down: Center 72% -> BottomHalf).
/// </summary>
public sealed class SnapGeometryCalculator
{
    private readonly Dictionary<nint, (WindowSnapDirection Direction, int Step, long LastTickMs)> _cycleState = new();

    public ScreenRect ComputeSnapRect(
        nint hwnd,
        WindowSnapDirection direction,
        ScreenRect workArea,
        int gapOuterPx,
        int gapInnerPx,
        long? nowTickMs = null)
    {
        long now = nowTickMs ?? Environment.TickCount64;
        int outer = Math.Clamp(gapOuterPx, 0, 48);
        int inner = Math.Clamp(gapInnerPx, 0, 48);
        int halfInner = inner / 2;

        int left = workArea.Left + outer;
        int top = workArea.Top + outer;
        int right = workArea.Right - outer;
        int bottom = workArea.Bottom - outer;
        int usableW = Math.Max(200, right - left);
        int usableH = Math.Max(200, bottom - top);

        int step = 0;
        if (_cycleState.TryGetValue(hwnd, out var prev) &&
            prev.Direction == direction &&
            (now - prev.LastTickMs) <= 2200)
        {
            step = (prev.Step + 1) % GetCycleCount(direction);
        }

        _cycleState[hwnd] = (direction, step, now);

        return direction switch
        {
            WindowSnapDirection.Left => ComputeHorizontal(left, top, usableW, usableH, halfInner, fromLeft: true, step),
            WindowSnapDirection.Right => ComputeHorizontal(left, top, usableW, usableH, halfInner, fromLeft: false, step),
            WindowSnapDirection.Up => step == 0
                ? new ScreenRect(left, top, right, bottom)
                : new ScreenRect(left, top, right, top + (usableH / 2) - halfInner),
            WindowSnapDirection.Down => step == 0
                ? ComputeCentered(left, top, usableW, usableH, 0.72, 0.80)
                : new ScreenRect(left, top + (usableH / 2) + halfInner, right, bottom),
            WindowSnapDirection.Center => ComputeCentered(left, top, usableW, usableH, 0.72, 0.80),
            WindowSnapDirection.Maximize => new ScreenRect(left, top, right, bottom),
            _ => new ScreenRect(left, top, right, bottom)
        };
    }

    private static int GetCycleCount(WindowSnapDirection dir) => dir switch
    {
        WindowSnapDirection.Left or WindowSnapDirection.Right => 3, // 1/2 -> 2/3 -> 1/3
        WindowSnapDirection.Up or WindowSnapDirection.Down => 2,
        _ => 1
    };

    private static ScreenRect ComputeHorizontal(int left, int top, int usableW, int usableH, int halfInner, bool fromLeft, int step)
    {
        double ratio = step switch
        {
            0 => 0.5,
            1 => 2.0 / 3.0,
            _ => 1.0 / 3.0
        };

        int width = (int)Math.Round((usableW * ratio) - halfInner);
        if (fromLeft)
            return new ScreenRect(left, top, left + width, top + usableH);

        int x = left + usableW - width;
        return new ScreenRect(x, top, left + usableW, top + usableH);
    }

    private static ScreenRect ComputeCentered(int left, int top, int usableW, int usableH, double widthRatio, double heightRatio)
    {
        int w = (int)Math.Round(usableW * widthRatio);
        int h = (int)Math.Round(usableH * heightRatio);
        int x = left + (usableW - w) / 2;
        int y = top + (usableH - h) / 2;
        return new ScreenRect(x, y, x + w, y + h);
    }
}

/// <summary>
/// Hyprland-style dwindle BSP tiling layout engine for workspaces with Auto-Tiling enabled.
/// </summary>
public static class BspTilingEngine
{
    public static IReadOnlyList<(nint Handle, ScreenRect Bounds)> ComputeLayout(
        IReadOnlyList<nint> windows,
        ScreenRect workArea,
        int gapOuterPx,
        int gapInnerPx)
    {
        if (windows.Count == 0 || workArea.IsEmpty)
            return Array.Empty<(nint, ScreenRect)>();

        int outer = Math.Clamp(gapOuterPx, 0, 48);
        int inner = Math.Clamp(gapInnerPx, 0, 48);

        var remaining = new ScreenRect(
            workArea.Left + outer,
            workArea.Top + outer,
            workArea.Right - outer,
            workArea.Bottom - outer);

        var results = new List<(nint, ScreenRect)>(windows.Count);

        for (int i = 0; i < windows.Count; i++)
        {
            bool isLast = i == windows.Count - 1;
            if (isLast)
            {
                results.Add((windows[i], remaining));
                break;
            }

            bool splitVertical = remaining.Width >= remaining.Height;
            if (splitVertical)
            {
                int firstW = Math.Max(160, (remaining.Width - inner) / 2);
                var tile = new ScreenRect(remaining.Left, remaining.Top, remaining.Left + firstW, remaining.Bottom);
                results.Add((windows[i], tile));
                remaining = new ScreenRect(tile.Right + inner, remaining.Top, remaining.Right, remaining.Bottom);
            }
            else
            {
                int firstH = Math.Max(140, (remaining.Height - inner) / 2);
                var tile = new ScreenRect(remaining.Left, remaining.Top, remaining.Right, remaining.Top + firstH);
                results.Add((windows[i], tile));
                remaining = new ScreenRect(remaining.Left, tile.Bottom + inner, remaining.Right, remaining.Bottom);
            }
        }

        return results;
    }
}
