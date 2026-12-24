using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Spotlight;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.Capture;

/// <summary>
/// Orchestrates Verre's Quick Screen Capture Suite on the cursor's active monitor:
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
    private readonly List<PinnedClipWindow> _pinnedWindows = new();
    private Window? _activeOverlay;

    public CaptureSuiteCoordinator(
        IScreenCaptureService capture,
        IWindowEffectsService effects,
        IClipboardHistoryService clipboard,
        ISettingsStore settingsStore,
        IOsdBus osd)
    {
        _capture = capture;
        _effects = effects;
        _clipboard = clipboard;
        _settingsStore = settingsStore;
        _osd = osd;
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
            byte[]? png = _capture.CaptureMonitorPng(mon);
            if (png is null) return;

            if (colorPicker)
            {
                var picker = new LoupeColorPickerWindow(mon, png, _settingsStore.Current.Capture.DefaultColorFormat, hex =>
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
                mon, png, ocrOnly, _capture, _clipboard, _settingsStore, _osd,
                pinnedPng => SpawnPinnedClip(pinnedPng));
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
    private readonly DisplayMonitorInfo _monitor;
    private readonly byte[] _monitorPng;
    private readonly bool _ocrOnly;
    private readonly IScreenCaptureService _capture;
    private readonly IClipboardHistoryService _clipboard;
    private readonly ISettingsStore _settingsStore;
    private readonly IOsdBus _osd;
    private readonly Action<byte[]> _pinClip;

    private readonly Canvas _canvas;
    private readonly Rectangle _dimTop;
    private readonly Rectangle _dimBottom;
    private readonly Rectangle _dimLeft;
    private readonly Rectangle _dimRight;
    private readonly Border _selectionBox;
    private readonly Border _dimLabel;
    private readonly TextBlock _dimText;
    private readonly Border _actionBar;

    private Point _dragStart;
    private bool _isDragging;
    private Rect _selectionDip;

    public RegionCaptureOverlayWindow(
        DisplayMonitorInfo monitor,
        byte[] monitorPng,
        bool ocrOnly,
        IScreenCaptureService capture,
        IClipboardHistoryService clipboard,
        ISettingsStore settingsStore,
        IOsdBus osd,
        Action<byte[]> pinClip)
    {
        _monitor = monitor;
        _monitorPng = monitorPng;
        _ocrOnly = ocrOnly;
        _capture = capture;
        _clipboard = clipboard;
        _settingsStore = settingsStore;
        _osd = osd;
        _pinClip = pinClip;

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

        var frozenBmp = BitmapHelper.FromBytes(monitorPng);
        if (frozenBmp is not null)
            root.Children.Add(new Image { Source = frozenBmp, Stretch = Stretch.Fill });

        // 4-panel cutout dimming scrim (selected capture area stays 100% crisp un-dimmed pixels!)
        var scrimBrush = new SolidColorBrush(Color.FromArgb(116, 6, 8, 14));
        scrimBrush.Freeze();
        _dimTop = new Rectangle { Fill = scrimBrush, Width = Width, Height = Height, IsHitTestVisible = false };
        _dimBottom = new Rectangle { Fill = scrimBrush, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _dimLeft = new Rectangle { Fill = scrimBrush, Visibility = Visibility.Collapsed, IsHitTestVisible = false };
        _dimRight = new Rectangle { Fill = scrimBrush, Visibility = Visibility.Collapsed, IsHitTestVisible = false };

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
            BorderBrush = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)),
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
            Background = new SolidColorBrush(Color.FromArgb(228, 14, 16, 22)),
            Child = _dimText,
            Visibility = Visibility.Collapsed
        };
        _dimLabel.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // Top-center mode hint pill
        var modeBanner = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(232, 14, 16, 22)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 44, 0, 0),
            Effect = new DropShadowEffect { Color = Colors.Black, Direction = 270, ShadowDepth = 3, BlurRadius = 12, Opacity = 0.36 },
            Child = new TextBlock
            {
                Text = ocrOnly ? "Screen OCR · Drag over text to extract & copy · Esc to cancel"
                               : "Region Capture · Drag area to Copy, Save, OCR, or Pin · Esc to cancel",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(245, 247, 250))
            }
        };
        modeBanner.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        // Post-selection action bar (unified VerreIcons + keyboard shortcuts)
        var actionRow = new StackPanel { Orientation = Orientation.Horizontal };
        actionRow.Children.Add(MakeBarBtn(VerreIcons.Copy, "Copy", "Enter", () => FinishRegion(CopyAction)));
        actionRow.Children.Add(MakeBarBtn(VerreIcons.Save, "Save", "S", () => FinishRegion(SaveAction)));
        actionRow.Children.Add(MakeBarBtn(VerreIcons.ScanText, "OCR", "O", () => FinishRegion(OcrAction)));
        actionRow.Children.Add(MakeBarBtn(VerreIcons.Pin, "Pin", "P", () => FinishRegion(PinAction)));
        actionRow.Children.Add(MakeBarBtn(VerreIcons.Close, "Cancel", "Esc", Close));

        _actionBar = new Border
        {
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromArgb(238, 16, 19, 27)),
            Effect = new DropShadowEffect { Color = Colors.Black, Direction = 270, ShadowDepth = 4, BlurRadius = 16, Opacity = 0.42 },
            Visibility = Visibility.Collapsed,
            Child = actionRow
        };
        _actionBar.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        _canvas.Children.Add(_selectionBox);
        _canvas.Children.Add(_dimLabel);
        _canvas.Children.Add(_actionBar);

        root.Children.Add(_canvas);
        root.Children.Add(modeBanner);
        Content = root;

        MouseLeftButtonDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseLeftButtonUp += OnMouseUp;
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { Close(); return; }
            if (_actionBar.Visibility != Visibility.Visible) return;
            if (e.Key == Key.Enter) FinishRegion(CopyAction);
            else if (e.Key == Key.S) FinishRegion(SaveAction);
            else if (e.Key == Key.O) FinishRegion(OcrAction);
            else if (e.Key == Key.P) FinishRegion(PinAction);
        };
        MouseRightButtonUp += (_, _) => Close();
    }

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_actionBar.IsMouseOver) return;
        _actionBar.Visibility = Visibility.Collapsed;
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
        Canvas.SetLeft(_actionBar, Math.Clamp(_selectionDip.Left, 12, Math.Max(12, ActualWidth - 320)));
        Canvas.SetTop(_actionBar, Math.Min(ActualHeight - 54, _selectionDip.Bottom + 8));
        _actionBar.Visibility = Visibility.Visible;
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

    private void FinishRegion(Action<byte[]> handler)
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        var cropPx = new ScreenRect(
            (int)Math.Round(_selectionDip.Left * scale),
            (int)Math.Round(_selectionDip.Top * scale),
            (int)Math.Round(_selectionDip.Right * scale),
            (int)Math.Round(_selectionDip.Bottom * scale));

        Close();

        byte[]? cropped = _capture.CropPng(_monitorPng, cropPx);
        if (cropped is not null)
            handler(cropped);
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

    private static Button MakeBarBtn(string iconPath, string label, string shortcutTip, Action click)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ico = new Border
        {
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.CreateFixed(iconPath, 12.5, Brushes.White)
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
    private readonly DisplayMonitorInfo _monitor;
    private readonly BitmapSource _frozenSource;
    private readonly Action<string> _onPicked;

    private readonly Canvas _canvas;
    private readonly Border _loupeCard;
    private readonly Image _zoomImage;
    private readonly Border _swatchDot;
    private readonly TextBlock _colorLabel;
    private readonly TextBlock _formatHint;

    private int _formatMode; // 0 = HEX, 1 = RGB, 2 = HSL
    private int _zoomRadius = 6; // 13x13 pixel grid
    private RgbColor _currentColor;

    public LoupeColorPickerWindow(DisplayMonitorInfo monitor, byte[] monitorPng, string defaultFormat, Action<string> onPicked)
    {
        _monitor = monitor;
        _onPicked = onPicked;
        _formatMode = defaultFormat.Equals("RGB", StringComparison.OrdinalIgnoreCase) ? 1
            : defaultFormat.Equals("HSL", StringComparison.OrdinalIgnoreCase) ? 2 : 0;

        using var ms = new MemoryStream(monitorPng);
        var bi = new BitmapImage();
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        _frozenSource = bi;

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
        root.Children.Add(new Image { Source = _frozenSource, Stretch = Stretch.Fill });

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
            Child = new Border { BorderBrush = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), BorderThickness = new Thickness(0.75) }
        };

        var zoomHost = new Grid { Width = 112, Height = 112 };
        zoomHost.Children.Add(_zoomImage);
        zoomHost.Children.Add(centerCross);
        // True circular EllipseGeometry clip fixes square pixel corners bleeding outside Border.CornerRadius!
        VerreUiChrome.AttachCircularClip(zoomHost);

        var zoomClip = new Border
        {
            Width = 112,
            Height = 112,
            CornerRadius = new CornerRadius(56),
            BorderThickness = new Thickness(1.5),
            BorderBrush = new SolidColorBrush(Color.FromArgb(156, 255, 255, 255)),
            Child = zoomHost
        };

        _swatchDot = new Border
        {
            Width = 14,
            Height = 14,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 255, 255, 255)),
            Margin = new Thickness(0, 0, 6, 0)
        };
        _colorLabel = new TextBlock { FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
        _colorLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontMono");
        Typography.SetNumeralAlignment(_colorLabel, FontNumeralAlignment.Tabular);

        var readout = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
        readout.Children.Add(_swatchDot);
        readout.Children.Add(_colorLabel);

        _formatHint = new TextBlock
        {
            Text = "Click copy · Right-click format · Esc",
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(165, 178, 198)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var loupeStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        loupeStack.Children.Add(zoomClip);
        loupeStack.Children.Add(readout);
        loupeStack.Children.Add(_formatHint);

        _loupeCard = new Border
        {
            Padding = new Thickness(12, 12, 12, 10),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(236, 14, 16, 24)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { Color = Colors.Black, Direction = 270, ShadowDepth = 4, BlurRadius = 16, Opacity = 0.42 },
            Child = loupeStack
        };
        _loupeCard.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");

        _canvas = new Canvas();
        _canvas.Children.Add(_loupeCard);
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
            _zoomRadius = Math.Clamp(_zoomRadius + (e.Delta > 0 ? -1 : 1), 3, 14);
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void UpdateLoupe(Point posDip)
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        int px = Math.Clamp((int)Math.Round(posDip.X * scale), 0, _frozenSource.PixelWidth - 1);
        int py = Math.Clamp((int)Math.Round(posDip.Y * scale), 0, _frozenSource.PixelHeight - 1);

        // Read single center pixel
        byte[] pixel = new byte[4];
        _frozenSource.CopyPixels(new Int32Rect(px, py, 1, 1), pixel, 4, 0);
        _currentColor = new RgbColor(pixel[2], pixel[1], pixel[0]);

        _swatchDot.Background = new SolidColorBrush(Color.FromRgb(_currentColor.R, _currentColor.G, _currentColor.B));
        _colorLabel.Text = FormatCurrentColor();

        // Update crisp zoomed patch
        int size = (_zoomRadius * 2) + 1;
        int rx = Math.Clamp(px - _zoomRadius, 0, Math.Max(0, _frozenSource.PixelWidth - size));
        int ry = Math.Clamp(py - _zoomRadius, 0, Math.Max(0, _frozenSource.PixelHeight - size));
        int rw = Math.Min(size, _frozenSource.PixelWidth - rx);
        int rh = Math.Min(size, _frozenSource.PixelHeight - ry);
        if (rw > 0 && rh > 0)
            _zoomImage.Source = new CroppedBitmap(_frozenSource, new Int32Rect(rx, ry, rw, rh));

        double lx = posDip.X + 20;
        double ly = posDip.Y + 20;
        if (lx + 170 > ActualWidth) lx = posDip.X - 185;
        if (ly + 175 > ActualHeight) ly = posDip.Y - 185;
        Canvas.SetLeft(_loupeCard, Math.Max(8, lx));
        Canvas.SetTop(_loupeCard, Math.Max(8, ly));
    }

    private string FormatCurrentColor()
    {
        if (_formatMode == 0) return _currentColor.ToHex();
        if (_formatMode == 1) return $"rgb({_currentColor.R}, {_currentColor.G}, {_currentColor.B})";
        var (h, s, l) = InlineToolEvaluator.RgbToHsl(_currentColor.R, _currentColor.G, _currentColor.B);
        return $"hsl({Math.Round(h)}, {Math.Round(s * 100)}%, {Math.Round(l * 100)}%)";
    }
}

/// <summary>
/// Floating Always-on-Top Tahoe-rimmed reference screenshot window.
/// Drag to move, scroll to zoom, Ctrl+Scroll for opacity, double-click or Esc to dismiss.
/// </summary>
public sealed class PinnedClipWindow : Window
{
    private double _baseWidth;
    private double _baseHeight;
    private double _zoom = 1.0;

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

        var img = new Image
        {
            Source = bmp,
            Width = _baseWidth,
            Height = _baseHeight,
            Stretch = Stretch.Uniform
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

        var imgFrame = new Border { CornerRadius = new CornerRadius(8), Child = img };
        VerreUiChrome.AttachRoundedClip(imgFrame, 8);

        var closeBtn = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = new SolidColorBrush(Color.FromArgb(215, 16, 18, 24)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Cursor = Cursors.Hand,
            Opacity = 0,
            ToolTip = "Close clip (Esc or double-click)",
            Child = VerreIcons.CreateFixed(VerreIcons.Close, 10, Brushes.White)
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
            else
            {
                _zoom = Math.Clamp(_zoom + (e.Delta > 0 ? 0.1 : -0.1), 0.4, 2.6);
                img.Width = _baseWidth * _zoom;
                img.Height = _baseHeight * _zoom;
            }
        };
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }
}
