using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Cove.Compose.Effects;
using Cove.Compose.Interop;
using Cove.Core.Contracts;
using Cove.Core.Icons;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI.Composition;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct2D;
using Windows.Win32.Graphics.Direct2D.Common;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.DirectWrite;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;
using Windows.Win32.Graphics.Imaging;
using Windows.Win32.System.Com;

namespace Cove.Compose.Rendering;

public sealed record DecodedBitmap(int Width, int Height, byte[] PbgraPixels);

public enum TextWeight : byte
{
    Regular,
    Medium,
    SemiBold,
    Bold
}

public enum TextFontRole : byte
{
    Primary, // Segoe UI Variable Text
    Display, // Segoe UI Variable Display
    Mono     // Cascadia Code
}

/// <summary>
/// Strict WARP-only Direct3D11 + Direct2D 1.1 + DirectWrite + WIC rendering engine for Cove.Compose.
/// NEVER initializes a hardware GPU device — uses D3D_DRIVER_TYPE_WARP so Cove.exe never loads
/// igc64.dll, igd9*, or d3d9.dll while dwm.exe composites surfaces and backdrop blur on the GPU.
/// </summary>
public sealed unsafe class WarpGraphicsContext : IDisposable
{
    private const uint D3D11SdkVersion = 7;

    private readonly Compositor _compositor;
    private ID3D11Device* _d3dDevice;
    private ID3D11DeviceContext* _d3dContext;
    private IDXGIDevice* _dxgiDevice;
    private ID2D1Factory1* _d2dFactory;
    private ID2D1Device* _d2dDevice;
    private IDWriteFactory* _dwriteFactory;
    private IDWriteTypography* _tabularTypography;
    private IWICImagingFactory* _wicFactory;
    private ID2D1StrokeStyle* _roundedStrokeStyle;

    private readonly Dictionary<string, nint> _iconGeometryCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(TextFontRole, TextWeight, int, DWRITE_TEXT_ALIGNMENT, DWRITE_PARAGRAPH_ALIGNMENT, bool), nint> _textFormatCache = new();
    private readonly Dictionary<(TextFontRole, TextWeight, int), nint> _ellipsisTrimCache = new();

    private CompositionGraphicsDevice _graphicsDevice;
    private CompositionDrawingSurface? _noiseSurface;
    private CompositionSurfaceBrush? _noiseBrush;
    private bool _disposed;

    public Compositor Compositor => _compositor;
    public CompositionGraphicsDevice GraphicsDevice => _graphicsDevice;
    public GlassEffectFactory Effects { get; }
    public D2DIconCache IconCache { get; }
    internal ID2D1Factory1* D2DFactory => _d2dFactory;
    internal IDWriteFactory* DWriteFactory => _dwriteFactory;
    internal IDWriteTypography* TabularTypography => _tabularTypography;
    internal ID2D1StrokeStyle* RoundedStrokeStyle => _roundedStrokeStyle;

    public WarpGraphicsContext(Compositor compositor, IIconProvider? iconProvider = null)
    {
        _compositor = compositor;

        CreateWarpDevices();
        CreateDirectWriteAndWic();

        _graphicsDevice = CompositionInterop.CreateGraphicsDevice(_compositor, _d2dDevice);
        _graphicsDevice.RenderingDeviceReplaced += OnRenderingDeviceReplaced;

        Effects = new GlassEffectFactory(_compositor);
        BuildMicroGrainNoiseBrush();
        Effects.SetMicroGrainNoiseBrush(_noiseBrush);

        IconCache = new D2DIconCache(this, iconProvider);
    }

    private void CreateWarpDevices()
    {
        D3D_FEATURE_LEVEL[] levels =
        [
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_1,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_0
        ];

        ID3D11Device* d3dDev = null;
        ID3D11DeviceContext* d3dCtx = null;
        D3D_FEATURE_LEVEL chosen;

        fixed (D3D_FEATURE_LEVEL* pLevels = levels)
        {
            HRESULT hr = PInvoke.D3D11CreateDevice(
                pAdapter: null,
                DriverType: D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
                Software: HMODULE.Null,
                Flags: D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                pFeatureLevels: pLevels,
                FeatureLevels: (uint)levels.Length,
                SDKVersion: D3D11SdkVersion,
                ppDevice: &d3dDev,
                pFeatureLevel: &chosen,
                ppImmediateContext: &d3dCtx);
            NativeHelpers.ThrowIfFailed(hr, "D3D11CreateDevice(WARP)");
        }

        _d3dDevice = d3dDev;
        _d3dContext = d3dCtx;

        Guid iidDxgi = typeof(IDXGIDevice).GUID;
        HRESULT hrDxgi = ((IUnknown*)_d3dDevice)->QueryInterface(in iidDxgi, out void* dxgiVoid);
        NativeHelpers.ThrowIfFailed(hrDxgi, "QueryInterface(IDXGIDevice)");
        _dxgiDevice = (IDXGIDevice*)dxgiVoid;

        if (_d2dFactory == null)
        {
            var opts = new D2D1_FACTORY_OPTIONS { debugLevel = D2D1_DEBUG_LEVEL.D2D1_DEBUG_LEVEL_NONE };
            Guid iidD2dFactory = typeof(ID2D1Factory1).GUID;
            HRESULT hrFac = PInvoke.D2D1CreateFactory(
                D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED,
                in iidD2dFactory,
                opts,
                out void* factoryVoid);
            NativeHelpers.ThrowIfFailed(hrFac, "D2D1CreateFactory");
            _d2dFactory = (ID2D1Factory1*)factoryVoid;

            var strokeProps = new D2D1_STROKE_STYLE_PROPERTIES
            {
                startCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
                endCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
                dashCap = D2D1_CAP_STYLE.D2D1_CAP_STYLE_ROUND,
                lineJoin = D2D1_LINE_JOIN.D2D1_LINE_JOIN_ROUND,
                miterLimit = 4f
            };
            ID2D1StrokeStyle* strokeStyle = null;
            _d2dFactory->CreateStrokeStyle(&strokeProps, null, 0, &strokeStyle);
            _roundedStrokeStyle = strokeStyle;
        }

        ID2D1Device* d2dDev = null;
        _d2dFactory->CreateDevice(_dxgiDevice, &d2dDev);
        _d2dDevice = d2dDev;
    }

    private void CreateDirectWriteAndWic()
    {
        Guid iidDWrite = typeof(IDWriteFactory).GUID;
        HRESULT hrDw = PInvoke.DWriteCreateFactory(
            DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED,
            in iidDWrite,
            out void* dwriteVoid);
        NativeHelpers.ThrowIfFailed(hrDw, "DWriteCreateFactory");
        _dwriteFactory = (IDWriteFactory*)dwriteVoid;

        IDWriteTypography* typo = null;
        _dwriteFactory->CreateTypography(&typo);
        if (typo != null)
        {
            typo->AddFontFeature(new DWRITE_FONT_FEATURE
            {
                nameTag = DWRITE_FONT_FEATURE_TAG.DWRITE_FONT_FEATURE_TAG_TABULAR_FIGURES,
                parameter = 1
            });
            _tabularTypography = typo;
        }

        Guid clsidWic = PInvoke.CLSID_WICImagingFactory;
        Guid iidWic = typeof(IWICImagingFactory).GUID;
        HRESULT hrWic = PInvoke.CoCreateInstance(
            in clsidWic,
            null,
            CLSCTX.CLSCTX_INPROC_SERVER,
            in iidWic,
            out void* wicVoid);
        NativeHelpers.ThrowIfFailed(hrWic, "CoCreateInstance(WICImagingFactory)");
        _wicFactory = (IWICImagingFactory*)wicVoid;
    }

    private void OnRenderingDeviceReplaced(CompositionGraphicsDevice sender, RenderingDeviceReplacedEventArgs args)
    {
        if (_disposed) return;
        try
        {
            NativeHelpers.SafeRelease(ref _d2dDevice);
            NativeHelpers.SafeRelease(ref _dxgiDevice);
            NativeHelpers.SafeRelease(ref _d3dContext);
            NativeHelpers.SafeRelease(ref _d3dDevice);
            CreateWarpDevices();
            CompositionInterop.SetRenderingDevice(_graphicsDevice, _d2dDevice);
            BuildMicroGrainNoiseBrush();
            Effects.SetMicroGrainNoiseBrush(_noiseBrush);
        }
        catch
        {
            // Keep existing surface intact if transient device reset occurs.
        }
    }

    /// <summary>
    /// Generates a subtle 64x64 optical micro-grain tile matching GlassNoiseBrush in DESIGN.md.
    /// </summary>
    private void BuildMicroGrainNoiseBrush()
    {
        const int sz = 64;
        _noiseBrush?.Dispose();
        _noiseSurface?.Dispose();

        _noiseSurface = _graphicsDevice.CreateDrawingSurface(
            new Size(sz, sz),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);

        byte[] pixels = new byte[sz * sz * 4];
        uint state = 0x5EED_C0DE;
        for (int i = 0; i < sz * sz; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            byte luma = (byte)(state & 0xFF);
            byte a = (byte)(luma > 180 ? 8 : (luma < 72 ? 6 : 2));
            byte v = luma > 128 ? (byte)255 : (byte)0;
            byte pm = (byte)((v * a) / 255);
            int o = i * 4;
            pixels[o] = pm;
            pixels[o + 1] = pm;
            pixels[o + 2] = pm;
            pixels[o + 3] = a;
        }

        ID2D1DeviceContext* dc = CompositionInterop.BeginDraw(_noiseSurface, out var offset);
        try
        {
            var bmpProps = new D2D1_BITMAP_PROPERTIES1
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
            fixed (byte* pPix = pixels)
            {
                dc->CreateBitmap(new D2D_SIZE_U { width = sz, height = sz }, pPix, sz * 4, &bmpProps, &bmp);
            }
            if (bmp != null)
            {
                try
                {
                    var clear = new D2D1_COLOR_F();
                    dc->Clear(&clear);
                    var dst = new D2D_RECT_F
                    {
                        left = offset.X,
                        top = offset.Y,
                        right = offset.X + sz,
                        bottom = offset.Y + sz
                    };
                    dc->DrawBitmap((ID2D1Bitmap*)bmp, &dst, 1f, D2D1_BITMAP_INTERPOLATION_MODE.D2D1_BITMAP_INTERPOLATION_MODE_NEAREST_NEIGHBOR, null);
                }
                finally
                {
                    bmp->Release();
                }
            }
        }
        finally
        {
            dc->Release();
            CompositionInterop.EndDraw(_noiseSurface);
        }

        _noiseBrush = _compositor.CreateSurfaceBrush(_noiseSurface);
        _noiseBrush.Stretch = CompositionStretch.None;
    }

    public CompositionDrawingSurface CreateDrawingSurface(int widthPx, int heightPx) =>
        _graphicsDevice.CreateDrawingSurface(
            new Size(Math.Max(1, widthPx), Math.Max(1, heightPx)),
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            DirectXAlphaMode.Premultiplied);

    /// <summary>
    /// Releases idle WARP/DXGI staging buffers back to the OS when large transient overlays close.
    /// </summary>
    public void TrimIdleMemory()
    {
        if (_disposed || _dxgiDevice == null) return;
        try
        {
            if (_d3dContext != null)
            {
                _d3dContext->ClearState();
                _d3dContext->Flush();
            }

            Guid iidDxgi3 = typeof(IDXGIDevice3).GUID;
            if (((IUnknown*)_dxgiDevice)->QueryInterface(in iidDxgi3, out void* p3).Succeeded && p3 != null)
            {
                try { ((IDXGIDevice3*)p3)->Trim(); }
                finally { ((IUnknown*)p3)->Release(); }
            }
        }
        catch { }
    }

    internal ID2D1PathGeometry* GetOrCreateIconGeometry(string svgPathData)
    {
        if (_iconGeometryCache.TryGetValue(svgPathData, out nint cached))
            return (ID2D1PathGeometry*)cached;

        var commands = SvgPathParser.Parse(svgPathData);
        ID2D1PathGeometry* geom = null;
        _d2dFactory->CreatePathGeometry(&geom);

        ID2D1GeometrySink* sink = null;
        geom->Open(&sink);
        try
        {
            sink->SetFillMode(D2D1_FILL_MODE.D2D1_FILL_MODE_WINDING);
            bool figureOpen = false;

            for (int i = 0; i < commands.Length; i++)
            {
                var c = commands[i];
                switch (c.Kind)
                {
                    case SvgCommandKind.MoveTo:
                        if (figureOpen)
                            sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);
                        sink->BeginFigure(new D2D_POINT_2F { x = c.X, y = c.Y }, D2D1_FIGURE_BEGIN.D2D1_FIGURE_BEGIN_FILLED);
                        figureOpen = true;
                        break;

                    case SvgCommandKind.LineTo:
                        if (figureOpen)
                            sink->AddLine(new D2D_POINT_2F { x = c.X, y = c.Y });
                        break;

                    case SvgCommandKind.CubicTo:
                        if (figureOpen)
                        {
                            var bez = new D2D1_BEZIER_SEGMENT
                            {
                                point1 = new D2D_POINT_2F { x = c.X1, y = c.Y1 },
                                point2 = new D2D_POINT_2F { x = c.X2, y = c.Y2 },
                                point3 = new D2D_POINT_2F { x = c.X, y = c.Y }
                            };
                            sink->AddBezier(&bez);
                        }
                        break;

                    case SvgCommandKind.ArcTo:
                        if (figureOpen)
                        {
                            var arc = new D2D1_ARC_SEGMENT
                            {
                                point = new D2D_POINT_2F { x = c.X, y = c.Y },
                                size = new D2D_SIZE_F { width = c.X1, height = c.Y1 },
                                rotationAngle = c.RotationDeg,
                                sweepDirection = c.SweepClockwise
                                    ? D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_CLOCKWISE
                                    : D2D1_SWEEP_DIRECTION.D2D1_SWEEP_DIRECTION_COUNTER_CLOCKWISE,
                                arcSize = c.LargeArc
                                    ? D2D1_ARC_SIZE.D2D1_ARC_SIZE_LARGE
                                    : D2D1_ARC_SIZE.D2D1_ARC_SIZE_SMALL
                            };
                            sink->AddArc(&arc);
                        }
                        break;

                    case SvgCommandKind.CloseFigure:
                        if (figureOpen)
                        {
                            sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_CLOSED);
                            figureOpen = false;
                        }
                        break;
                }
            }

            if (figureOpen)
                sink->EndFigure(D2D1_FIGURE_END.D2D1_FIGURE_END_OPEN);

            sink->Close();
        }
        finally
        {
            sink->Release();
        }

        _iconGeometryCache[svgPathData] = (nint)geom;
        return geom;
    }

    internal IDWriteTextFormat* GetOrCreateTextFormat(
        TextFontRole role,
        TextWeight weight,
        float fontSizeDip,
        DWRITE_TEXT_ALIGNMENT align = DWRITE_TEXT_ALIGNMENT.DWRITE_TEXT_ALIGNMENT_LEADING,
        DWRITE_PARAGRAPH_ALIGNMENT valign = DWRITE_PARAGRAPH_ALIGNMENT.DWRITE_PARAGRAPH_ALIGNMENT_CENTER,
        bool ellipsis = true)
    {
        int sizeQuarter = (int)MathF.Round(fontSizeDip * 4f);
        var key = (role, weight, sizeQuarter, align, valign, ellipsis);
        if (_textFormatCache.TryGetValue(key, out nint cached))
            return (IDWriteTextFormat*)cached;

        string family = role switch
        {
            TextFontRole.Display => "Segoe UI Variable Display",
            TextFontRole.Mono => "Cascadia Code",
            _ => "Segoe UI Variable Text"
        };

        var dwriteWeight = weight switch
        {
            TextWeight.Medium => DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_MEDIUM,
            TextWeight.SemiBold => DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_SEMI_BOLD,
            TextWeight.Bold => DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_BOLD,
            _ => DWRITE_FONT_WEIGHT.DWRITE_FONT_WEIGHT_REGULAR
        };

        IDWriteTextFormat* fmt = null;
        fixed (char* pFam = family)
        fixed (char* pLoc = "en-us")
        {
            _dwriteFactory->CreateTextFormat(
                pFam,
                null,
                dwriteWeight,
                DWRITE_FONT_STYLE.DWRITE_FONT_STYLE_NORMAL,
                DWRITE_FONT_STRETCH.DWRITE_FONT_STRETCH_NORMAL,
                sizeQuarter / 4f,
                pLoc,
                &fmt);
        }

        fmt->SetTextAlignment(align);
        fmt->SetParagraphAlignment(valign);
        fmt->SetWordWrapping(ellipsis ? DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_NO_WRAP : DWRITE_WORD_WRAPPING.DWRITE_WORD_WRAPPING_WRAP);

        if (ellipsis)
        {
            var trimKey = (role, weight, sizeQuarter);
            if (!_ellipsisTrimCache.TryGetValue(trimKey, out nint inlinePtr))
            {
                IDWriteInlineObject* sign = null;
                _dwriteFactory->CreateEllipsisTrimmingSign(fmt, &sign);
                inlinePtr = (nint)sign;
                _ellipsisTrimCache[trimKey] = inlinePtr;
            }
            var trimming = new DWRITE_TRIMMING
            {
                granularity = DWRITE_TRIMMING_GRANULARITY.DWRITE_TRIMMING_GRANULARITY_CHARACTER
            };
            fmt->SetTrimming(&trimming, (IDWriteInlineObject*)inlinePtr);
        }

        _textFormatCache[key] = (nint)fmt;
        return fmt;
    }

    /// <summary>
    /// Decodes PNG / JPEG / ICO / BMP bytes to premultiplied 32bpp BGRA via native WIC (zero GDI+).
    /// Thread-safe: creates a lightweight local WIC factory if called off the UI thread.
    /// </summary>
    public DecodedBitmap? DecodeImageBytes(byte[]? encodedBytes, int maxDimensionPx = 0)
    {
        if (encodedBytes is null || encodedBytes.Length == 0)
            return null;

        IWICImagingFactory* wic = null;
        bool ownsWic = false;
        try
        {
            Guid clsidWic = PInvoke.CLSID_WICImagingFactory;
            Guid iidWic = typeof(IWICImagingFactory).GUID;
            HRESULT hr = PInvoke.CoCreateInstance(in clsidWic, null, CLSCTX.CLSCTX_INPROC_SERVER, in iidWic, out void* wicVoid);
            if (hr.Failed) return null;
            wic = (IWICImagingFactory*)wicVoid;
            ownsWic = true;

            IWICStream* stream = null;
            wic->CreateStream(&stream);
            try
            {
                fixed (byte* pBytes = encodedBytes)
                {
                    stream->InitializeFromMemory(pBytes, (uint)encodedBytes.Length);
                    IWICBitmapDecoder* decoder = wic->CreateDecoderFromStream((IStream*)stream, null, WICDecodeOptions.WICDecodeMetadataCacheOnDemand);
                    if (decoder == null) return null;
                    try
                    {
                        IWICBitmapFrameDecode* frame = null;
                        decoder->GetFrame(0, &frame);
                        if (frame == null) return null;
                        try
                        {
                            uint w = 0, h = 0;
                            frame->GetSize(&w, &h);
                            if (w == 0 || h == 0) return null;

                            IWICBitmapSource* source = (IWICBitmapSource*)frame;
                            IWICBitmapScaler* scaler = null;

                            if (maxDimensionPx > 0 && (w > (uint)maxDimensionPx || h > (uint)maxDimensionPx))
                            {
                                double scale = (double)maxDimensionPx / Math.Max(w, h);
                                uint nw = Math.Max(1u, (uint)Math.Round(w * scale));
                                uint nh = Math.Max(1u, (uint)Math.Round(h * scale));
                                wic->CreateBitmapScaler(&scaler);
                                scaler->Initialize(source, nw, nh, WICBitmapInterpolationMode.WICBitmapInterpolationModeFant);
                                source = (IWICBitmapSource*)scaler;
                                w = nw;
                                h = nh;
                            }

                            try
                            {
                                IWICFormatConverter* converter = null;
                                wic->CreateFormatConverter(&converter);
                                try
                                {
                                    Guid dstFmt = PInvoke.GUID_WICPixelFormat32bppPBGRA;
                                    converter->Initialize(
                                        source,
                                        &dstFmt,
                                        WICBitmapDitherType.WICBitmapDitherTypeNone,
                                        null,
                                        0.0,
                                        WICBitmapPaletteType.WICBitmapPaletteTypeCustom);

                                    uint stride = w * 4;
                                    byte[] pixels = new byte[stride * h];
                                    fixed (byte* pDst = pixels)
                                    {
                                        converter->CopyPixels(null, stride, (uint)pixels.Length, pDst);
                                    }
                                    return new DecodedBitmap((int)w, (int)h, pixels);
                                }
                                finally
                                {
                                    if (converter != null) converter->Release();
                                }
                            }
                            finally
                            {
                                if (scaler != null) scaler->Release();
                            }
                        }
                        finally
                        {
                            frame->Release();
                        }
                    }
                    finally
                    {
                        decoder->Release();
                    }
                }
            }
            finally
            {
                if (stream != null) stream->Release();
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ownsWic && wic != null) wic->Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _graphicsDevice.RenderingDeviceReplaced -= OnRenderingDeviceReplaced;

        foreach (nint ptr in _iconGeometryCache.Values)
            if (ptr != 0) ((IUnknown*)ptr)->Release();
        _iconGeometryCache.Clear();

        foreach (nint ptr in _textFormatCache.Values)
            if (ptr != 0) ((IUnknown*)ptr)->Release();
        _textFormatCache.Clear();

        foreach (nint ptr in _ellipsisTrimCache.Values)
            if (ptr != 0) ((IUnknown*)ptr)->Release();
        _ellipsisTrimCache.Clear();

        _noiseBrush?.Dispose();
        _noiseSurface?.Dispose();
        Effects.Dispose();
        _graphicsDevice.Dispose();

        NativeHelpers.SafeRelease(ref _roundedStrokeStyle);
        NativeHelpers.SafeRelease(ref _tabularTypography);
        NativeHelpers.SafeRelease(ref _wicFactory);
        NativeHelpers.SafeRelease(ref _dwriteFactory);
        NativeHelpers.SafeRelease(ref _d2dDevice);
        NativeHelpers.SafeRelease(ref _d2dFactory);
        NativeHelpers.SafeRelease(ref _dxgiDevice);
        NativeHelpers.SafeRelease(ref _d3dContext);
        NativeHelpers.SafeRelease(ref _d3dDevice);
    }
}

/// <summary>
/// Bounded 192-entry LRU icon cache decoding executable/file/window icons into PBGRA32 bitmaps
/// via native WIC (zero WPF BitmapImage, zero GDI+ leaks, immune to D2D device resets).
/// </summary>
public sealed class D2DIconCache
{
    private const int MaxEntries = 192;

    private static readonly HashSet<string> UniqueIconExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".lnk", ".ico", ".url", ".appref-ms", ".msc", ".cpl", ".scr", ".dll"
    };

    private readonly WarpGraphicsContext _gfx;
    private readonly IIconProvider? _iconProvider;
    private readonly object _sync = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, DecodedBitmap? Bitmap)>> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, DecodedBitmap? Bitmap)> _lru = new();
    private readonly ConcurrentDictionary<string, Task<DecodedBitmap?>> _inFlight = new(StringComparer.OrdinalIgnoreCase);

    public D2DIconCache(WarpGraphicsContext gfx, IIconProvider? iconProvider)
    {
        _gfx = gfx;
        _iconProvider = iconProvider;
    }

    public bool TryGet(string? path, nint hwnd, int decodePx, out DecodedBitmap? bitmap)
    {
        string key = BuildCacheKey(path, hwnd, decodePx, out _);
        return TryGetByKey(key, out bitmap);
    }

    public DecodedBitmap? GetOrLoad(string? path, nint hwnd, int decodePx)
    {
        string key = BuildCacheKey(path, hwnd, decodePx, out string? providerPath);
        if (TryGetByKey(key, out var cached))
            return cached;

        DecodedBitmap? bmp = LoadAndDecode(providerPath, hwnd, decodePx);
        PutByKey(key, bmp);
        return bmp;
    }

    public Task<DecodedBitmap?> GetOrLoadAsync(string? path, nint hwnd, int decodePx)
    {
        string key = BuildCacheKey(path, hwnd, decodePx, out string? providerPath);
        if (TryGetByKey(key, out var cached))
            return Task.FromResult(cached);

        return _inFlight.GetOrAdd(key, _key => Task.Run(() =>
        {
            try
            {
                var bmp = LoadAndDecode(providerPath, hwnd, decodePx);
                PutByKey(_key, bmp);
                return bmp;
            }
            finally
            {
                _inFlight.TryRemove(_key, out _);
            }
        }));
    }

    public DecodedBitmap? DecodeBytes(byte[]? bytes, int maxPx = 0) =>
        _gfx.DecodeImageBytes(bytes, maxPx);

    private DecodedBitmap? LoadAndDecode(string? providerPath, nint hwnd, int decodePx)
    {
        if (_iconProvider is null) return null;
        try
        {
            byte[]? png = _iconProvider.GetAppIconPng(providerPath, hwnd);
            return _gfx.DecodeImageBytes(png, decodePx);
        }
        catch
        {
            return null;
        }
    }

    private bool TryGetByKey(string key, out DecodedBitmap? bitmap)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }
        }
        bitmap = null;
        return false;
    }

    private void PutByKey(string key, DecodedBitmap? bitmap)
    {
        lock (_sync)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                _lru.Remove(existing);
                existing.Value = (key, bitmap);
                _lru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(string, DecodedBitmap?)>((key, bitmap));
            _lru.AddFirst(node);
            _map[key] = node;

            while (_lru.Count > MaxEntries && _lru.Last is { } oldest)
            {
                _lru.RemoveLast();
                _map.Remove(oldest.Value.Key);
            }
        }
    }

    private static string BuildCacheKey(string? path, nint hwnd, int decodePx, out string? providerPath)
    {
        providerPath = path;
        if (!string.IsNullOrWhiteSpace(path))
        {
            string ext = Path.GetExtension(path);
            if (!string.IsNullOrEmpty(ext) && !UniqueIconExtensions.Contains(ext) && !Directory.Exists(path))
                return $"ext:{ext.ToLowerInvariant()}@{decodePx}";
            return $"path:{path}@{decodePx}";
        }
        return $"hwnd:{hwnd}@{decodePx}";
    }
}
