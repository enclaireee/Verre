using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Motion;

namespace Verre.DesignSystem.Controls;

/// <summary>
/// Clean ambient bridge so Verre.DesignSystem can invoke Win32 DWM/Acrylic effects
/// via the Verre.Core IWindowEffectsService contract without referencing Verre.Win32 directly.
/// </summary>
public static class WindowEffectsBridge
{
    public static IWindowEffectsService? Current { get; private set; }

    public static void Register(IWindowEffectsService service) => Current = service;
}

/// <summary>
/// Hardware-accelerated non-layered Tahoe Liquid Rim overlay window (AllowsTransparency=False + WindowChrome
/// + Windows 11 native DWMWCP_ROUND + Acrylic blur + optical top sheen + 1px directional specular rim
/// + built-in 120Hz SpringHost entrance/exit scale &amp; slide transforms).
/// </summary>
public abstract class AcrylicGlassWindow : Window
{
    private readonly Border _rimBorder;
    private readonly Grid _chromeGrid;
    private readonly ContentPresenter _contentHost;
    private readonly ScaleTransform _contentScale = new(1.0, 1.0);
    private readonly TranslateTransform _contentSlide = new(0, 0);

    protected bool ApplyNoActivateStyle { get; init; }
    protected bool ClickThrough { get; init; }
    protected bool HideFromTaskSwitcher { get; init; } = true;
    protected byte DarkAcrylicAlpha { get; init; } = 212;
    protected byte LightAcrylicAlpha { get; init; } = 226;
    protected byte DarkVeilAlpha { get; init; } = 74;
    protected byte LightVeilAlpha { get; init; } = 62;
    protected CornerRadius GlassCornerRadius { get; init; } = new(8);

    protected AcrylicGlassWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = false;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Transparent;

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

        // Subtle optical glass sheen along the upper edge
        var sheen = new Border
        {
            Height = 72,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(8, 8, 0, 0),
            IsHitTestVisible = false
        };
        sheen.SetResourceReference(Border.BackgroundProperty, "OverlaySheenBrush");

        // 1px directional top catch-light reflection
        var topCatch = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 12, 0),
            IsHitTestVisible = false
        };
        topCatch.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        _chromeGrid = new Grid { ClipToBounds = true };
        _chromeGrid.Children.Add(sheen);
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
    }

    protected void SetGlassContent(UIElement content, Thickness? padding = null)
    {
        _rimBorder.Padding = padding ?? new Thickness(10);
        _contentHost.Content = content;
    }

    /// <summary>
    /// Applies a lush 120Hz macOS Tahoe spring entrance/exit transform (scale + vertical glide + opacity)
    /// driven by progress p in [0..1] (allows slight organic overshoot).
    /// </summary>
    protected void ApplySpringPresence(double p, double slideDistanceDip = -10.0, double minScale = 0.968)
    {
        double clamped = Math.Clamp(p, 0.0, 1.05);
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
        RefreshAcrylicBackdrop();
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

        bool light = AdaptiveThemeManager.IsCurrentlyLight;
        if (light)
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, LightAcrylicAlpha, 240, 244, 250);
        else
            WindowEffectsBridge.Current.EnableAcrylicBlur(hwnd, DarkAcrylicAlpha, 14, 17, 24);

        // Rich obsidian / pearl veil so text and icons stay crisp over any busy wallpaper or window
        _rimBorder.Background = light
            ? new SolidColorBrush(Color.FromArgb(LightVeilAlpha, 248, 250, 255))
            : new SolidColorBrush(Color.FromArgb(DarkVeilAlpha, 10, 13, 20));
    }

    protected void PositionOnCursorMonitor(double widthDip, double heightDip, double verticalBias = 0.44)
    {
        var mon = WindowEffectsBridge.Current?.GetMonitorForCursor();
        if (mon is null)
        {
            Left = (SystemParameters.PrimaryScreenWidth - widthDip) / 2.0;
            Top = Math.Max(40, (SystemParameters.PrimaryScreenHeight - heightDip) * verticalBias);
            return;
        }

        double scale = Math.Max(0.5, mon.DpiScale);
        double workLeft = mon.WorkAreaPx.Left / scale;
        double workTop = mon.WorkAreaPx.Top / scale;
        double workWidth = mon.WorkAreaPx.Width / scale;
        double workHeight = mon.WorkAreaPx.Height / scale;

        Left = workLeft + Math.Max(8, (workWidth - widthDip) / 2.0);
        Top = workTop + Math.Max(12, (workHeight - heightDip) * verticalBias);
    }
}
