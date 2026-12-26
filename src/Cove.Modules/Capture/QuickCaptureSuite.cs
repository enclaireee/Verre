using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Spotlight;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.Capture;

/// <summary>
/// Orchestrates Cove's Quick Screen Capture Suite on the cursor's active monitor:
/// - Alt+Shift+O: Zero-dependency WinRT Screen OCR Text Grabber
/// - Alt+Shift+C: 120Hz Magnified Loupe Color Picker (HEX / RGB / HSL)
/// - Alt+Shift+S: Region Screenshot with Copy / Save / OCR / Pin-to-Screen
/// </summary>
public sealed class CaptureSuiteCoordinator : IDisposable
{
    private readonly IScreenCaptureService _capture;
    private readonly IWindowEffectsService _effects;
    private readonly IClipboardHistoryService _clipboard;
    private readonly ISettingsStore _settingsStore;
    private readonly IOsdBus _osd;
    private readonly IScreenshotLandingBus? _screenshotBus;
    private readonly List<PinnedClipWindow> _pinnedWindows = new();
    private Window? _activeOverlay;

    public CaptureSuiteCoordinator(
        IScreenCaptureService capture,
        IWindowEffectsService effects,
        IClipboardHistoryService clipboard,
        ISettingsStore settingsStore,
        IOsdBus osd,
        IScreenshotLandingBus? screenshotBus = null)
    {
        _capture = capture;
        _effects = effects;
        _clipboard = clipboard;
        _settingsStore = settingsStore;
        _osd = osd;
        _screenshotBus = screenshotBus;
    }

    public void StartOcrCapture() => LaunchOverlay(ocrOnly: true, colorPicker: false);
    public void StartRegionCapture() => LaunchOverlay(ocrOnly: false, colorPicker: false);
    public void StartColorPicker() => LaunchOverlay(ocrOnly: false, colorPicker: true);

    private void LaunchOverlay(bool ocrOnly, bool colorPicker)
    {
        Application.Current.Dispatcher.BeginInvoke(() =>
        {
            if (!_settingsStore.Current.Capture.Enabled) return;
            if (_activeOverlay is { IsVisible: true })
            {
                _activeOverlay.Close();
                _activeOverlay = null;
                return;
            }

            var mon = _effects.GetMonitorForCursor();
            CapturedFrame? frame = _capture.CaptureMonitorFrame(mon);
            if (frame is null) return;

            if (colorPicker)
            {
                var picker = new LoupeColorPickerWindow(mon, frame, _settingsStore.Current.Capture.DefaultColorFormat, hex =>
                {
                    _clipboard.CopyText(hex);
                    _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE790", $"Copied {hex}", DurationMs: 1300));
                });
                picker.Closed += (_, _) => _activeOverlay = null;
                _activeOverlay = picker;
                picker.Show();
                picker.Activate();
                return;
            }

            var regionWin = new RegionCaptureOverlayWindow(
                mon, frame, ocrOnly, _capture, _clipboard, _settingsStore, _osd,
                pinnedPng => SpawnPinnedClip(pinnedPng),
                _screenshotBus);
            regionWin.Closed += (_, _) => _activeOverlay = null;
            _activeOverlay = regionWin;
            regionWin.Show();
            regionWin.Activate();
        });
    }

    private void SpawnPinnedClip(byte[] pngBytes)
    {
        var clip = new PinnedClipWindow(pngBytes);
        clip.Closed += (_, _) => _pinnedWindows.Remove(clip);
        _pinnedWindows.Add(clip);
        clip.Show();
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var disp = Application.Current?.Dispatcher;
        if (disp is not null && !disp.HasShutdownStarted && !disp.HasShutdownFinished)
        {
            try
            {
                disp.Invoke(() =>
                {
                    _activeOverlay?.Close();
                    foreach (var p in _pinnedWindows.ToList())
                        p.Close();
                    _pinnedWindows.Clear();
                });
            }
            catch { }
        }
    }
}

internal sealed class RegionCaptureOverlayWindow : Window
{
    private static readonly SolidColorBrush ScrimBrush = FreezeBrush(Color.FromArgb(116, 6, 8, 14));
    private static readonly SolidColorBrush SelectionOuterBrush = FreezeBrush(Color.FromArgb(180, 0, 0, 0));
    private static readonly SolidColorBrush DimLabelBgBrush = FreezeBrush(Color.FromArgb(228, 14, 16, 22));
    private static readonly SolidColorBrush ModeBannerBgBrush = FreezeBrush(Color.FromArgb(232, 14, 16, 22));
    private static readonly SolidColorBrush ModeBannerFgBrush = FreezeBrush(Color.FromRgb(245, 247, 250));
    private static readonly SolidColorBrush ActionBarBgBrush = FreezeBrush(Color.FromArgb(238, 16, 19, 27));
    private static readonly DropShadowEffect BannerShadowEffect = FreezeShadow(3, 12, 0.36);
    private static readonly DropShadowEffect ActionBarShadowEffect = FreezeShadow(4, 16, 0.42);

    private readonly DisplayMonitorInfo _monitor;
    private readonly bool _ocrOnly;
    private readonly IScreenCaptureService _capture;
    private readonly IClipboardHistoryService _clipboard;
    private readonly ISettingsStore _settingsStore;
    private readonly IOsdBus _osd;
    private readonly Action<byte[]> _pinClip;
    private readonly IScreenshotLandingBus? _screenshotBus;

    private CapturedFrame? _monitorFrame;
    private Image? _bgImage;
    private readonly Canvas _canvas;
    private readonly Rectangle _dimTop;
    private readonly Rectangle _dimBottom;
    private readonly Rectangle _dimLeft;
    private readonly Rectangle _dimRight;
    private readonly Border _selectionBox;
    private readonly Border _dimLabel;
    private readonly TextBlock _dimText;
    private readonly Grid _actionBarHost;

    private Point _dragStart;
    private bool _isDragging;
    private Rect _selectionDip;

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect FreezeShadow(double depth, double blur, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = depth,
            BlurRadius = blur,
            Opacity = opacity
        };
        effect.Freeze();
        return effect;
    }

    public RegionCaptureOverlayWindow(
        DisplayMonitorInfo monitor,
        CapturedFrame monitorFrame,
        bool ocrOnly,
        IScreenCaptureService capture,
        IClipboardHistoryService clipboard,
        ISettingsStore settingsStore,
        IOsdBus osd,
        Action<byte[]> pinClip,
        IScreenshotLandingBus? screenshotBus = null)
    {
        _monitor = monitor;
        _monitorFrame = monitorFrame;
        _ocrOnly = ocrOnly;
        _capture = capture;
        _clipboard = clipboard;
        _settingsStore = settingsStore;
        _osd = osd;
        _pinClip = pinClip;
        _screenshotBus = screenshotBus;

        double scale = Math.Max(0.5, monitor.DpiScale);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Left = monitor.BoundsPx.Left / scale;
        Top = monitor.BoundsPx.Top / scale;
        Width = monitor.BoundsPx.Width / scale;
        Height = monitor.BoundsPx.Height / scale;

        var root = new Grid();

        var frozenBmp = BitmapSource.Create(
            monitorFrame.Width,
            monitorFrame.Height,
            96.0 * scale,
            96.0 * scale,
            PixelFormats.Bgr32,
            null,
            monitorFrame.BgraPixels,
            monitorFrame.Stride);
        frozenBmp.Freeze();
        _bgImage = new Image { Source = frozenBmp, Stretch = Stretch.Fill };
        root.Children.Add(_bgImage);

        // 4-panel cutout dimming scrim (selected capture area stays 100% crisp un-dimmed pixels!)
        _dimTop = new Rectangle { Fill = ScrimBrush, Width = Width, Height = Height, IsHitTestVisible = false };
        _dimBottom = new Rectangle { Fill = ScrimBrush, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _dimLeft = new Rectangle { Fill = ScrimBrush, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _dimRight = new Rectangle { Fill = ScrimBrush, Visibility = Visibility.Collapsed, IsHitTestVisible = false };

        _canvas = new Canvas();
        Canvas.SetLeft(_dimTop, 0);
        Canvas.SetTop(_dimTop, 0);
        _canvas.Children.Add(_dimTop);
        _canvas.Children.Add(_dimBottom);
        _canvas.Children.Add(_dimLeft);
        _canvas.Children.Add(_dimRight);

        // Dual-contrast selection frame (1px dark outer + 1px bright accent inner) legible on any wallpaper
        var innerFrame = new Border { BorderThickness = new Thickness(1) };
        innerFrame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");

        _selectionBox = new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = SelectionOuterBrush,
            Background = Brushes.Transparent,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = innerFrame
        };

        _dimText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        _dimText.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        Typography.SetNumeralAlignment(_dimText, FontNumeralAlignment.Tabular);
        _dimLabel = new Border
        {
            Padding = new Thickness(8, 3, 8, 3),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = DimLabelBgBrush,
            Child = _dimText,
            Visibility = Visibility.Collapsed
        };
        _dimLabel.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // Top-center mode hint pill with cached sibling shadow
        var modeBannerShadow = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ModeBannerBgBrush,
            Effect = BannerShadowEffect,
            CacheMode = new BitmapCache(),
            IsHitTestVisible = false
        };
        var modeBannerContent = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(8),
            Background = ModeBannerBgBrush,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = ocrOnly ? "Screen OCR · Drag over text to extract & copy · Esc to cancel"
                               : "Region Capture · Drag area to Copy, Save, OCR, or Pin · Esc to cancel",
                FontSize = 12,
                Foreground = ModeBannerFgBrush
            }
        };
        modeBannerContent.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        var modeBanner = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 44, 0, 0),
            IsHitTestVisible = false
        };
        modeBanner.Children.Add(modeBannerShadow);
        modeBanner.Children.Add(modeBannerContent);

        // Post-selection action bar (unified CoveIcons + keyboard shortcuts) with cached sibling shadow
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal };
        actionRow.Children.Add(MakeBarBtn(CoveIcons.Copy, "Copy", "Enter", () => FinishRegion(CopyAction)));
        actionRow.Children.Add(MakeBarBtn(CoveIcons.Save, "Save", "S", () => FinishRegion(SaveAction)));
        actionRow.Children.Add(MakeBarBtn(CoveIcons.ScanText, "OCR", "O", () => FinishRegion(OcrAction)));
        actionRow.Children.Add(MakeBarBtn(CoveIcons.Pin, "Pin", "P", () => FinishRegion(PinAction, invokeOnUiThread: true)));
        actionRow.Children.Add(MakeBarBtn(CoveIcons.Close, "Cancel", "Esc", Close));

        var actionBarShadow = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ActionBarBgBrush,
            Effect = ActionBarShadowEffect,
            CacheMode = new BitmapCache(),
            IsHitTestVisible = false
        };
        var actionBarCard = new Border
        {
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = ActionBarBgBrush,
            Child = actionRow
        };
        actionBarCard.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        _actionBarHost = new Grid { Visibility = Visibility.Collapsed };
        _actionBarHost.Children.Add(actionBarShadow);
        _actionBarHost.Children.Add(actionBarCard);

        _canvas.Children.Add(_selectionBox);
        _canvas.Children.Add(_dimLabel);
        _canvas.Children.Add(_actionBarHost);

        root.Children.Add(_canvas);
        root.Children.Add(modeBanner);
        Content = root;

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); return; }
            if (_actionBarHost.Visibility != Visibility.Visible) return;
            if (e.Key == Key.Enter) FinishRegion(CopyAction);
            else if (e.Key == Key.S) FinishRegion(SaveAction);
            else if (e.Key == Key.O) FinishRegion(OcrAction);
            else if (e.Key == Key.P) FinishRegion(PinAction, invokeOnUiThread: true);
        };
        MouseRightButtonUp += (_, _) => Close();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_actionBarHost.IsMouseOver) return;
        _actionBarHost.Visibility = Visibility.Collapsed;
        _dragStart = e.GetPosition(_canvas);
        _isDragging = true;
        CaptureMouse();

        _selectionBox.Visibility = Visibility.Visible;
        _dimLabel.Visibility = Visibility.Visible;
        UpdateSelectionRect(_dragStart);
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDragging) return;
        UpdateSelectionRect(e.GetPosition(_canvas));
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ReleaseMouseCapture();
        UpdateSelectionRect(e.GetPosition(_canvas));

        if (_selectionDip.Width < 8 || _selectionDip.Height < 8)
        {
            Close();
            return;
        }

        if (_ocrOnly)
        {
            FinishRegion(OcrAction);
            return;
        }

        // Position action bar below selection box
        Canvas.SetLeft(_actionBarHost, Math.Clamp(_selectionDip.Left, 12, Math.Max(12, ActualWidth - 320)));
        Canvas.SetTop(_actionBarHost, Math.Min(ActualHeight - 54, _selectionDip.Bottom + 8));
        _actionBarHost.Visibility = Visibility.Visible;
    }

    private void UpdateSelectionRect(Point current)
    {
        double x = Math.Min(_dragStart.X, current.X);
        double y = Math.Min(_dragStart.Y, current.Y);
        double w = Math.Abs(current.X - _dragStart.X);
        double h = Math.Abs(current.Y - _dragStart.Y);
        _selectionDip = new Rect(x, y, w, h);

        Canvas.SetLeft(_selectionBox, x);
        Canvas.SetTop(_selectionBox, y);
        _selectionBox.Width = w;
        _selectionBox.Height = h;

        // Update 4-quadrant cutout mask so interior pixels stay 100% clear and bright
        double totalW = ActualWidth > 0 ? ActualWidth : Width;
        double totalH = ActualHeight > 0 ? ActualHeight : Height;
        Canvas.SetLeft(_dimTop, 0);
        Canvas.SetTop(_dimTop, 0);
        _dimTop.Width = totalW;
        _dimTop.Height = Math.Max(0, y);

        Canvas.SetLeft(_dimBottom, 0);
        Canvas.SetTop(_dimBottom, y + h);
        _dimBottom.Width = totalW;
        _dimBottom.Height = Math.Max(0, totalH - (y + h));
        _dimBottom.Visibility = Visibility.Visible;

        Canvas.SetLeft(_dimLeft, 0);
        Canvas.SetTop(_dimLeft, y);
        _dimLeft.Width = Math.Max(0, x);
        _dimLeft.Height = Math.Max(0, h);
        _dimLeft.Visibility = Visibility.Visible;

        Canvas.SetLeft(_dimRight, x + w);
        Canvas.SetTop(_dimRight, y);
        _dimRight.Width = Math.Max(0, totalW - (x + w));
        _dimRight.Height = Math.Max(0, h);
        _dimRight.Visibility = Visibility.Visible;

        double scale = Math.Max(0.5, _monitor.DpiScale);
        _dimText.Text = $"{Math.Round(w * scale)} × {Math.Round(h * scale)}";
        Canvas.SetLeft(_dimLabel, x);
        Canvas.SetTop(_dimLabel, Math.Max(8, y - 28));
    }

    private void FinishRegion(Action<byte[]> handler, bool invokeOnUiThread = false)
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        var cropPx = new ScreenRect(
            (int)Math.Round(_selectionDip.Left * scale),
            (int)Math.Round(_selectionDip.Top * scale),
            (int)Math.Round(_selectionDip.Right * scale),
            (int)Math.Round(_selectionDip.Bottom * scale));

        var frame = _monitorFrame;
        _monitorFrame = null;
        Close();

        if (frame is null) return;

        _ = Task.Run(() =>
        {
            byte[]? cropped = _capture.CropFrameToPng(frame, cropPx);
            if (cropped is null) return;

            if (invokeOnUiThread)
            {
                Application.Current?.Dispatcher.BeginInvoke(() => handler(cropped));
            }
            else
            {
                handler(cropped);
            }
        });
    }

    private void CopyAction(byte[] png)
    {
        _capture.CopyPngToClipboard(png);
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Screenshot copied to clipboard", DurationMs: 1200));
    }

    private void SaveAction(byte[] png)
    {
        string path = _capture.SavePngToDisk(png, _settingsStore.Current.Capture.SaveDirectory);
        _clipboard.CopyText(path);
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE74E", $"Saved {System.IO.Path.GetFileName(path)}", DurationMs: 1500));
        _screenshotBus?.Publish(new ScreenshotLandingItem(
            Guid.NewGuid().ToString("N"),
            path,
            (int)Math.Round(_selectionDip.Width * Math.Max(0.5, _monitor.DpiScale)),
            (int)Math.Round(_selectionDip.Height * Math.Max(0.5, _monitor.DpiScale)),
            "Cove Capture",
            DateTimeOffset.UtcNow));
    }

    private void OcrAction(byte[] png)
    {
        _ = Task.Run(async () =>
        {
            string text = await _capture.RecognizeTextAsync(png).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text))
            {
                _clipboard.CopyText(text);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8D2", $"OCR copied ({text.Length} chars)", DurationMs: 1500));
            }
            else
            {
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8D2", "No text detected in selection", DurationMs: 1400));
            }
        });
    }

    private void PinAction(byte[] png)
    {
        _pinClip(png);
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE718", "Pinned clip to screen", DurationMs: 1100));
    }

    protected override void OnClosed(EventArgs e)
    {
        _monitorFrame = null;
        if (_bgImage is not null)
        {
            _bgImage.Source = null;
            _bgImage = null;
        }
        Content = null;
        base.OnClosed(e);
    }

    private static Button MakeBarBtn(string iconPath, string label, string shortcutTip, Action click)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ico = new Border
        {
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = CoveIcons.CreateFixed(iconPath, 12.5, Brushes.White)
        };
        var txt = new TextBlock { Text = label, FontSize = 12, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center };
        txt.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        sp.Children.Add(ico);
        sp.Children.Add(txt);

        var btn = new Button
        {
            Content = sp,
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(2, 0, 2, 0),
            ToolTip = $"{label} ({shortcutTip})"
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        btn.Click += (_, _) => click();
        return btn;
    }
}

internal sealed class LoupeColorPickerWindow : Window
{
    private const int MinZoomRadius = 3;
    private const int MaxZoomRadius = 14;
    private const int MaxLoupeSize = (MaxZoomRadius * 2) + 1;

    private static readonly SolidColorBrush CrossInnerBrush = FreezeBrush(Color.FromArgb(160, 0, 0, 0));
    private static readonly SolidColorBrush ZoomBorderBrush = FreezeBrush(Color.FromArgb(156, 255, 255, 255));
    private static readonly SolidColorBrush SwatchBorderBrush = FreezeBrush(Color.FromArgb(80, 255, 255, 255));
    private static readonly SolidColorBrush HintFgBrush = FreezeBrush(Color.FromRgb(165, 178, 198));
    private static readonly SolidColorBrush LoupeBgBrush = FreezeBrush(Color.FromArgb(236, 14, 16, 24));
    private static readonly DropShadowEffect LoupeShadowEffect = FreezeShadow(4, 16, 0.42);

    private readonly DisplayMonitorInfo _monitor;
    private readonly Action<string> _onPicked;

    private CapturedFrame? _monitorFrame;
    private Image? _bgImage;
    private readonly Canvas _canvas;
    private readonly Grid _loupeHost;
    private readonly Image _zoomImage;
    private readonly SolidColorBrush _swatchBrush = new(Colors.Transparent);
    private readonly TextBlock _colorLabel;
    private readonly byte[] _loupePatchBuf = new byte[MaxLoupeSize * MaxLoupeSize * 4];

    private WriteableBitmap? _loupeBitmap;
    private int _loupeBitmapSize;
    private int _formatMode; // 0 = HEX, 1 = RGB, 2 = HSL
    private int _zoomRadius = 6; // 13x13 pixel grid
    private RgbColor _currentColor;
    private bool _hasColor;
    private Point _lastPosDip;
    private bool _hasLastPos;

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static DropShadowEffect FreezeShadow(double depth, double blur, double opacity)
    {
        var effect = new DropShadowEffect
        {
            Color = Colors.Black,
            Direction = 270,
            ShadowDepth = depth,
            BlurRadius = blur,
            Opacity = opacity
        };
        effect.Freeze();
        return effect;
    }

    public LoupeColorPickerWindow(DisplayMonitorInfo monitor, CapturedFrame monitorFrame, string defaultFormat, Action<string> onPicked)
    {
        _monitor = monitor;
        _monitorFrame = monitorFrame;
        _onPicked = onPicked;
        _formatMode = defaultFormat.Equals("RGB", StringComparison.OrdinalIgnoreCase) ? 1
            : defaultFormat.Equals("HSL", StringComparison.OrdinalIgnoreCase) ? 2 : 0;

        double scale = Math.Max(0.5, monitor.DpiScale);
        var frozenBmp = BitmapSource.Create(
            monitorFrame.Width,
            monitorFrame.Height,
            96.0 * scale,
            96.0 * scale,
            PixelFormats.Bgr32,
            null,
            monitorFrame.BgraPixels,
            monitorFrame.Stride);
        frozenBmp.Freeze();

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.Cross;
        Left = monitor.BoundsPx.Left / scale;
        Top = monitor.BoundsPx.Top / scale;
        Width = monitor.BoundsPx.Width / scale;
        Height = monitor.BoundsPx.Height / scale;

        var root = new Grid();
        _bgImage = new Image { Source = frozenBmp, Stretch = Stretch.Fill };
        root.Children.Add(_bgImage);

        _zoomImage = new Image { Width = 110, Height = 110, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(_zoomImage, BitmapScalingMode.NearestNeighbor);

        var centerCross = new Border
        {
            Width = 10,
            Height = 10,
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border { BorderBrush = CrossInnerBrush, BorderThickness = new Thickness(0.75) }
        };

        var zoomHost = new Grid { Width = 112, Height = 112 };
        zoomHost.Children.Add(_zoomImage);
        zoomHost.Children.Add(centerCross);
        // True circular EllipseGeometry clip fixes square pixel corners bleeding outside Border.CornerRadius!
        CoveUiChrome.AttachCircularClip(zoomHost);

        var zoomClip = new Border
        {
            Width = 112,
            Height = 112,
            CornerRadius = new CornerRadius(56),
            BorderThickness = new Thickness(1.5),
            BorderBrush = ZoomBorderBrush,
            Child = zoomHost
        };

        var swatchDot = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = SwatchBorderBrush,
            Background = _swatchBrush,
            Margin = new Thickness(0, 0, 6, 0)
        };
        _colorLabel = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        _colorLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        Typography.SetNumeralAlignment(_colorLabel, FontNumeralAlignment.Tabular);

        var readout = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        readout.Children.Add(swatchDot);
        readout.Children.Add(_colorLabel);

        var formatHint = new TextBlock
        {
            Text = "Click copy · Right-click format · Esc",
            FontSize = 10,
            Foreground = HintFgBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var loupeStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        loupeStack.Children.Add(zoomClip);
        loupeStack.Children.Add(readout);
        loupeStack.Children.Add(formatHint);

        // Put the frozen DropShadowEffect on a cached sibling backdrop so repainting
        // _zoomImage/_colorLabel at 120Hz never re-rasterizes the blur pass.
        var shadowBackdrop = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = LoupeBgBrush,
            Effect = LoupeShadowEffect,
            CacheMode = new BitmapCache(),
            IsHitTestVisible = false
        };

        var loupeCard = new Border
        {
            Padding = new Thickness(12, 12, 12, 10),
            CornerRadius = new CornerRadius(12),
            Background = LoupeBgBrush,
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Child = loupeStack
        };
        loupeCard.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        _loupeHost = new Grid { IsHitTestVisible = false };
        _loupeHost.Children.Add(shadowBackdrop);
        _loupeHost.Children.Add(loupeCard);

        _canvas = new Canvas();
        _canvas.Children.Add(_loupeHost);
        root.Children.Add(_canvas);
        Content = root;

        MouseMove += (_, e) => UpdateLoupe(e.GetPosition(_canvas));
        MouseLeftButtonUp += (_, _) =>
        {
            string val = FormatCurrentColor();
            Close();
            _onPicked(val);
        };
        MouseRightButtonUp += (_, _) =>
        {
            _formatMode = (_formatMode + 1) % 3;
            _colorLabel.Text = FormatCurrentColor();
        };
        MouseWheel += (_, e) =>
        {
            int nextRadius = Math.Clamp(_zoomRadius + (e.Delta > 0 ? -1 : 1), MinZoomRadius, MaxZoomRadius);
            if (nextRadius != _zoomRadius)
            {
                _zoomRadius = nextRadius;
                if (_hasLastPos)
                    UpdateLoupe(_lastPosDip);
            }
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void EnsureLoupeBitmap(int size)
    {
        if (_loupeBitmap is not null && _loupeBitmapSize == size)
            return;

        _loupeBitmap = new WriteableBitmap(size, size, 96, 96, PixelFormats.Bgr32, null);
        _loupeBitmapSize = size;
        _zoomImage.Source = _loupeBitmap;
    }

    private void UpdateLoupe(Point posDip)
    {
        var frame = _monitorFrame;
        if (frame is null || frame.Width <= 0 || frame.Height <= 0)
            return;

        _lastPosDip = posDip;
        _hasLastPos = true;

        double scale = Math.Max(0.5, _monitor.DpiScale);
        int px = Math.Clamp((int)Math.Round(posDip.X * scale), 0, frame.Width - 1);
        int py = Math.Clamp((int)Math.Round(posDip.Y * scale), 0, frame.Height - 1);

        // Read single center pixel directly from raw BGRA32 buffer (zero allocations).
        int pixelOffset = (py * frame.Stride) + (px * 4);
        if (pixelOffset + 2 < frame.BgraPixels.Length)
        {
            byte b = frame.BgraPixels[pixelOffset];
            byte g = frame.BgraPixels[pixelOffset + 1];
            byte r = frame.BgraPixels[pixelOffset + 2];
            var nextColor = new RgbColor(r, g, b);
            if (!_hasColor || nextColor != _currentColor)
            {
                _hasColor = true;
                _currentColor = nextColor;
                _swatchBrush.Color = Color.FromRgb(r, g, b);
                _colorLabel.Text = FormatCurrentColor();
            }
        }

        // Update crisp zoomed patch via reusable WriteableBitmap + pre-allocated scratch buffer.
        int size = Math.Min((_zoomRadius * 2) + 1, Math.Min(frame.Width, frame.Height));
        if (size > 0)
        {
            int rx = Math.Clamp(px - (size / 2), 0, frame.Width - size);
            int ry = Math.Clamp(py - (size / 2), 0, frame.Height - size);
            int patchStride = size * 4;

            EnsureLoupeBitmap(size);
            for (int row = 0; row < size; row++)
            {
                int srcOffset = ((ry + row) * frame.Stride) + (rx * 4);
                Buffer.BlockCopy(frame.BgraPixels, srcOffset, _loupePatchBuf, row * patchStride, patchStride);
            }

            _loupeBitmap!.WritePixels(new Int32Rect(0, 0, size, size), _loupePatchBuf, patchStride, 0);
        }

        double lx = posDip.X + 20;
        double ly = posDip.Y + 20;
        if (lx + 170 > ActualWidth) lx = posDip.X - 185;
        if (ly + 175 > ActualHeight) ly = posDip.Y - 185;
        Canvas.SetLeft(_loupeHost, Math.Max(8, lx));
        Canvas.SetTop(_loupeHost, Math.Max(8, ly));
    }

    private string FormatCurrentColor()
    {
        if (_formatMode == 0) return _currentColor.ToHex();
        if (_formatMode == 1) return $"rgb({_currentColor.R}, {_currentColor.G}, {_currentColor.B})";
        var (h, s, l) = InlineToolEvaluator.RgbToHsl(_currentColor.R, _currentColor.G, _currentColor.B);
        return $"hsl({Math.Round(h)}, {Math.Round(s * 100)}%, {Math.Round(l * 100)}%)";
    }

    protected override void OnClosed(EventArgs e)
    {
        _monitorFrame = null;
        if (_bgImage is not null)
        {
            _bgImage.Source = null;
            _bgImage = null;
        }
        _zoomImage.Source = null;
        _loupeBitmap = null;
        Content = null;
        base.OnClosed(e);
    }
}

/// <summary>
/// Floating Always-on-Top Cove-rimmed reference screenshot window.
/// Drag to move, scroll to zoom, Ctrl+Scroll for opacity, double-click or Esc to dismiss.
/// </summary>
public sealed class PinnedClipWindow : Window
{
    private static readonly SolidColorBrush CloseButtonBgBrush = CreateFrozenBrush(215, 16, 18, 24);

    private Image? _img;
    private double _baseWidth;
    private double _baseHeight;
    private double _zoom = 1.0;

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    public PinnedClipWindow(byte[] pngBytes)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        var bmp = BitmapHelper.FromBytes(pngBytes);
        _baseWidth = Math.Clamp(bmp?.PixelWidth ?? 360, 140, 760);
        _baseHeight = Math.Clamp(bmp?.PixelHeight ?? 240, 100, 560);

        _img = new Image
        {
            Source = bmp,
            Width = _baseWidth,
            Height = _baseHeight,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.HighQuality);

        var imgFrame = new Border { CornerRadius = new CornerRadius(8), Child = _img };
        CoveUiChrome.AttachRoundedClip(imgFrame, 8);

        var closeBtn = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = CloseButtonBgBrush,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Cursor = Cursors.Hand,
            Opacity = 0,
            ToolTip = "Close clip (Esc or double-click)",
            Child = CoveIcons.CreateFixed(CoveIcons.Close, 10, Brushes.White)
        };
        closeBtn.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        closeBtn.MouseLeftButtonUp += (_, e) => { e.Handled = true; Close(); };

        var clipGrid = new Grid();
        clipGrid.Children.Add(imgFrame);
        clipGrid.Children.Add(closeBtn);

        var surface = new GlassSurface
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(4),
            Margin = new Thickness(12),
            Content = clipGrid,
            ToolTip = "Drag to move · Scroll to zoom · Ctrl+Scroll opacity · Double-click or Esc to close"
        };
        surface.MouseEnter += (_, _) => closeBtn.Opacity = 1.0;
        surface.MouseLeave += (_, _) => closeBtn.Opacity = 0.0;

        Content = surface;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) Close();
            else DragMove();
        };
        MouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                Opacity = Math.Clamp(Opacity + (e.Delta > 0 ? 0.08 : -0.08), 0.30, 1.0);
            }
            else if (_img is not null)
            {
                _zoom = Math.Clamp(_zoom + (e.Delta > 0 ? 0.1 : -0.1), 0.4, 2.6);
                _img.Width = _baseWidth * _zoom;
                _img.Height = _baseHeight * _zoom;
            }
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_img is not null)
        {
            _img.Source = null;
            _img = null;
        }
        Content = null;
        base.OnClosed(e);
    }
}
