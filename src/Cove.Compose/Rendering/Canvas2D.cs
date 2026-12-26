using System.Numerics;
using Cove.Compose.Interop;
using Cove.Core.Compose;
using Cove.Core.Theme;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.Graphics.DirectWrite;
using Windows.Win32.Graphics.Dxgi.Common;

namespace Cove.Compose.Rendering;

/// <summary>
/// Safe, ergonomic Direct2D + DirectWrite drawing canvas over a single BeginDraw scope.
/// Automatically handles DIP-to-physical DPI transform, tabular numerals (tnum), crisp rounded
/// vector icons, rounded bitmap clips, and deterministic brush/layer lifetime.
/// </summary>
public sealed unsafe class Canvas2D : IDisposable
{
    private readonly WarpGraphicsContext _gfx;
    private readonly ID2D1DeviceContext* _dc;
    private readonly float _dpiScale;
    private readonly float _offsetX;
    private readonly float _offsetY;
    private ID2D1SolidColorBrush* _solidBrush;
    private bool _disposed;

    internal Canvas2D(WarpGraphicsContext gfx, ID2D1DeviceContext* dc, float dpiScale, float offsetX, float offsetY)
    {
        _gfx = gfx;
        _dc = dc;
        _dpiScale = MathF.Max(0.5f, dpiScale);
        _offsetX = offsetX;
        _offsetY = offsetY;

        _dc->SetDpi(96f, 96f);
        _dc->SetUnitMode(D2D1_UNIT_MODE.D2D1_UNIT_MODE_DIPS);
        _dc->SetAntialiasMode(D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
        _dc->SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE.D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        ResetTransform();

        var white = RgbaColor.White.ToD2D();
        ID2D1SolidColorBrush* b = null;
        _dc->CreateSolidColorBrush(&white, null, &b);
        _solidBrush = b;
    }

    public float DpiScale => _dpiScale;

    public void ResetTransform()
    {
        var m = (Matrix3x2.CreateScale(_dpiScale) * Matrix3x2.CreateTranslation(_offsetX, _offsetY)).ToD2DMatrix();
        _dc->SetTransform(in m);
    }

    private ID2D1Brush* Solid(RgbaColor color)
    {
        var c = color.ToD2D();
        _solidBrush->SetColor(&c);
        return (ID2D1Brush*)_solidBrush;
    }

    public void Clear(RgbaColor color = default)
    {
        var c = color.ToD2D();
        _dc->Clear(&c);
    }

    public void FillRect(RectF rect, RgbaColor color)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        var r = ToD2DRect(rect);
        _dc->FillRectangle(&r, Solid(color));
    }

    public void FillRoundedRect(RectF rect, float radius, RgbaColor color)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        var rr = ToRoundedRect(rect, radius);
        _dc->FillRoundedRectangle(&rr, Solid(color));
    }

    public void FillRoundedRectGradient(
        RectF rect,
        float radius,
        RgbaColor startColor,
        RgbaColor endColor,
        bool horizontal = false)
    {
        if (rect.IsEmpty) return;
        D2D1_GRADIENT_STOP* stops = stackalloc D2D1_GRADIENT_STOP[2];
        stops[0] = new D2D1_GRADIENT_STOP { position = 0f, color = startColor.ToD2D() };
        stops[1] = new D2D1_GRADIENT_STOP { position = 1f, color = endColor.ToD2D() };

        ID2D1GradientStopCollection* stopCol = null;
        _dc->CreateGradientStopCollection(stops, 2, D2D1_GAMMA.D2D1_GAMMA_2_2, D2D1_EXTEND_MODE.D2D1_EXTEND_MODE_CLAMP, &stopCol);
        if (stopCol == null) return;
        try
        {
            var props = new D2D1_LINEAR_GRADIENT_BRUSH_PROPERTIES
            {
                startPoint = new D2D_POINT_2F { x = rect.Left, y = rect.Top },
                endPoint = horizontal
                    ? new D2D_POINT_2F { x = rect.Right, y = rect.Top }
                    : new D2D_POINT_2F { x = rect.Left, y = rect.Bottom }
            };
            ID2D1LinearGradientBrush* lgb = null;
            _dc->CreateLinearGradientBrush(&props, null, stopCol, &lgb);
            if (lgb == null) return;
            try
            {
                var rr = ToRoundedRect(rect, radius);
                _dc->FillRoundedRectangle(&rr, (ID2D1Brush*)lgb);
            }
            finally
            {
                lgb->Release();
            }
        }
        finally
        {
            stopCol->Release();
        }
    }

    public void StrokeRoundedRect(RectF rect, float radius, RgbaColor color, float strokeWidth = 1f)
    {
        if (color.A == 0 || rect.IsEmpty) return;
        float inset = strokeWidth * 0.5f;
        var rr = ToRoundedRect(rect.Inflate(-inset, -inset), MathF.Max(0f, radius - inset));
        _dc->DrawRoundedRectangle(&rr, Solid(color), strokeWidth, null);
    }

    public void FillEllipse(float cx, float cy, float rx, float ry, RgbaColor color)
    {
        if (color.A == 0 || rx <= 0 || ry <= 0) return;
        var el = new D2D1_ELLIPSE { point = new D2D_POINT_2F { x = cx, y = cy }, radiusX = rx, radiusY = ry };
        _dc->FillEllipse(&el, Solid(color));
    }

    public void StrokeEllipse(float cx, float cy, float rx, float ry, RgbaColor color, float strokeWidth = 1.5f)
    {
        if (color.A == 0 || rx <= 0 || ry <= 0) return;
        var el = new D2D1_ELLIPSE { point = new D2D_POINT_2F { x = cx, y = cy }, radiusX = rx, radiusY = ry };
        _dc->DrawEllipse(&el, Solid(color), strokeWidth, _gfx.RoundedStrokeStyle);
    }

    public void DrawLine(float x1, float y1, float x2, float y2, RgbaColor color, float strokeWidth = 1f)
    {
        if (color.A == 0) return;
        _dc->DrawLine(
            new D2D_POINT_2F { x = x1, y = y1 },
            new D2D_POINT_2F { x = x2, y = y2 },
            Solid(color),
            strokeWidth,
            _gfx.RoundedStrokeStyle);
    }

    /// <summary>
    /// Draws a circular progress arc (used by Focus Timer and AI Usage ring indicators).
    /// </summary>
    public void DrawProgressRing(float cx, float cy, float radius, float progress01, RgbaColor trackColor, RgbaColor fillColor, float strokeWidth = 2f)
    {
        StrokeEllipse(cx, cy, radius, radius, trackColor, strokeWidth);
        float p = Math.Clamp(progress01, 0f, 1f);
        if (p <= 0.001f) return;
        if (p >= 0.999f)
        {
            StrokeEllipse(cx, cy, radius, radius, fillColor, strokeWidth);
            return;
        }

        float startAngle = -MathF.PI * 0.5f;
        float sweepAngle = p * MathF.PI * 2f;
        float endAngle = startAngle + sweepAngle;

        float sx = cx + MathF.Cos(startAngle) * radius;
        float sy = cy + MathF.Sin(startAngle) * radius;
        float ex = cx + MathF.Cos(endAngle) * radius;
        float ey = cy + MathF.Sin(endAngle) * radius;

        ID2D1PathGeometry* geom = null;
        _gfx.D2DFactory->CreatePathGeometry(&geom);
        if (geom == null) return;
        try
        {
            ID2D1GeometrySink* sink = null;
            geom->Open(&sink);
            try
            {
                sink->BeginFigure(new D2D_POINT_2F { x = sx, y = sy }, D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_HOLLOW);
                var arc = new D2D1_ARC_SEGMENT
                {
                    point = new D2D_POINT_2F { x = ex, y = ey },
                    size = new D2D_SIZE_F { width = radius, height = radius },
                    rotationAngle = 0f,
                    sweepDirection = D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE,
                    arcSize = sweepAngle > MathF.PI ? D2D1_ARC_SIZE.D2D1_ARC_SIZE_LARGE : D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL
                };
                sink->AddArc(&arc);
                sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
                sink->Close();
            }
            finally
            {
                sink->Release();
            }

            _dc->DrawGeometry((ID2D1Geometry*)geom, Solid(fillColor), strokeWidth, _gfx.RoundedStrokeStyle);
        }
        finally
        {
            geom->Release();
        }
    }

    /// <summary>
    /// Draws any CoveIconPaths 24x24 vector icon scaled crisply into the target box.
    /// </summary>
    public void DrawIcon(
        string svgPathData,
        float x,
        float y,
        float size,
        RgbaColor color,
        bool filled = false,
        float strokeWidth24 = 1.65f)
    {
        if (color.A == 0 || size <= 0f) return;

        ID2D1PathGeometry* geom = _gfx.GetOrCreateIconGeometry(svgPathData);
        float scale = size / 24f;

        _dc->GetTransform(out D2D_MATRIX_3X2_F prev);
        var local = (Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(x, y) * prev.ToMatrix3x2()).ToD2DMatrix();
        _dc->SetTransform(in local);
        try
        {
            if (filled)
                _dc->FillGeometry((ID2D1Geometry*)geom, Solid(color), null);
            else
                _dc->DrawGeometry((ID2D1Geometry*)geom, Solid(color), strokeWidth24, _gfx.RoundedStrokeStyle);
        }
        finally
        {
            _dc->SetTransform(in prev);
        }
    }

    public void DrawText(
        string text,
        RectF bounds,
        RgbaColor color,
        float fontSize = 12f,
        TextFontRole role = TextFontRole.Primary,
        TextWeight weight = TextWeight.Regular,
        bool tabularNumerals = false,
        bool centerH = false,
        bool rightAlign = false,
        bool centerV = true,
        bool ellipsis = true)
    {
        if (string.IsNullOrEmpty(text) || color.A == 0 || bounds.IsEmpty) return;

        var hAlign = rightAlign
            ? DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_TRAILING
            : (centerH ? DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_CENTER : DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING);
        var vAlign = centerV
            ? DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER
            : DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_NEAR;

        IDWriteTextFormat* fmt = _gfx.GetOrCreateTextFormat(role, weight, fontSize, hAlign, vAlign, ellipsis);

        if (!tabularNumerals)
        {
            var r = ToD2DRect(bounds);
            fixed (char* pText = text)
            {
                _dc->DrawText(
                    pText,
                    (uint)text.Length,
                    fmt,
                    &r,
                    Solid(color),
                    D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP,
                    DWRITE_MEASURING_MODE.DWRITE_MEASURING_MODE_NATURAL);
            }
            return;
        }

        // Apply OpenType 'tnum' tabular numerals via IDWriteTextLayout
        IDWriteTextLayout* layout = null;
        fixed (char* pText = text)
        {
            _gfx.DWriteFactory->CreateTextLayout(pText, (uint)text.Length, fmt, bounds.Width, bounds.Height, &layout);
        }
        if (layout == null) return;
        try
        {
            if (_gfx.TabularTypography != null)
            {
                layout->SetTypography(_gfx.TabularTypography, new DWRITE_TEXT_RANGE { startPosition = 0, length = (uint)text.Length });
            }
            _dc->DrawTextLayout(
                new D2D_POINT_2F { x = bounds.Left, y = bounds.Top },
                layout,
                Solid(color),
                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        finally
        {
            layout->Release();
        }
    }

    public (float Width, float Height) MeasureText(
        string text,
        float fontSize = 12f,
        TextFontRole role = TextFontRole.Primary,
        TextWeight weight = TextWeight.Regular,
        bool tabularNumerals = false,
        float maxWidth = 4096f)
    {
        if (string.IsNullOrEmpty(text))
            return (0f, fontSize * 1.3f);

        IDWriteTextFormat* fmt = _gfx.GetOrCreateTextFormat(
            role, weight, fontSize,
            DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_NEAR,
            ellipsis: false);

        IDWriteTextLayout* layout = null;
        fixed (char* pText = text)
        {
            _gfx.DWriteFactory->CreateTextLayout(pText, (uint)text.Length, fmt, maxWidth, 4096f, &layout);
        }
        if (layout == null) return (0f, fontSize * 1.3f);
        try
        {
            if (tabularNumerals && _gfx.TabularTypography != null)
                layout->SetTypography(_gfx.TabularTypography, new DWRITE_TEXT_RANGE { startPosition = 0, length = (uint)text.Length });

            DWRITE_TEXT_METRICS metrics;
            layout->GetMetrics(&metrics);
            return (metrics.widthIncludingTrailingWhitespace, metrics.height);
        }
        finally
        {
            layout->Release();
        }
    }

    /// <summary>
    /// Draws text with highlighted fuzzy-match character indices (used by Cove Command Spotlight).
    /// </summary>
    public void DrawHighlightedText(
        string text,
        IReadOnlyList<int>? matchIndices,
        RectF bounds,
        RgbaColor baseColor,
        RgbaColor highlightColor,
        float fontSize = 13f,
        TextFontRole role = TextFontRole.Primary,
        TextWeight weight = TextWeight.Regular)
    {
        if (string.IsNullOrEmpty(text) || bounds.IsEmpty) return;

        if (matchIndices is null || matchIndices.Count == 0)
        {
            DrawText(text, bounds, baseColor, fontSize, role, weight);
            return;
        }

        IDWriteTextFormat* fmt = _gfx.GetOrCreateTextFormat(
            role, weight, fontSize,
            DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING,
            DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
            ellipsis: true);

        IDWriteTextLayout* layout = null;
        fixed (char* pText = text)
        {
            _gfx.DWriteFactory->CreateTextLayout(pText, (uint)text.Length, fmt, bounds.Width, bounds.Height, &layout);
        }
        if (layout == null) return;

        ID2D1SolidColorBrush* accentBrush = null;
        try
        {
            var ac = highlightColor.ToD2D();
            _dc->CreateSolidColorBrush(&ac, null, &accentBrush);

            for (int i = 0; i < matchIndices.Count; i++)
            {
                int idx = matchIndices[i];
                if (idx >= 0 && idx < text.Length)
                {
                    var range = new DWRITE_TEXT_RANGE { startPosition = (uint)idx, length = 1 };
                    layout->SetFontWeight(DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD, range);
                    if (accentBrush != null)
                        layout->SetDrawingEffect((Windows.Win32.System.Com.IUnknown*)accentBrush, range);
                }
            }

            _dc->DrawTextLayout(
                new D2D_POINT_2F { x = bounds.Left, y = bounds.Top },
                layout,
                Solid(baseColor),
                D2D1_DRAW_TEXT_OPTIONS.D2D1_DRAW_TEXT_OPTIONS_CLIP);
        }
        finally
        {
            if (accentBrush != null) accentBrush->Release();
            layout->Release();
        }
    }

    public void DrawBitmap(DecodedBitmap? bitmap, RectF destRect, float opacity = 1f, float cornerRadius = 0f)
    {
        if (bitmap is null || bitmap.Width <= 0 || bitmap.Height <= 0 || destRect.IsEmpty || opacity <= 0.001f)
            return;

        var props = new D2D1_BITMAP_PROPERTIES1
        {
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_PREMULTIPLIED
            },
            dpiX = 96f,
            dpiY = 96f
        };

        ID2D1Bitmap1* bmp = null;
        fixed (byte* pPix = bitmap.PbgraPixels)
        {
            _dc->CreateBitmap(
                new D2D_SIZE_U { width = (uint)bitmap.Width, height = (uint)bitmap.Height },
                pPix,
                (uint)(bitmap.Width * 4),
                &props,
                &bmp);
        }
        if (bmp == null) return;

        try
        {
            var dst = ToD2DRect(destRect);
            if (cornerRadius > 0.5f)
            {
                using (PushRoundedClip(destRect, cornerRadius))
                {
                    _dc->DrawBitmap((ID2D1Bitmap*)bmp, &dst, opacity, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, null);
                }
            }
            else
            {
                _dc->DrawBitmap((ID2D1Bitmap*)bmp, &dst, opacity, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_LINEAR, null);
            }
        }
        finally
        {
            bmp->Release();
        }
    }

    public void PushRectClip(RectF rect)
    {
        var r = ToD2DRect(rect);
        _dc->PushAxisAlignedClip(&r, D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE);
    }

    public void PopRectClip() => _dc->PopAxisAlignedClip();

    public IDisposable PushRoundedClip(RectF rect, float radius, float opacity = 1f)
    {
        ID2D1RoundedRectangleGeometry* geom = null;
        var rr = ToRoundedRect(rect, radius);
        _gfx.D2DFactory->CreateRoundedRectangleGeometry(&rr, &geom);

        var layerParams = new D2D1_LAYER_PARAMETERS1
        {
            contentBounds = ToD2DRect(rect),
            geometricMask = (ID2D1Geometry*)geom,
            maskAntialiasMode = D2D1_ANTIALIAS_MODE.D2D1_ANTIALIAS_MODE_PER_PRIMITIVE,
            maskTransform = Matrix3x2.Identity.ToD2DMatrix(),
            opacity = opacity,
            opacityBrush = null,
            layerOptions = D2D1_LAYER_OPTIONS1.D2D1_LAYER_OPTIONS1_NONE
        };
        _dc->PushLayer(&layerParams, null);
        return new LayerScope(_dc, geom);
    }

    private sealed class LayerScope(ID2D1DeviceContext* dc, ID2D1RoundedRectangleGeometry* geom) : IDisposable
    {
        private bool _popped;
        public void Dispose()
        {
            if (_popped) return;
            _popped = true;
            dc->PopLayer();
            if (geom != null) geom->Release();
        }
    }

    private static D2D_RECT_F ToD2DRect(RectF r) => new()
    {
        left = r.Left,
        top = r.Top,
        right = r.Right,
        bottom = r.Bottom
    };

    private static D2D1_ROUNDED_RECT ToRoundedRect(RectF r, float radius) => new()
    {
        rect = ToD2DRect(r),
        radiusX = radius,
        radiusY = radius
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NativeHelpers.SafeRelease(ref _solidBrush);
    }
}
