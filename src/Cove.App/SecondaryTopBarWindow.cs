using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Microsoft.Win32;
using Cove.Core.Clock;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;
using Cove.Win32.Native;

namespace Cove.App;

/// <summary>
/// Whisper-quiet mirror Top Bar spawned automatically on secondary monitors when
/// MultiMonitorTopBar is enabled, displaying active workspace badge and synchronized tabular clock.
/// Supports live in-place style/layout updates without closing/recreating the window.
/// </summary>
public sealed class SecondaryTopBarWindow : Window
{
    private const double IslandShadowAllowance = 8;

    private static readonly DropShadowEffect IslandShadowLight = CreateFrozenShadow(0.14);
    private static readonly DropShadowEffect IslandShadowDark = CreateFrozenShadow(0.28);

    private static DropShadowEffect CreateFrozenShadow(double opacity)
    {
        var fx = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = 2,
            BlurRadius = 10,
            Opacity = opacity
        };
        fx.Freeze();
        return fx;
    }

    private readonly DisplayMonitorInfo _monitor;
    private readonly ISettingsStore _settingsStore;
    private readonly IWorkspaceService _workspaces;

    private readonly Grid _rootGrid;
    private readonly Border _railBackground;
    private readonly Border _railSheen;
    private readonly Border _bottomSpecularLine;
    private readonly Grid _layoutGrid;
    private readonly Grid _leftIsland;
    private readonly Grid _rightIsland;
    private readonly Border _leftShadow;
    private readonly Border _rightShadow;
    private readonly Border _leftGlass;
    private readonly Border _rightGlass;
    private readonly Border _leftGrain;
    private readonly Border _rightGrain;
    private readonly Border _leftSheen;
    private readonly Border _rightSheen;
    private readonly Border _leftRim;
    private readonly Border _rightRim;
    private readonly TextBlock _wsLabel;
    private readonly TextBlock _clockLabel;
    private readonly DispatcherTimer _clockTimer;
    private readonly EventHandler _timeChangedHandler;

    private string _lastBlurKey = string.Empty;
    private string _lastAppliedSignature = string.Empty;
    private string _lastClockText = string.Empty;
    private int _applyScheduled;
    private bool _isClosed;

    public string MonitorKey { get; }

    public static string BuildMonitorKey(DisplayMonitorInfo mon) =>
        $"{mon.BoundsPx.Left},{mon.BoundsPx.Top},{mon.BoundsPx.Width}x{mon.BoundsPx.Height}@{mon.DpiScale:F2}";

    public SecondaryTopBarWindow(DisplayMonitorInfo monitor, ISettingsStore settingsStore, IWorkspaceService workspaces)
    {
        _monitor = monitor;
        _settingsStore = settingsStore;
        _workspaces = workspaces;
        MonitorKey = BuildMonitorKey(monitor);

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Auto);

        _wsLabel = new TextBlock
        {
            Text = $"{workspaces.ActiveWorkspace}",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _wsLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _wsLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_wsLabel, FontNumeralAlignment.Tabular);

        var wsPill = new Border
        {
            MinWidth = 22,
            Height = 20,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = _wsLabel
        };
        wsPill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");

        _clockLabel = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        _clockLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _clockLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        Typography.SetNumeralAlignment(_clockLabel, FontNumeralAlignment.Tabular);

        _leftIsland = CreateIsland(wsPill, HorizontalAlignment.Left, out _leftShadow, out _leftGlass, out _leftGrain, out _leftSheen, out _leftRim);
        _rightIsland = CreateIsland(_clockLabel, HorizontalAlignment.Right, out _rightShadow, out _rightGlass, out _rightGrain, out _rightSheen, out _rightRim);

        _layoutGrid = new Grid { VerticalAlignment = VerticalAlignment.Top };
        _layoutGrid.Children.Add(_leftIsland);
        _layoutGrid.Children.Add(_rightIsland);

        _railBackground = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true
        };
        _railBackground.SetResourceReference(Border.BackgroundProperty, "GlassTopBarFill");

        _railSheen = new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false
        };
        _railSheen.SetResourceReference(Border.BackgroundProperty, "TopBarSheenBrush");

        _bottomSpecularLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false
        };
        _bottomSpecularLine.SetResourceReference(Border.BackgroundProperty, "SpecularBottomLineBrush");

        _rootGrid = new Grid { Background = null };
        _rootGrid.Children.Add(_railBackground);
        _rootGrid.Children.Add(_railSheen);
        _rootGrid.Children.Add(_layoutGrid);
        _rootGrid.Children.Add(_bottomSpecularLine);
        Content = _rootGrid;

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.ApplyToolWindowStyle(hwnd, noActivate: true);
            ApplySettings(forceBlurUpdate: true);
        };

        _workspaces.WorkspaceChanged += OnWorkspaceChanged;
        AdaptiveThemeManager.ThemeApplied += OnThemeApplied;
        _timeChangedHandler = (_, _) =>
        {
            if (!_isClosed)
                Dispatcher.BeginInvoke(UpdateClock);
        };
        SystemEvents.TimeChanged += _timeChangedHandler;

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) => UpdateClock();
        UpdateClock();
    }

    private void OnThemeApplied(object? sender, EventArgs e)
    {
        if (_isClosed) return;
        if (Interlocked.Exchange(ref _applyScheduled, 1) != 0)
            return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _applyScheduled, 0);
            ApplySettings(forceBlurUpdate: false);
        });
    }

    public void ApplySettings(bool forceBlurUpdate = false)
    {
        if (_isClosed) return;

        var bar = _settingsStore.Current.TopBar;
        bool isIslands = bar.Style == TopBarVisualStyle.FloatingIslands;
        bool isBare = bar.Style == TopBarVisualStyle.BareTransparent;
        bool isLight = AdaptiveThemeManager.IsCurrentlyLight;

        string sig = $"{bar.Style}|{bar.HeightPx}|{bar.TopMarginPx}|{bar.HorizontalPaddingPx}|{bar.IslandCornerRadiusPx}|{bar.ClockFormat}|{isLight}";
        if (!forceBlurUpdate && string.Equals(sig, _lastAppliedSignature, StringComparison.Ordinal))
            return;
        _lastAppliedSignature = sig;

        double topMargin = isIslands ? Math.Clamp(bar.TopMarginPx, 2, 12) : 0;
        double edgePad = Math.Clamp(bar.HorizontalPaddingPx, 2, 24);
        double barH = Math.Clamp(bar.HeightPx, 26, 48);
        double islandCr = Math.Clamp(bar.IslandCornerRadiusPx, 6, 18);

        double scale = Math.Max(0.5, _monitor.DpiScale);
        Left = _monitor.BoundsPx.Left / scale;
        Top = _monitor.BoundsPx.Top / scale;
        Width = _monitor.BoundsPx.Width / scale;
        Height = isIslands ? barH + topMargin + IslandShadowAllowance : barH;

        _layoutGrid.Height = barH;
        _layoutGrid.Margin = new Thickness(edgePad, topMargin, edgePad, 0);

        var grainBrush = GlassNoiseBrush.GetForTheme(isLight);
        _leftGrain.Background = grainBrush;
        _rightGrain.Background = grainBrush;

        if (isIslands)
        {
            _railBackground.Visibility = Visibility.Collapsed;
            _railSheen.Visibility = Visibility.Collapsed;
            _bottomSpecularLine.Visibility = Visibility.Collapsed;

            ApplyIslandChrome(_leftIsland, _leftShadow, _leftGlass, _leftGrain, _leftSheen, _leftRim, (FrameworkElement)_leftIsland.Children[^1], enabled: true, islandCr, barH - 2, isLight);
            ApplyIslandChrome(_rightIsland, _rightShadow, _rightGlass, _rightGrain, _rightSheen, _rightRim, _clockLabel, enabled: true, islandCr, barH - 2, isLight);
        }
        else if (isBare)
        {
            _railBackground.Visibility = Visibility.Collapsed;
            _railSheen.Visibility = Visibility.Collapsed;
            _bottomSpecularLine.Visibility = Visibility.Collapsed;

            ApplyIslandChrome(_leftIsland, _leftShadow, _leftGlass, _leftGrain, _leftSheen, _leftRim, (FrameworkElement)_leftIsland.Children[^1], enabled: false, 0, barH, isLight);
            ApplyIslandChrome(_rightIsland, _rightShadow, _rightGlass, _rightGrain, _rightSheen, _rightRim, _clockLabel, enabled: false, 0, barH, isLight);
        }
        else
        {
            _railBackground.Visibility = Visibility.Visible;
            _railBackground.Height = barH;
            _railSheen.Visibility = Visibility.Collapsed;
            _bottomSpecularLine.Visibility = Visibility.Visible;

            ApplyIslandChrome(_leftIsland, _leftShadow, _leftGlass, _leftGrain, _leftSheen, _leftRim, (FrameworkElement)_leftIsland.Children[^1], enabled: false, 0, barH, isLight);
            ApplyIslandChrome(_rightIsland, _rightShadow, _rightGlass, _rightGrain, _rightSheen, _rightRim, _clockLabel, enabled: false, 0, barH, isLight);
        }

        UpdateClock();

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        string blurKey = $"{bar.Style}|{isLight}";
        if (forceBlurUpdate || !string.Equals(blurKey, _lastBlurKey, StringComparison.Ordinal))
        {
            _lastBlurKey = blurKey;
            if (bar.Style == TopBarVisualStyle.FrostedRail)
            {
                byte tint = isLight ? (byte)242 : (byte)16;
                byte alpha = isLight ? (byte)168 : (byte)152;
                Win32Interop.EnableAcrylicBlur(hwnd, alpha, tint, tint, (byte)Math.Min(255, tint + 5));
            }
            else
            {
                Win32Interop.DisableBlur(hwnd);
            }
        }
    }

    private static Grid CreateIsland(
        UIElement content,
        HorizontalAlignment alignment,
        out Border shadowLayer,
        out Border glassLayer,
        out Border grainLayer,
        out Border sheenLayer,
        out Border rimLayer)
    {
        shadowLayer = new Border
        {
            IsHitTestVisible = false,
            CacheMode = new BitmapCache(),
            Effect = IslandShadowDark
        };
        shadowLayer.SetResourceReference(Border.BackgroundProperty, "GlassCapsuleFill");

        glassLayer = new Border { IsHitTestVisible = false, Visibility = Visibility.Collapsed };

        grainLayer = new Border
        {
            IsHitTestVisible = false,
            Opacity = 0.55,
            Background = GlassNoiseBrush.GetForTheme(AdaptiveThemeManager.IsCurrentlyLight)
        };

        sheenLayer = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 0, 12, 0),
            IsHitTestVisible = false
        };
        sheenLayer.SetResourceReference(Border.BackgroundProperty, "SpecularTopCatchBrush");

        rimLayer = new Border
        {
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        rimLayer.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        var island = new Grid
        {
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center
        };
        island.Children.Add(shadowLayer);
        island.Children.Add(glassLayer);
        island.Children.Add(grainLayer);
        island.Children.Add(sheenLayer);
        island.Children.Add(rimLayer);
        island.Children.Add(content);
        return island;
    }

    private static void ApplyIslandChrome(
        Grid island,
        Border shadowLayer,
        Border glassLayer,
        Border grainLayer,
        Border sheenLayer,
        Border rimLayer,
        FrameworkElement content,
        bool enabled,
        double cornerRadius,
        double height,
        bool isLight)
    {
        island.Height = height;
        if (enabled)
        {
            var cr = new CornerRadius(cornerRadius);
            shadowLayer.CornerRadius = cr;
            shadowLayer.Visibility = Visibility.Visible;
            shadowLayer.Effect = isLight ? IslandShadowLight : IslandShadowDark;

            glassLayer.Visibility = Visibility.Collapsed;
            grainLayer.CornerRadius = cr;
            grainLayer.Visibility = Visibility.Visible;
            sheenLayer.Visibility = Visibility.Visible;
            rimLayer.CornerRadius = cr;
            rimLayer.Visibility = Visibility.Visible;
            content.Margin = new Thickness(8, 0, 8, 0);
        }
        else
        {
            shadowLayer.Visibility = Visibility.Collapsed;
            glassLayer.Visibility = Visibility.Collapsed;
            grainLayer.Visibility = Visibility.Collapsed;
            sheenLayer.Visibility = Visibility.Collapsed;
            rimLayer.Visibility = Visibility.Collapsed;
            content.Margin = new Thickness(0);
        }
    }

    private void OnWorkspaceChanged(object? sender, WorkspaceSnapshot snap) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed)
                _wsLabel.Text = $"{snap.ActiveWorkspace}";
        });

    private void UpdateClock()
    {
        if (_isClosed) return;
        var now = DateTime.Now;
        string fmt = string.IsNullOrWhiteSpace(_settingsStore.Current.TopBar.ClockFormat)
            ? "ddd, HH:mm"
            : _settingsStore.Current.TopBar.ClockFormat;

        string formatted;
        try { formatted = now.ToString(fmt); }
        catch { formatted = now.ToString("ddd, HH:mm"); }

        if (!string.Equals(formatted, _lastClockText, StringComparison.Ordinal))
        {
            _lastClockText = formatted;
            _clockLabel.Text = formatted;
        }

        _clockTimer.Stop();
        _clockTimer.Interval = ClockScheduleHelper.ComputeNextTickDelay(now, fmt);
        _clockTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        _clockTimer.Stop();
        SystemEvents.TimeChanged -= _timeChangedHandler;
        _workspaces.WorkspaceChanged -= OnWorkspaceChanged;
        AdaptiveThemeManager.ThemeApplied -= OnThemeApplied;
        base.OnClosed(e);
    }
}
