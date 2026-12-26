using System.Diagnostics;
using System.Numerics;
using Cove.Compose.Effects;
using Cove.Compose.Interop;
using Cove.Compose.Rendering;
using Cove.Core.Physics;
using Cove.Core.Theme;
using Windows.UI.Composition;

namespace Cove.Compose.Primitives;

public enum GlassBackdropMode : byte
{
    /// <summary>Live DWM HostBackdropBrush blur over desktop/windows behind Cove.</summary>
    HostAcrylic,
    /// <summary>Live DWM BackdropBrush nested blur over existing Cove panels (for menus/tooltips/Ctrl+K).</summary>
    NestedAcrylic,
    /// <summary>Always-obsidian Center Cove surface (#09090C vertical gradient).</summary>
    Obsidian,
    /// <summary>Transparent passthrough (no fill/blur — e.g. BareTransparent top bar or MinimalIcons dock).</summary>
    Bare
}

/// <summary>
/// Reusable Cove Indirect Glass primitive driven by a SINGLE CompositionPropertySet
/// (x, y, width, height, radius, opacity, scaleX, scaleY) with GPU ExpressionAnimations and
/// interruptible SpringScalarNaturalMotionAnimations synced with Cove.Core.Physics.DampedSpring.
/// Renders concentric elevation shadow + live backdrop blur + 1px directional specular rim +
/// 1px top catch-light + rounded-clipped content layer with ZERO D2D repaints during motion!
/// </summary>
public sealed class GlassSurfaceNode : IDisposable
{
    private static readonly Stopwatch MonoClock = Stopwatch.StartNew();

    private readonly WarpGraphicsContext _gfx;
    private readonly Compositor _compositor;
    private readonly GlassBackdropMode _backdropMode;
    private readonly bool _withMicroGrain;

    private readonly CompositionPropertySet _props;
    private readonly ContainerVisual _root;

    // Concentric zero-shader elevation shadows
    private readonly ShapeVisual _shadowAmbientVisual;
    private readonly CompositionRoundedRectangleGeometry _shadowAmbientGeom;
    private readonly CompositionColorBrush _shadowAmbientBrush;
    private readonly ShapeVisual _shadowContactVisual;
    private readonly CompositionRoundedRectangleGeometry _shadowContactGeom;
    private readonly CompositionColorBrush _shadowContactBrush;

    // Backdrop visual (HostAcrylic / NestedAcrylic / Obsidian)
    private readonly SpriteVisual _backdropVisual;
    private readonly CompositionRoundedRectangleGeometry _clipGeometry;
    private readonly CompositionGeometricClip _roundedClip;
    private CompositionEffectBrush? _acrylicBrush;
    private CompositionLinearGradientBrush? _obsidianBrush;

    // 1px directional specular rim + 1px warm horizontal top catch-light
    private readonly ShapeVisual _rimVisual;
    private readonly CompositionRoundedRectangleGeometry _rimGeometry;
    private readonly CompositionLinearGradientBrush _rimGradient;
    private readonly SpriteVisual _topCatchVisual;
    private readonly CompositionLinearGradientBrush _topCatchGradient;

    // Clipped child content container
    private readonly ContainerVisual _contentContainer;

    // Analytical shadow springs for exact interruptible mid-flight velocity handoff
    private readonly TrackedSpring _xSpring;
    private readonly TrackedSpring _ySpring;
    private readonly TrackedSpring _wSpring;
    private readonly TrackedSpring _hSpring;
    private readonly TrackedSpring _rSpring;
    private readonly TrackedSpring _opacitySpring;
    private readonly TrackedSpring _scaleXSpring;
    private readonly TrackedSpring _scaleYSpring;

    private float _dpiScale = 1f;
    private float _blurAmount = 24f;
    private bool _showShadow = true;
    private bool _showRim = true;
    private bool _showTopCatch = true;
    private bool _disposed;

    public Visual RootVisual => _root;
    public ContainerVisual ContentContainer => _contentContainer;
    public CompositionPropertySet Properties => _props;
    public bool RespectReduceMotion { get; set; } = true;

    private bool IsReducedMotion => RespectReduceMotion && !NativeHelpers.IsClientAreaAnimationEnabled();
    private static double NowSec => MonoClock.Elapsed.TotalSeconds;

    public GlassSurfaceNode(
        WarpGraphicsContext gfx,
        GlassBackdropMode backdropMode = GlassBackdropMode.HostAcrylic,
        bool withMicroGrain = false,
        float dpiScale = 1f)
    {
        _gfx = gfx;
        _compositor = gfx.Compositor;
        _backdropMode = backdropMode;
        _withMicroGrain = withMicroGrain;
        _dpiScale = MathF.Max(0.5f, dpiScale);

        double now = NowSec;
        _xSpring = new TrackedSpring(0, SpringConfig.FlyoutOpen, now);
        _ySpring = new TrackedSpring(0, SpringConfig.FlyoutOpen, now);
        _wSpring = new TrackedSpring(100, SpringConfig.FlyoutOpen, now);
        _hSpring = new TrackedSpring(40, SpringConfig.FlyoutOpen, now);
        _rSpring = new TrackedSpring(8, SpringConfig.FlyoutOpen, now);
        _opacitySpring = new TrackedSpring(1, SpringConfig.FlyoutOpen, now);
        _scaleXSpring = new TrackedSpring(1, SpringConfig.FlyoutOpen, now);
        _scaleYSpring = new TrackedSpring(1, SpringConfig.FlyoutOpen, now);

        // Single driving CompositionPropertySet in physical pixels
        _props = _compositor.CreatePropertySet();
        _props.InsertScalar("x", 0f);
        _props.InsertScalar("y", 0f);
        _props.InsertScalar("width", 100f);
        _props.InsertScalar("height", 40f);
        _props.InsertScalar("radius", 8f);
        _props.InsertScalar("opacity", 1f);
        _props.InsertScalar("scaleX", 1f);
        _props.InsertScalar("scaleY", 1f);
        _props.InsertScalar("dpi", _dpiScale);

        _root = _compositor.CreateContainerVisual();
        _root.Opacity = 1f;
        _root.Scale = Vector3.One;
        BindExpression(_root, "Offset", "Vector3(p.x, p.y, 0)");
        BindExpression(_root, "CenterPoint", "Vector3(p.width * 0.5, p.height * 0.35, 0)");

        // 1. Concentric zero-shader ambient + contact shadows
        _shadowAmbientBrush = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(26, 0, 0, 0));
        _shadowAmbientGeom = _compositor.CreateRoundedRectangleGeometry();
        BindExpression(_shadowAmbientGeom, "Size", "Vector2(p.width + 10.0 * p.dpi, p.height + 10.0 * p.dpi)");
        BindExpression(_shadowAmbientGeom, "CornerRadius", "Vector2(p.radius + 5.0 * p.dpi, p.radius + 5.0 * p.dpi)");
        var ambientShape = _compositor.CreateSpriteShape(_shadowAmbientGeom);
        ambientShape.FillBrush = _shadowAmbientBrush;
        _shadowAmbientVisual = _compositor.CreateShapeVisual();
        _shadowAmbientVisual.Shapes.Add(ambientShape);
        BindExpression(_shadowAmbientVisual, "Size", "Vector2(p.width + 12.0 * p.dpi, p.height + 12.0 * p.dpi)");
        BindExpression(_shadowAmbientVisual, "Offset", "Vector3(-5.0 * p.dpi, -2.0 * p.dpi, 0)");

        _shadowContactBrush = _compositor.CreateColorBrush(Windows.UI.Color.FromArgb(48, 0, 0, 0));
        _shadowContactGeom = _compositor.CreateRoundedRectangleGeometry();
        BindExpression(_shadowContactGeom, "Size", "Vector2(p.width + 4.0 * p.dpi, p.height + 4.0 * p.dpi)");
        BindExpression(_shadowContactGeom, "CornerRadius", "Vector2(p.radius + 2.0 * p.dpi, p.radius + 2.0 * p.dpi)");
        var contactShape = _compositor.CreateSpriteShape(_shadowContactGeom);
        contactShape.FillBrush = _shadowContactBrush;
        _shadowContactVisual = _compositor.CreateShapeVisual();
        _shadowContactVisual.Shapes.Add(contactShape);
        BindExpression(_shadowContactVisual, "Size", "Vector2(p.width + 6.0 * p.dpi, p.height + 6.0 * p.dpi)");
        BindExpression(_shadowContactVisual, "Offset", "Vector3(-2.0 * p.dpi, 1.0 * p.dpi, 0)");

        // 2. Shared live rounded clip geometry
        _clipGeometry = _compositor.CreateRoundedRectangleGeometry();
        BindExpression(_clipGeometry, "Size", "Vector2(Max(1.0, p.width), Max(1.0, p.height))");
        BindExpression(_clipGeometry, "CornerRadius", "Vector2(Min(p.radius, Min(p.width, p.height) * 0.5), Min(p.radius, Min(p.width, p.height) * 0.5))");
        _roundedClip = _compositor.CreateGeometricClip(_clipGeometry);

        // 3. Backdrop visual (live HostAcrylic / NestedAcrylic / Obsidian)
        _backdropVisual = _compositor.CreateSpriteVisual();
        BindExpression(_backdropVisual, "Size", "Vector2(Max(1.0, p.width), Max(1.0, p.height))");
        _backdropVisual.Clip = _roundedClip;

        if (_backdropMode == GlassBackdropMode.HostAcrylic)
        {
            _blurAmount = 24f;
            _acrylicBrush = _gfx.Effects.CreateHostGlassBrush(RgbaColor.FromArgb(196, 18, 18, 21), _blurAmount, _withMicroGrain);
            _backdropVisual.Brush = _acrylicBrush;
        }
        else if (_backdropMode == GlassBackdropMode.NestedAcrylic)
        {
            _blurAmount = 18f;
            _acrylicBrush = _gfx.Effects.CreateNestedGlassBrush(RgbaColor.FromArgb(220, 20, 20, 25), _blurAmount);
            _backdropVisual.Brush = _acrylicBrush;
        }
        else if (_backdropMode == GlassBackdropMode.Obsidian)
        {
            _obsidianBrush = _compositor.CreateLinearGradientBrush();
            _obsidianBrush.StartPoint = new Vector2(0, 0);
            _obsidianBrush.EndPoint = new Vector2(0, 1);
            _obsidianBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0f, Windows.UI.Color.FromArgb(254, 15, 17, 23)));
            _obsidianBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1f, Windows.UI.Color.FromArgb(254, 7, 8, 11)));
            _backdropVisual.Brush = _obsidianBrush;
        }

        // 4. Clipped child content container
        _contentContainer = _compositor.CreateContainerVisual();
        BindExpression(_contentContainer, "Size", "Vector2(Max(1.0, p.width), Max(1.0, p.height))");
        _contentContainer.Clip = _roundedClip;

        // 5. 1px horizontal top catch-light (warm #FFF8EE reflection)
        _topCatchGradient = _compositor.CreateLinearGradientBrush();
        _topCatchGradient.StartPoint = new Vector2(0, 0);
        _topCatchGradient.EndPoint = new Vector2(1, 0);
        _topCatchVisual = _compositor.CreateSpriteVisual();
        _topCatchVisual.Brush = _topCatchGradient;
        BindExpression(_topCatchVisual, "Offset", "Vector3(12.0 * p.dpi, 1.0, 0)");
        BindExpression(_topCatchVisual, "Size", "Vector2(Max(0.0, p.width - 24.0 * p.dpi), 1.0)");

        // 6. 1px directional specular rim (ShapeVisual stroked dynamically on DWM GPU)
        _rimGradient = _compositor.CreateLinearGradientBrush();
        _rimGradient.StartPoint = new Vector2(0, 0);
        _rimGradient.EndPoint = new Vector2(0, 1);
        _rimGeometry = _compositor.CreateRoundedRectangleGeometry();
        _rimGeometry.Offset = new Vector2(0.5f, 0.5f);
        BindExpression(_rimGeometry, "Size", "Vector2(Max(1.0, p.width - 1.0), Max(1.0, p.height - 1.0))");
        BindExpression(_rimGeometry, "CornerRadius", "Vector2(Max(0.0, Min(p.radius, Min(p.width, p.height) * 0.5) - 0.5), Max(0.0, Min(p.radius, Min(p.width, p.height) * 0.5) - 0.5))");

        var rimShape = _compositor.CreateSpriteShape(_rimGeometry);
        rimShape.StrokeBrush = _rimGradient;
        rimShape.StrokeThickness = 1.0f;

        _rimVisual = _compositor.CreateShapeVisual();
        _rimVisual.Shapes.Add(rimShape);
        BindExpression(_rimVisual, "Size", "Vector2(Max(1.0, p.width), Max(1.0, p.height))");

        _root.Children.InsertAtTop(_shadowAmbientVisual);
        _root.Children.InsertAtTop(_shadowContactVisual);
        _root.Children.InsertAtTop(_backdropVisual);
        _root.Children.InsertAtTop(_contentContainer);
        _root.Children.InsertAtTop(_topCatchVisual);
        _root.Children.InsertAtTop(_rimVisual);

        ApplyTheme(CoveThemePalette.Build(CoveThemePalette.DefaultStartupSample, new Core.Config.ThemeSettings()));
    }

    public void SetChromeVisibility(bool showShadow, bool showRim, bool showTopCatch, bool showBackdrop = true)
    {
        _showShadow = showShadow;
        _showRim = showRim;
        _showTopCatch = showTopCatch;
        _shadowAmbientVisual.IsVisible = showShadow;
        _shadowContactVisual.IsVisible = showShadow;
        _rimVisual.IsVisible = showRim;
        _topCatchVisual.IsVisible = showTopCatch;
        _backdropVisual.IsVisible = showBackdrop && _backdropMode != GlassBackdropMode.Bare;
    }

    public void SetDpiScale(float dpiScale)
    {
        _dpiScale = MathF.Max(0.5f, dpiScale);
        _props.InsertScalar("dpi", _dpiScale);
    }

    public void ApplyTheme(CoveThemePalette palette, RgbaColor? customTint = null, float? blurAmount = null)
    {
        if (blurAmount is { } b)
            _blurAmount = b;

        _shadowAmbientBrush.Color = palette.ShadowAmbient.ToWinUiColor();
        _shadowContactBrush.Color = palette.ShadowContact.ToWinUiColor();

        if (_backdropMode == GlassBackdropMode.Obsidian)
        {
            if (_obsidianBrush is not null)
            {
                _obsidianBrush.ColorStops.Clear();
                _obsidianBrush.ColorStops.Add(_compositor.CreateColorGradientStop(0f, palette.NotchSurfaceTop.ToWinUiColor()));
                _obsidianBrush.ColorStops.Add(_compositor.CreateColorGradientStop(1f, palette.NotchSurfaceBottom.ToWinUiColor()));
            }
            SetRimGradient(palette.NotchRimTop, palette.NotchRimMid, palette.NotchRimBottom);
            SetCatchGradient(palette.NotchTopCatchPeak);
            return;
        }

        if (_acrylicBrush is not null)
        {
            RgbaColor tint = customTint ?? (_backdropMode == GlassBackdropMode.NestedAcrylic
                ? palette.ContextMenuFill
                : palette.GlassFlyoutFill);
            GlassEffectFactory.UpdateBrush(_acrylicBrush, tint, _blurAmount);
        }

        SetRimGradient(palette.SpecularRimTop, palette.SpecularRimMid, palette.SpecularRimBottom);
        SetCatchGradient(palette.SpecularTopCatchPeak);
    }

    private void SetRimGradient(RgbaColor top, RgbaColor mid, RgbaColor bottom)
    {
        _rimGradient.ColorStops.Clear();
        _rimGradient.ColorStops.Add(_compositor.CreateColorGradientStop(0f, top.ToWinUiColor()));
        _rimGradient.ColorStops.Add(_compositor.CreateColorGradientStop(0.5f, mid.ToWinUiColor()));
        _rimGradient.ColorStops.Add(_compositor.CreateColorGradientStop(1f, bottom.ToWinUiColor()));
    }

    private void SetCatchGradient(RgbaColor peak)
    {
        var edge = peak.WithAlpha(0).ToWinUiColor();
        _topCatchGradient.ColorStops.Clear();
        _topCatchGradient.ColorStops.Add(_compositor.CreateColorGradientStop(0f, edge));
        _topCatchGradient.ColorStops.Add(_compositor.CreateColorGradientStop(0.5f, peak.ToWinUiColor()));
        _topCatchGradient.ColorStops.Add(_compositor.CreateColorGradientStop(1f, edge));
    }

    public void SnapBoundsDip(float xDip, float yDip, float widthDip, float heightDip, float radiusDip)
    {
        double now = NowSec;
        SnapScalar("x", _xSpring, xDip * _dpiScale, now);
        SnapScalar("y", _ySpring, yDip * _dpiScale, now);
        SnapScalar("width", _wSpring, MathF.Max(1f, widthDip * _dpiScale), now);
        SnapScalar("height", _hSpring, MathF.Max(1f, heightDip * _dpiScale), now);
        SnapScalar("radius", _rSpring, MathF.Max(0f, radiusDip * _dpiScale), now);
    }

    public void AnimateBoundsDip(
        float xDip,
        float yDip,
        float widthDip,
        float heightDip,
        float radiusDip,
        SpringConfig config)
    {
        double now = NowSec;
        AnimateScalar("x", _xSpring, xDip * _dpiScale, config, now);
        AnimateScalar("y", _ySpring, yDip * _dpiScale, config, now);
        AnimateScalar("width", _wSpring, MathF.Max(1f, widthDip * _dpiScale), config, now);
        AnimateScalar("height", _hSpring, MathF.Max(1f, heightDip * _dpiScale), config, now);
        AnimateScalar("radius", _rSpring, MathF.Max(0f, radiusDip * _dpiScale), config, now);
    }

    public void AnimateOpacity(float target01, SpringConfig config)
    {
        float clamped = Math.Clamp(target01, 0f, 1f);
        double now = NowSec;
        float start = (float)_opacitySpring.SampleAt(now).Value;
        _opacitySpring.SnapTo(clamped, now);

        // Drive _root.Opacity directly (never via ExpressionAnimation!) so DWM releases
        // its intermediate opacity layer on completion and preserves full HostBackdropBrush blur.
        var kf = _compositor.CreateScalarKeyFrameAnimation();
        bool isClosing = clamped < start;
        int durMs = IsReducedMotion ? 120 : (isClosing ? 95 : 145);
        kf.Duration = TimeSpan.FromMilliseconds(durMs);
        kf.InsertKeyFrame(0f, Math.Clamp(start, 0f, 1f));
        kf.InsertKeyFrame(1f, clamped, _compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f)));
        _root.StartAnimation("Opacity", kf);
    }

    public void SnapOpacity(float value01)
    {
        float clamped = Math.Clamp(value01, 0f, 1f);
        _opacitySpring.SnapTo(clamped, NowSec);
        _root.StopAnimation("Opacity");
        _root.Opacity = clamped;
    }

    public void AnimateScale(float targetScale, SpringConfig config)
    {
        double now = NowSec;
        var px = _scaleXSpring.Retarget(targetScale, now, config, reduceMotion: IsReducedMotion);
        _scaleYSpring.Retarget(targetScale, now, config, reduceMotion: IsReducedMotion);
        if (px.SnapImmediately)
        {
            _root.StopAnimation("Scale");
            _root.Scale = new Vector3(px.FinalValue, px.FinalValue, 1f);
            return;
        }

        var anim = _compositor.CreateSpringVector3Animation();
        anim.Period = px.Period;
        anim.DampingRatio = px.DampingRatio;
        anim.InitialValue = new Vector3(px.InitialValue, px.InitialValue, 1f);
        anim.InitialVelocity = new Vector3(px.InitialVelocity, px.InitialVelocity, 0f);
        anim.FinalValue = new Vector3(px.FinalValue, px.FinalValue, 1f);
        _root.StartAnimation("Scale", anim);
    }

    public void SnapScale(float scale)
    {
        double now = NowSec;
        _scaleXSpring.SnapTo(scale, now);
        _scaleYSpring.SnapTo(scale, now);
        _root.StopAnimation("Scale");
        _root.Scale = new Vector3(scale, scale, 1f);
    }

    public void AnimateYDip(float yDip, SpringConfig config) =>
        AnimateScalar("y", _ySpring, yDip * _dpiScale, config, NowSec);

    public void SetVisible(bool visible) => _root.IsVisible = visible;

    private void SnapScalar(string propName, TrackedSpring spring, float value, double now)
    {
        spring.SnapTo(value, now);
        _props.StopAnimation(propName);
        _props.InsertScalar(propName, value);
    }

    private void AnimateScalar(string propName, TrackedSpring spring, float target, SpringConfig config, double now)
    {
        var p = spring.Retarget(target, now, config, reduceMotion: IsReducedMotion);
        if (p.SnapImmediately)
        {
            _props.StopAnimation(propName);
            _props.InsertScalar(propName, p.FinalValue);
            return;
        }

        var anim = _compositor.CreateSpringScalarAnimation();
        anim.Period = p.Period;
        anim.DampingRatio = p.DampingRatio;
        anim.InitialValue = p.InitialValue;
        anim.InitialVelocity = p.InitialVelocity;
        anim.FinalValue = p.FinalValue;
        _props.StartAnimation(propName, anim);
    }

    private void BindExpression(CompositionObject target, string property, string expr)
    {
        var ea = _compositor.CreateExpressionAnimation(expr);
        ea.SetReferenceParameter("p", _props);
        target.StartAnimation(property, ea);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _acrylicBrush?.Dispose();
        _obsidianBrush?.Dispose();
        _shadowAmbientBrush.Dispose();
        _shadowContactBrush.Dispose();
        _shadowAmbientGeom.Dispose();
        _shadowContactGeom.Dispose();
        _shadowAmbientVisual.Dispose();
        _shadowContactVisual.Dispose();
        _rimGradient.Dispose();
        _rimGeometry.Dispose();
        _rimVisual.Dispose();
        _topCatchGradient.Dispose();
        _topCatchVisual.Dispose();
        _clipGeometry.Dispose();
        _roundedClip.Dispose();
        _backdropVisual.Dispose();
        _contentContainer.Dispose();
        _root.Dispose();
        _props.Dispose();
    }
}
