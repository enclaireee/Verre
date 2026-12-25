using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Cove.Core.Contracts;

namespace Cove.DesignSystem.Controls;

/// <summary>
/// Clean ambient bridge so Cove.DesignSystem can invoke Win32 DWM/Acrylic effects
/// via the Cove.Core IWindowEffectsService contract without referencing Cove.Win32 directly.
/// </summary>
public static class WindowEffectsBridge
{
    public static IWindowEffectsService? Current { get; private set; }

    public static void Register(IWindowEffectsService service) => Current = service;
}

/// <summary>
/// Hardware-accelerated non-layered Cove Indirect Glass overlay window (AllowsTransparency=False + WindowChrome
/// + Windows 11 native DWMWCP_ROUND 8px corners + live-adaptive Acrylic blur + 1px directional specular rim
/// + subtle top catch-light + built-in 120Hz spring presence transforms).
/// </summary>
public abstract class AcrylicGlassWindow : Window
{
    private readonly Border _rimBorder;
    private readonly Grid _chromeGrid;
    private readonly ContentPresenter _contentHost;
    private readonly ScaleTransform _contentScale = new(1.0, 1.0);
    private readonly TranslateTransform _contentSlide = new(0, 0);
    private bool _acrylicDirty;
    private bool _blurActive;

    protected bool ApplyNoActivateStyle { get; init; }
    protected bool ClickThrough { get; init; }
    protected bool HideFromTaskSwitcher { get; init; } = true;
    protected byte DarkAcrylicAlpha { get; init; } = 216;
    protected byte LightAcrylicAlpha { get; init; } = 228;
    protected byte DarkVeilAlpha { get; init; } = 74;
    protected byte LightVeilAlpha { get; init; } = 60;
    // Matches Windows 11 DWMWCP_ROUND exact 8px hardware corner radius
    protected CornerRadius GlassCornerRadius { get; init; } = new(8);

    protected AcrylicGlassWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Transparent;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(-1),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        var tg = new TransformGroup();
        tg.Children.Add(_contentScale);
        tg.Children.Add(_contentSlide);

        _contentHost = new ContentPresenter
        {
            RenderTransform = tg,
            RenderTransformOrigin = new Point(0.5, 0.35)
        };

        // Crisp 1px directional top catch-light (no artificial vertical glare band)
        var topCatch = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 12, 0),
            IsHitTestVisible = false
        };
        topCatch.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        _chromeGrid = new Grid { ClipToBounds = true };
        _chromeGrid.Children.Add(_contentHost);
        _chromeGrid.Children.Add(topCatch);

        _rimBorder = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            SnapsToDevicePixels = true,
            Child = _chromeGrid
        };
        _rimBorder.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        _rimBorder.SetResourceReference(Border.BackgroundProperty, "GlassFlyoutFill");

        Content = _rimBorder;
        SourceInitialized += OnGlassSourceInitialized;
        IsVisibleChanged += OnGlassIsVisibleChanged;
        AdaptiveThemeManager.ThemeApplied += OnAdaptiveThemeApplied;
    }

    protected void SetGlassContent(UIElement content, Thickness? padding = null)
    {
        _rimBorder.Padding = padding ?? new Thickness(12);
        _contentHost.Content = content;
    }

    protected void ApplySpringPresence(double p, double slideDistanceDip = -8.0, double minScale = 0.972)
    {
        double clamped = Math.Clamp(p, 0.0, 1.04);
        Opacity = Math.Clamp(clamped, 0.0, 1.0);
        double s = minScale + ((1.0 - minScale) * clamped);
        _contentScale.ScaleX = s;
        _contentScale.ScaleY = s;
        _contentSlide.Y = slideDistanceDip * (1.0 - clamped);
    }

    private void OnGlassSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        if (HideFromTaskSwitcher)
            WindowEffectsBridge.Current?.ApplyToolWindowStyle(hwnd, noActivate: ApplyNoActivateStyle, clickThrough: ClickThrough);
        WindowEffectsBridge.Current?.SetRoundedCorners(hwnd, round: true);
        _rimBorder.CornerRadius = GlassCornerRadius;

        // Skip allocating DWM Acrylic surfaces during off-screen Prewarm() calls
        if (Left < -4000 || Top < -4000)
        {
            _acrylicDirty = true;
            return;
        }

        RefreshAcrylicBackdrop();
    }

    private void OnAdaptiveThemeApplied(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded) return;
            if (IsVisible)
                RefreshAcrylicBackdrop();
            else
                _acrylicDirty = true;
        });
    }

    private void OnGlassIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsLoaded) return;

        if (IsVisible)
        {
            if (Left >= -4000 && Top >= -4000 && (!_blurActive || _acrylicDirty))
                RefreshAcrylicBackdrop();
        }
        else if (_blurActive)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
                WindowEffectsBridge.Current?.DisableBlur(hwnd);
            _blurActive = false;
            _acrylicDirty = true;
        }
    }

    protected void ForceForegroundActivate()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            WindowEffectsBridge.Current?.ForceFocusWindow(hwnd);
        Activate();
    }

    public void RefreshAcrylicBackdrop()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0 || WindowEffectsBridge.Current is null) return;

        _acrylicDirty = false;
        _blurActive = true;
        bool light = AdaptiveThemeManager.IsCurrentlyLight;
        double opacityFactor = Math.Clamp(AdaptiveThemeManager.CurrentGlassOpacity / 0.78, 0.55, 1.22);
        Color tint = AdaptiveThemeManager.CurrentGlassTint;

        if (light)
        {
            byte acAlpha = (byte)Math.Clamp((int)Math.Round(LightAcrylicAlpha * opacityFactor), 156, 248);
            byte veilAlpha = (byte)Math.Clamp((int)Math.Round(LightVeilAlpha * opacityFactor), 36, 130);
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, acAlpha, tint.R, tint.G, tint.B);
            var brush = new SolidColorBrush(Color.FromArgb(veilAlpha, tint.R, tint.G, tint.B));
            brush.Freeze();
            _rimBorder.Background = brush;
        }
        else
        {
            byte acAlpha = (byte)Math.Clamp((int)Math.Round(DarkAcrylicAlpha * opacityFactor), 144, 246);
            byte veilAlpha = (byte)Math.Clamp((int)Math.Round(DarkVeilAlpha * opacityFactor), 42, 145);
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, acAlpha, tint.R, tint.G, tint.B);
            var brush = new SolidColorBrush(Color.FromArgb(veilAlpha, tint.R, tint.G, tint.B));
            brush.Freeze();
            _rimBorder.Background = brush;
        }
    }

    protected void PositionOnCursorMonitor(double widthDip, double heightDip, double verticalBias = 0.44)
    {
        var mon = WindowEffectsBridge.Current?.GetMonitorForCursor();
        if (mon is null)
        {
            Left = Math.Round((SystemParameters.PrimaryScreenWidth - widthDip) / 2.0);
            Top = Math.Round(Math.Max(40, (SystemParameters.PrimaryScreenHeight - heightDip) * verticalBias));
            return;
        }

        double scale = Math.Max(0.5, mon.DpiScale);
        double workLeft = mon.WorkAreaPx.Left / scale;
        double workTop = mon.WorkAreaPx.Top / scale;
        double workWidth = mon.WorkAreaPx.Width / scale;
        double workHeight = mon.WorkAreaPx.Height / scale;

        Left = Math.Round(workLeft + Math.Max(8, (workWidth - widthDip) / 2.0));
        Top = Math.Round(workTop + Math.Max(12, (workHeight - heightDip) * verticalBias));
    }

    protected override void OnClosed(EventArgs e)
    {
        IsVisibleChanged -= OnGlassIsVisibleChanged;
        AdaptiveThemeManager.ThemeApplied -= OnAdaptiveThemeApplied;
        base.OnClosed(e);
    }
}
