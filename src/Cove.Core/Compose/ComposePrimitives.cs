using Cove.Core.Contracts;

namespace Cove.Core.Compose;

public readonly record struct PointF(float X, float Y);

public readonly record struct RectF(float X, float Y, float Width, float Height)
{
    public static RectF Empty { get; } = new(0, 0, 0, 0);

    public float Left => X;
    public float Top => Y;
    public float Right => X + MathF.Max(0f, Width);
    public float Bottom => Y + MathF.Max(0f, Height);
    public float CenterX => X + MathF.Max(0f, Width) * 0.5f;
    public float CenterY => Y + MathF.Max(0f, Height) * 0.5f;
    public bool IsEmpty => Width <= 0f || Height <= 0f;

    public bool Contains(float px, float py) =>
        !IsEmpty && px >= Left && px < Right && py >= Top && py < Bottom;

    public bool ContainsRounded(float px, float py, float cornerRadius)
    {
        if (!Contains(px, py))
            return false;

        float r = MathF.Min(MathF.Max(0f, cornerRadius), MathF.Min(Width, Height) * 0.5f);
        if (r <= 0.5f)
            return true;

        float dx = 0f;
        float dy = 0f;

        if (px < Left + r) dx = (Left + r) - px;
        else if (px > Right - r) dx = px - (Right - r);

        if (py < Top + r) dy = (Top + r) - py;
        else if (py > Bottom - r) dy = py - (Bottom - r);

        return (dx * dx) + (dy * dy) <= (r * r);
    }

    public RectF Inflate(float dx, float dy) =>
        new(X - dx, Y - dy, MathF.Max(0f, Width + dx * 2f), MathF.Max(0f, Height + dy * 2f));

    public RectF Translate(float dx, float dy) => new(X + dx, Y + dy, Width, Height);

    public bool Intersects(RectF other) =>
        !IsEmpty && !other.IsEmpty &&
        Left < other.Right && Right > other.Left &&
        Top < other.Bottom && Bottom > other.Top;

    public ScreenRect ToPhysicalPixels(double dpiScale)
    {
        double s = Math.Max(0.5, dpiScale);
        return new ScreenRect(
            (int)Math.Floor(Left * s),
            (int)Math.Floor(Top * s),
            (int)Math.Ceiling(Right * s),
            (int)Math.Ceiling(Bottom * s));
    }
}

/// <summary>
/// Topic bitmask for zero-idle-CPU dirty-region invalidation inside Cove.Compose.
/// </summary>
[Flags]
public enum DirtyTopics : ulong
{
    None       = 0UL,
    Theme      = 1UL << 0,
    Layout     = 1UL << 1,
    Clock      = 1UL << 2,
    Media      = 1UL << 3,
    Audio      = 1UL << 4,
    Battery    = 1UL << 5,
    Workspaces = 1UL << 6,
    ActiveApp  = 1UL << 7,
    DockApps   = 1UL << 8,
    DockHover  = 1UL << 9,
    Tray       = 1UL << 10,
    Privacy    = 1UL << 11,
    Osd        = 1UL << 12,
    Otp        = 1UL << 13,
    Screenshot = 1UL << 14,
    Telemetry  = 1UL << 15,
    AiUsage    = 1UL << 16,
    Calendar   = 1UL << 17,
    Spotlight  = 1UL << 18,
    Clipboard  = 1UL << 19,
    AltTab     = 1UL << 20,
    Input      = 1UL << 21,
    Flyout     = 1UL << 22,
    FocusTimer = 1UL << 23,
    All        = ~0UL
}

/// <summary>
/// Thread-safe lock-free dirty topic accumulator so background services can mark topics dirty
/// and the Compose UI loop wakes only when bits are set.
/// </summary>
public sealed class DirtyTopicTracker
{
    private ulong _mask;

    public bool HasAny => Volatile.Read(ref _mask) != 0UL;

    public DirtyTopics Peek() => (DirtyTopics)Volatile.Read(ref _mask);

    public bool Mark(DirtyTopics topics)
    {
        ulong bits = (ulong)topics;
        if (bits == 0UL) return false;
        ulong prev = Interlocked.Or(ref _mask, bits);
        return prev == 0UL; // true if transitioned from clean -> dirty (caller should wake message loop)
    }

    public DirtyTopics ConsumeAll() => (DirtyTopics)Interlocked.Exchange(ref _mask, 0UL);

    public bool ConsumeMatching(DirtyTopics filter, out DirtyTopics matched)
    {
        ulong filterBits = (ulong)filter;
        while (true)
        {
            ulong current = Volatile.Read(ref _mask);
            ulong hit = current & filterBits;
            if (hit == 0UL)
            {
                matched = DirtyTopics.None;
                return false;
            }
            ulong next = current & ~filterBits;
            if (Interlocked.CompareExchange(ref _mask, next, current) == current)
            {
                matched = (DirtyTopics)hit;
                return true;
            }
        }
    }
}

public enum HitCursor : byte
{
    Arrow,
    Hand,
    IBeam,
    SizeWE,
    SizeAll
}

/// <summary>
/// Canonical Z-order layers within each per-monitor CoveVisualHost visual tree.
/// </summary>
public static class ComposeLayers
{
    public const int TopBar = 10;
    public const int Dock = 20;
    public const int CenterCove = 30;
    public const int Flyout = 40;
    public const int Overlay = 50;
    public const int NestedMenu = 60;
    public const int Tooltip = 70;
}

public sealed record HitNode(
    string Id,
    int LayerZ,
    RectF Bounds,
    float CornerRadius = 0f,
    bool AcceptsFocus = false,
    bool AllowWheel = false,
    bool AllowDragDrop = false,
    HitCursor Cursor = HitCursor.Arrow,
    bool HitTestVisible = true,
    object? Tag = null);

public readonly record struct HoverTransition(string? LeftId, string? EnteredId, HitNode? Current);

/// <summary>
/// Pure Z-ordered hit-test router with rounded-rect hit checking, pointer capture,
/// hover enter/leave diffing, and interactive region extraction for SetWindowRgn.
/// </summary>
public sealed class HitTestTree
{
    private readonly List<HitNode> _nodes = new(32);
    private string? _capturedId;
    private string? _hoveredId;

    public string? CapturedId => _capturedId;
    public string? HoveredId => _hoveredId;
    public IReadOnlyList<HitNode> Nodes => _nodes;

    public void Clear() => _nodes.Clear();

    public void Add(HitNode node)
    {
        if (!node.Bounds.IsEmpty)
            _nodes.Add(node);
    }

    public void RemoveByPrefix(string idPrefix)
    {
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            if (_nodes[i].Id.StartsWith(idPrefix, StringComparison.Ordinal))
                _nodes.RemoveAt(i);
        }
    }

    public void Capture(string? id) => _capturedId = id;

    public HitNode? FindById(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_nodes[i].Id, id, StringComparison.Ordinal))
                return _nodes[i];
        }
        return null;
    }

    /// <summary>
    /// Returns the topmost visible hit node at (x, y) in DIPs. If pointer capture is active,
    /// returns the captured node regardless of coordinates.
    /// </summary>
    public HitNode? HitTest(float x, float y, bool respectCapture = true)
    {
        if (respectCapture && !string.IsNullOrEmpty(_capturedId))
        {
            var captured = FindById(_capturedId);
            if (captured is not null)
                return captured;
            _capturedId = null;
        }

        HitNode? best = null;
        int bestLayer = int.MinValue;

        // Iterate front-to-back: later insertions in the same layer win.
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            var node = _nodes[i];
            if (!node.HitTestVisible || node.LayerZ < bestLayer)
                continue;

            if (node.Bounds.ContainsRounded(x, y, node.CornerRadius))
            {
                if (best is null || node.LayerZ > bestLayer)
                {
                    best = node;
                    bestLayer = node.LayerZ;
                }
            }
        }

        return best;
    }

    public HoverTransition UpdateHover(float x, float y)
    {
        var hit = HitTest(x, y, respectCapture: true);
        string? nextId = hit?.Id;
        if (string.Equals(_hoveredId, nextId, StringComparison.Ordinal))
            return new HoverTransition(null, null, hit);

        string? prev = _hoveredId;
        _hoveredId = nextId;
        return new HoverTransition(prev, nextId, hit);
    }

    public HoverTransition ClearHover()
    {
        if (_hoveredId is null)
            return new HoverTransition(null, null, null);
        string prev = _hoveredId;
        _hoveredId = null;
        return new HoverTransition(prev, null, null);
    }

    /// <summary>
    /// Collects physical-pixel bounding rects of all hit-testable nodes for SetWindowRgn unioning.
    /// </summary>
    public void CollectInteractiveRegionsPx(double dpiScale, List<ScreenRect> destination)
    {
        destination.Clear();
        for (int i = 0; i < _nodes.Count; i++)
        {
            var n = _nodes[i];
            if (!n.HitTestVisible || n.Bounds.IsEmpty)
                continue;

            var px = n.Bounds.ToPhysicalPixels(dpiScale);
            if (!px.IsEmpty)
                destination.Add(px);
        }
    }
}

/// <summary>
/// Static descriptor for a Top Bar widget so Settings UI (in Cove.UI.exe) can render widget
/// visibility controls without instantiating live shell widgets.
/// </summary>
public sealed record WidgetDescriptor(
    string Id,
    string DisplayName,
    TopBarZone Zone,
    int Order);

public static class ShellWidgetCatalog
{
    public static IReadOnlyList<WidgetDescriptor> BuiltIn { get; } =
    [
        new("system-menu", "Cove System Menu", TopBarZone.Left, 0),
        new("active-app", "Active App Context", TopBarZone.Left, 10),
        new("workspaces", "Linux Workspaces", TopBarZone.Left, 20),
        new("media-notch", "Dynamic Island (Notch · Media · Privacy · Shelf · Focus)", TopBarZone.Center, 0),
        new("ai-usage", "AI Plan Limits Ring", TopBarZone.Right, 3),
        new("telemetry", "Live System Stats & Processes", TopBarZone.Right, 5),
        new("system-tray", "System Tray Icons", TopBarZone.Right, 5),
        new("audio-quick", "Sound & App Mixer", TopBarZone.Right, 10),
        new("battery-status", "Battery & Power Mode", TopBarZone.Right, 15),
        new("control-center", "Control Center", TopBarZone.Right, 20),
        new("clock-calendar", "Clock & Calendar", TopBarZone.Right, 30)
    ];
}
