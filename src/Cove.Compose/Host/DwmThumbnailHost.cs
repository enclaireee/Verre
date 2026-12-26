using Cove.Core.Compose;
using Cove.Core.Contracts;

namespace Cove.Compose.Host;

/// <summary>
/// Hosts live DwmRegisterThumbnail overlays directly on a MonitorHost's WS_EX_NOREDIRECTIONBITMAP
/// Visual Host HWND (rendered by DWM above painted card backgrounds). Deduplicates redundant
/// DwmUpdateThumbnailProperties calls for 120Hz Alt+Tab scrolling and Dock hover previews.
/// </summary>
public sealed class DwmThumbnailHost : IDisposable
{
    private sealed class Slot
    {
        public nint SourceHwnd;
        public nint ThumbnailHandle;
        public int SourceWidth;
        public int SourceHeight;
        public ScreenRect LastDestPx;
        public ScreenRect? LastSourcePx;
        public byte LastOpacity;
        public bool HasSent;
    }

    private readonly nint _destinationVisualHwnd;
    private readonly IWindowEffectsService _effects;
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private bool _disposed;

    public DwmThumbnailHost(nint destinationVisualHwnd, IWindowEffectsService effects)
    {
        _destinationVisualHwnd = destinationVisualHwnd;
        _effects = effects;
    }

    public bool TryRegister(string slotKey, nint sourceHwnd, out int sourceWidth, out int sourceHeight)
    {
        sourceWidth = 0;
        sourceHeight = 0;
        if (_disposed || _destinationVisualHwnd == 0 || sourceHwnd == 0 || sourceHwnd == _destinationVisualHwnd)
            return false;

        if (_slots.TryGetValue(slotKey, out var existing))
        {
            if (existing.SourceHwnd == sourceHwnd && existing.ThumbnailHandle != 0)
            {
                sourceWidth = existing.SourceWidth;
                sourceHeight = existing.SourceHeight;
                return true;
            }
            Unregister(slotKey);
        }

        nint handle = _effects.RegisterDwmThumbnail(_destinationVisualHwnd, sourceHwnd);
        if (handle == 0) return false;

        _effects.TryQueryDwmThumbnailSourceSize(handle, out sourceWidth, out sourceHeight);
        _slots[slotKey] = new Slot
        {
            SourceHwnd = sourceHwnd,
            ThumbnailHandle = handle,
            SourceWidth = sourceWidth,
            SourceHeight = sourceHeight
        };
        return true;
    }

    /// <summary>
    /// Updates thumbnail destination rect (in MonitorHost DIPs), opacity, and optional source crop
    /// (for Alt+Tab overflow horizontal clipping) only when values actually changed.
    /// </summary>
    public bool UpdateDip(
        string slotKey,
        RectF destinationDip,
        float dpiScale,
        byte opacity = 255,
        ScreenRect? sourceCropPx = null)
    {
        if (_disposed || !_slots.TryGetValue(slotKey, out var slot) || slot.ThumbnailHandle == 0)
            return false;

        var destPx = destinationDip.ToPhysicalPixels(dpiScale);
        if (destPx.IsEmpty || opacity == 0)
        {
            if (slot.HasSent && slot.LastOpacity == 0)
                return true;
            slot.LastOpacity = 0;
            slot.HasSent = true;
            return _effects.UpdateDwmThumbnail(slot.ThumbnailHandle, new ScreenRect(0, 0, 1, 1), opacity: 0, sourceRectPx: null);
        }

        if (slot.HasSent &&
            slot.LastDestPx == destPx &&
            slot.LastSourcePx == sourceCropPx &&
            slot.LastOpacity == opacity)
        {
            return true;
        }

        slot.LastDestPx = destPx;
        slot.LastSourcePx = sourceCropPx;
        slot.LastOpacity = opacity;
        slot.HasSent = true;
        return _effects.UpdateDwmThumbnail(slot.ThumbnailHandle, destPx, opacity, sourceCropPx);
    }

    /// <summary>
    /// Computes an aspect-preserving letterboxed rect inside <paramref name="boxDip"/> for a registered thumbnail.
    /// </summary>
    public RectF ComputeFittedRectDip(string slotKey, RectF boxDip)
    {
        if (!_slots.TryGetValue(slotKey, out var slot) || slot.SourceWidth <= 0 || slot.SourceHeight <= 0)
            return boxDip;

        float srcAspect = (float)slot.SourceWidth / slot.SourceHeight;
        float boxAspect = boxDip.Width / MathF.Max(1f, boxDip.Height);
        float w, h;
        if (srcAspect > boxAspect)
        {
            w = boxDip.Width;
            h = w / srcAspect;
        }
        else
        {
            h = boxDip.Height;
            w = h * srcAspect;
        }
        return new RectF(
            boxDip.Left + (boxDip.Width - w) * 0.5f,
            boxDip.Top + (boxDip.Height - h) * 0.5f,
            w,
            h);
    }

    public void Unregister(string slotKey)
    {
        if (_slots.Remove(slotKey, out var slot) && slot.ThumbnailHandle != 0)
            _effects.UnregisterDwmThumbnail(slot.ThumbnailHandle);
    }

    public void UnregisterAll()
    {
        foreach (var slot in _slots.Values)
        {
            if (slot.ThumbnailHandle != 0)
                _effects.UnregisterDwmThumbnail(slot.ThumbnailHandle);
        }
        _slots.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
    }
}
