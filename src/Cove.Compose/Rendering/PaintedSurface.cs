using System.Numerics;
using Cove.Compose.Interop;
using Windows.UI.Composition;
using Windows.Win32.Graphics.Direct2D;

namespace Cove.Compose.Rendering;

/// <summary>
/// DPI-aware CompositionDrawingSurface + SpriteVisual backed by Direct2D WARP.
/// Only repaints when explicitly invalidated — static/settled surfaces consume 0% CPU and 0 WARP calls.
/// </summary>
public sealed unsafe class PaintedSurface : IDisposable
{
    private readonly WarpGraphicsContext _gfx;
    private readonly CompositionDrawingSurface _surface;
    private readonly CompositionSurfaceBrush _brush;
    private readonly SpriteVisual _visual;

    private int _widthPx;
    private int _heightPx;
    private float _dpiScale = 1f;
    private bool _disposed;

    public SpriteVisual Visual => _visual;
    public CompositionSurfaceBrush Brush => _brush;
    public float WidthDip => _widthPx / _dpiScale;
    public float HeightDip => _heightPx / _dpiScale;

    public PaintedSurface(WarpGraphicsContext gfx, int initialWidthPx = 4, int initialHeightPx = 4, float dpiScale = 1f)
    {
        _gfx = gfx;
        _dpiScale = MathF.Max(0.5f, dpiScale);
        _widthPx = Math.Max(1, initialWidthPx);
        _heightPx = Math.Max(1, initialHeightPx);

        _surface = _gfx.CreateDrawingSurface(_widthPx, _heightPx);
        _brush = _gfx.Compositor.CreateSurfaceBrush(_surface);
        _brush.Stretch = CompositionStretch.Fill;
        _brush.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;

        _visual = _gfx.Compositor.CreateSpriteVisual();
        _visual.Brush = _brush;
        _visual.Size = new Vector2(_widthPx, _heightPx);
    }

    public void EnsureSizeDip(float widthDip, float heightDip, float dpiScale)
    {
        if (_disposed) return;
        _dpiScale = MathF.Max(0.5f, dpiScale);
        int wPx = Math.Max(1, (int)MathF.Ceiling(widthDip * _dpiScale));
        int hPx = Math.Max(1, (int)MathF.Ceiling(heightDip * _dpiScale));

        if (wPx != _widthPx || hPx != _heightPx)
        {
            _widthPx = wPx;
            _heightPx = hPx;
            CompositionInterop.ResizeSurface(_surface, wPx, hPx);
            _visual.Size = new Vector2(wPx, hPx);
        }
    }

    public void Paint(float widthDip, float heightDip, float dpiScale, Action<Canvas2D, float, float> draw)
    {
        if (_disposed) return;
        EnsureSizeDip(widthDip, heightDip, dpiScale);

        ID2D1DeviceContext* dc = CompositionInterop.BeginDraw(_surface, out var offset);
        try
        {
            using var canvas = new Canvas2D(_gfx, dc, _dpiScale, offset.X, offset.Y);
            draw(canvas, widthDip, heightDip);
        }
        finally
        {
            dc->Release();
            CompositionInterop.EndDraw(_surface);
        }
    }

    public void ShrinkToMinimal(bool trimDevice = false)
    {
        if (_disposed || (_widthPx <= 4 && _heightPx <= 4)) return;
        _widthPx = 4;
        _heightPx = 4;
        CompositionInterop.ResizeSurface(_surface, 4, 4);
        _visual.Size = new Vector2(4, 4);
        if (trimDevice)
            _gfx.TrimIdleMemory();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visual.Brush = null;
        _visual.Dispose();
        _brush.Dispose();
        _surface.Dispose();
    }
}
