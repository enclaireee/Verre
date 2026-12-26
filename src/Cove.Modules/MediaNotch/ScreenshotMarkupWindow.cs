using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;
using Microsoft.Win32;

namespace Cove.Modules.MediaNotch;

/// <summary>
/// Lightweight, zero-dependency Cove Indirect Glass screenshot quick-markup editor.
/// Supports Pen, Highlighter, Rectangle, Arrow, color swatches, Undo (Ctrl+Z),
/// Copy to Clipboard (Ctrl+C), Save PNG (Ctrl+S), and direct drag-out.
/// </summary>
public sealed class ScreenshotMarkupWindow : AcrylicGlassWindow
{
    private enum MarkupTool { Pen, Highlighter, Rectangle, Arrow }

    private static readonly Color[] PaletteColors =
    [
        Color.FromRgb(239, 68, 68),   // Signal Red
        Color.FromRgb(230, 169, 92),  // Cove Warm Amber
        Color.FromRgb(56, 189, 248),  // Sky Blue
        Color.FromRgb(52, 211, 153),  // Emerald
        Color.FromRgb(248, 250, 252)  // Pure White
    ];

    private readonly string _sourceImagePath;
    private readonly IClipboardHistoryService _clipboard;
    private readonly IOsdBus _osd;
    private readonly Action<string>? _onExported;

    private readonly Grid _stageGrid;
    private readonly Image _baseImage;
    private readonly Canvas _inkCanvas;
    private readonly Dictionary<MarkupTool, Border> _toolButtons = new();
    private readonly List<Border> _swatchButtons = new();
    private readonly Stack<UIElement> _strokes = new();

    private BitmapSource? _sourceBitmap;
    private MarkupTool _activeTool = MarkupTool.Pen;
    private Color _activeColor = PaletteColors[0];
    private bool _isDrawing;
    private Point _startPt;
    private Polyline? _activePolyline;
    private Rectangle? _activeRect;
    private Canvas? _activeArrowGroup;

    public ScreenshotMarkupWindow(
        string imagePath,
        IClipboardHistoryService clipboard,
        IOsdBus osd,
        Action<string>? onExported = null)
    {
        _sourceImagePath = imagePath;
        _clipboard = clipboard;
        _osd = osd;
        _onExported = onExported;

        Title = "Cove — Quick Markup";
        ApplyNoActivateStyle = false;
        DarkAcrylicAlpha = 238;
        LightAcrylicAlpha = 244;
        GlassCornerRadius = new CornerRadius(10);

        _sourceBitmap = LoadBitmap(imagePath);
        int imgW = _sourceBitmap?.PixelWidth ?? 640;
        int imgH = _sourceBitmap?.PixelHeight ?? 400;

        // Fit comfortably on the cursor's monitor
        var mon = WindowEffectsBridge.Current?.GetMonitorForCursor();
        double scale = mon is not null ? Math.Max(0.5, mon.DpiScale) : 1.0;
        double maxStageW = mon is not null ? Math.Max(420, (mon.WorkAreaPx.Width / scale) * 0.72) : 920;
        double maxStageH = mon is not null ? Math.Max(300, (mon.WorkAreaPx.Height / scale) * 0.68) : 600;

        double fitScale = Math.Min(1.0, Math.Min(maxStageW / Math.Max(1, imgW), maxStageH / Math.Max(1, imgH)));
        double stageW = Math.Max(360, Math.Round(imgW * fitScale));
        double stageH = Math.Max(220, Math.Round(imgH * fitScale));

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });

        // 1. Top Toolbar (Tools left, Swatches center, Undo/Clear/Close right)
        var toolbar = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var toolStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        toolStrip.Children.Add(MakeToolButton(MarkupTool.Pen, CoveIcons.Pen, "Pen (1)"));
        toolStrip.Children.Add(MakeToolButton(MarkupTool.Highlighter, CoveIcons.Highlighter, "Highlighter (2)"));
        toolStrip.Children.Add(MakeToolButton(MarkupTool.Arrow, CoveIcons.ArrowDiag, "Arrow (3)"));
        toolStrip.Children.Add(MakeToolButton(MarkupTool.Rectangle, CoveIcons.Maximize, "Rectangle (4)"));
        toolbar.Children.Add(toolStrip);

        var swatchStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        for (int i = 0; i < PaletteColors.Length; i++)
            swatchStrip.Children.Add(MakeSwatchButton(PaletteColors[i], i));
        Grid.SetColumn(swatchStrip, 1);
        toolbar.Children.Add(swatchStrip);

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        rightTools.Children.Add(MakeIconAction(CoveIcons.Undo, "Undo (Ctrl+Z)", UndoLastStroke));
        rightTools.Children.Add(MakeIconAction(CoveIcons.Trash, "Clear all annotations", ClearAllStrokes));
        rightTools.Children.Add(MakeIconAction(CoveIcons.Close, "Close (Esc)", Close));
        Grid.SetColumn(rightTools, 2);
        toolbar.Children.Add(rightTools);

        toolbar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == toolbar)
                DragMove();
        };
        root.Children.Add(toolbar);

        var div1 = new Border { Height = 1, SnapsToDevicePixels = true };
        div1.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(div1, 1);
        root.Children.Add(div1);

        // 2. Drawing Stage
        _baseImage = new Image
        {
            Source = _sourceBitmap,
            Stretch = Stretch.Uniform,
            Width = stageW,
            Height = stageH,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(_baseImage, BitmapScalingMode.HighQuality);

        _inkCanvas = new Canvas
        {
            Width = stageW,
            Height = stageH,
            Background = Brushes.Transparent,
            ClipToBounds = true,
            Cursor = Cursors.Cross
        };
        _inkCanvas.MouseLeftButtonDown += OnCanvasMouseDown;
        _inkCanvas.MouseMove += OnCanvasMouseMove;
        _inkCanvas.MouseLeftButtonUp += OnCanvasMouseUp;

        _stageGrid = new Grid
        {
            Width = stageW,
            Height = stageH,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ClipToBounds = true
        };
        _stageGrid.Children.Add(_baseImage);
        _stageGrid.Children.Add(_inkCanvas);

        var stageFrame = new Border
        {
            Margin = new Thickness(14),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = _stageGrid
        };
        stageFrame.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        CoveUiChrome.AttachRoundedClip(stageFrame, 6);
        Grid.SetRow(stageFrame, 2);
        root.Children.Add(stageFrame);

        var div2 = new Border { Height = 1, SnapsToDevicePixels = true };
        div2.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(div2, 3);
        root.Children.Add(div2);

        // 3. Bottom Action Footer (Dimensions + Copy + Save)
        var footer = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var dimLbl = new TextBlock
        {
            Text = $"{imgW} × {imgH} px · Ctrl+Z Undo · Ctrl+C Copy · Ctrl+S Save",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        dimLbl.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        dimLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        footer.Children.Add(dimLbl);

        var actionButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actionButtons.Children.Add(MakeFooterPill(CoveIcons.Save, "Save…", isAccent: false, SaveAnnotatedPng));
        actionButtons.Children.Add(MakeFooterPill(CoveIcons.Copy, "Copy", isAccent: true, CopyAnnotatedToClipboard));
        Grid.SetColumn(actionButtons, 1);
        footer.Children.Add(actionButtons);

        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        SetGlassContent(root, new Thickness(0));

        double winW = Math.Max(520, stageW + 30);
        double winH = stageH + 46 + 42 + 30 + 4;
        Width = winW;
        Height = winH;
        PositionOnCursorMonitor(winW, winH, verticalBias: 0.46);

        SelectTool(MarkupTool.Pen);
        SelectColor(0);

        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (e.Key == Key.Z) { e.Handled = true; UndoLastStroke(); return; }
            if (e.Key == Key.C) { e.Handled = true; CopyAnnotatedToClipboard(); return; }
            if (e.Key == Key.S) { e.Handled = true; SaveAnnotatedPng(); return; }
        }

        switch (e.Key)
        {
            case Key.D1: SelectTool(MarkupTool.Pen); break;
            case Key.D2: SelectTool(MarkupTool.Highlighter); break;
            case Key.D3: SelectTool(MarkupTool.Arrow); break;
            case Key.D4: SelectTool(MarkupTool.Rectangle); break;
        }
    }

    private Border MakeToolButton(MarkupTool tool, string iconPath, string tooltip)
    {
        var btn = new Border
        {
            Width = 30,
            Height = 28,
            Margin = new Thickness(0, 0, 4, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = CoveIcons.Create(iconPath, 14, "TextPrimaryBrush")
        };
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; SelectTool(tool); };
        _toolButtons[tool] = btn;
        return btn;
    }

    private Border MakeSwatchButton(Color color, int index)
    {
        var dot = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = new SolidColorBrush(color),
            Stroke = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
            StrokeThickness = 1
        };

        var wrap = new Border
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.Hand,
            Child = dot
        };
        wrap.MouseLeftButtonUp += (_, e) => { e.Handled = true; SelectColor(index); };
        _swatchButtons.Add(wrap);
        return wrap;
    }

    private static Border MakeIconAction(string iconPath, string tooltip, Action onClick)
    {
        var btn = new Border
        {
            Width = 28,
            Height = 28,
            Margin = new Thickness(4, 0, 0, 0),
            CornerRadius = new CornerRadius(6),
            Cursor = Cursors.Hand,
            ToolTip = tooltip,
            Child = CoveIcons.Create(iconPath, 13.5, "TextSecondaryBrush")
        };
        btn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        btn.MouseEnter += (_, _) => btn.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
        btn.MouseLeave += (_, _) => btn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return btn;
    }

    private static Border MakeFooterPill(string iconPath, string label, bool isAccent, Action onClick)
    {
        string fgKey = isAccent ? "AccentForegroundBrush" : "TextPrimaryBrush";
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ic = CoveIcons.Create(iconPath, 12.5, fgKey);
        if (ic is FrameworkElement fe) fe.Margin = new Thickness(0, 0, 6, 0);
        var txt = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        txt.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        txt.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        row.Children.Add(ic);
        row.Children.Add(txt);

        var pill = new Border
        {
            Height = 28,
            Padding = new Thickness(11, 0, 11, 0),
            Margin = new Thickness(6, 0, 0, 0),
            CornerRadius = new CornerRadius(6),
            Cursor = Cursors.Hand,
            Child = row
        };
        pill.SetResourceReference(Border.BackgroundProperty, isAccent ? "AccentBrush" : "SubtleControlFill");
        pill.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return pill;
    }

    private void SelectTool(MarkupTool tool)
    {
        _activeTool = tool;
        foreach (var kv in _toolButtons)
        {
            bool active = kv.Key == tool;
            kv.Value.SetResourceReference(Border.BackgroundProperty, active ? "AccentSoftFill" : "SubtleControlFill");
            kv.Value.SetResourceReference(Border.BorderBrushProperty, active ? "AccentBrush" : "DividerBrush");
        }
    }

    private void SelectColor(int idx)
    {
        if (idx < 0 || idx >= PaletteColors.Length) return;
        _activeColor = PaletteColors[idx];
        for (int i = 0; i < _swatchButtons.Count; i++)
        {
            if (i == idx)
                _swatchButtons[i].SetResourceReference(Border.BorderBrushProperty, "TextPrimaryBrush");
            else
                _swatchButtons[i].BorderBrush = Brushes.Transparent;
        }
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDrawing = true;
        _startPt = e.GetPosition(_inkCanvas);
        _inkCanvas.CaptureMouse();

        if (_activeTool is MarkupTool.Pen or MarkupTool.Highlighter)
        {
            var brush = _activeTool == MarkupTool.Highlighter
                ? new SolidColorBrush(Color.FromArgb(108, _activeColor.R, _activeColor.G, _activeColor.B))
                : new SolidColorBrush(_activeColor);
            brush.Freeze();

            _activePolyline = new Polyline
            {
                Stroke = brush,
                StrokeThickness = _activeTool == MarkupTool.Highlighter ? 14.0 : 3.2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Points = [_startPt]
            };
            _inkCanvas.Children.Add(_activePolyline);
            _strokes.Push(_activePolyline);
        }
        else if (_activeTool == MarkupTool.Rectangle)
        {
            var brush = new SolidColorBrush(_activeColor);
            brush.Freeze();
            _activeRect = new Rectangle
            {
                Stroke = brush,
                StrokeThickness = 2.8,
                RadiusX = 3,
                RadiusY = 3,
                Width = 1,
                Height = 1
            };
            Canvas.SetLeft(_activeRect, _startPt.X);
            Canvas.SetTop(_activeRect, _startPt.Y);
            _inkCanvas.Children.Add(_activeRect);
            _strokes.Push(_activeRect);
        }
        else if (_activeTool == MarkupTool.Arrow)
        {
            _activeArrowGroup = new Canvas { IsHitTestVisible = false };
            _inkCanvas.Children.Add(_activeArrowGroup);
            _strokes.Push(_activeArrowGroup);
            UpdateArrowVisual(_activeArrowGroup, _startPt, _startPt, _activeColor);
        }
    }

    private void OnCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDrawing) return;
        Point cur = e.GetPosition(_inkCanvas);

        if (_activePolyline is not null)
        {
            _activePolyline.Points.Add(cur);
        }
        else if (_activeRect is not null)
        {
            double x = Math.Min(_startPt.X, cur.X);
            double y = Math.Min(_startPt.Y, cur.Y);
            double w = Math.Max(1, Math.Abs(cur.X - _startPt.X));
            double h = Math.Max(1, Math.Abs(cur.Y - _startPt.Y));
            Canvas.SetLeft(_activeRect, x);
            Canvas.SetTop(_activeRect, y);
            _activeRect.Width = w;
            _activeRect.Height = h;
        }
        else if (_activeArrowGroup is not null)
        {
            UpdateArrowVisual(_activeArrowGroup, _startPt, cur, _activeColor);
        }
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDrawing) return;
        _isDrawing = false;
        _inkCanvas.ReleaseMouseCapture();
        _activePolyline = null;
        _activeRect = null;
        _activeArrowGroup = null;
    }

    private static void UpdateArrowVisual(Canvas host, Point from, Point to, Color color)
    {
        host.Children.Clear();
        var brush = new SolidColorBrush(color);
        brush.Freeze();

        var shaft = new Line
        {
            X1 = from.X, Y1 = from.Y,
            X2 = to.X, Y2 = to.Y,
            Stroke = brush,
            StrokeThickness = 3.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        host.Children.Add(shaft);

        double dx = to.X - from.X;
        double dy = to.Y - from.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 6) return;

        double angle = Math.Atan2(dy, dx);
        double headLen = 13.0;
        double spread = 0.52;
        var p1 = new Point(to.X - headLen * Math.Cos(angle - spread), to.Y - headLen * Math.Sin(angle - spread));
        var p2 = new Point(to.X - headLen * Math.Cos(angle + spread), to.Y - headLen * Math.Sin(angle + spread));

        var head = new Polyline
        {
            Stroke = brush,
            StrokeThickness = 3.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Points = [p1, to, p2]
        };
        host.Children.Add(head);
    }

    private void UndoLastStroke()
    {
        if (_strokes.Count == 0) return;
        var el = _strokes.Pop();
        _inkCanvas.Children.Remove(el);
    }

    private void ClearAllStrokes()
    {
        _strokes.Clear();
        _inkCanvas.Children.Clear();
    }

    private string? ExportAnnotatedToTempPng()
    {
        try
        {
            int pxW = _sourceBitmap?.PixelWidth ?? Math.Max(1, (int)Math.Round(_stageGrid.ActualWidth));
            int pxH = _sourceBitmap?.PixelHeight ?? Math.Max(1, (int)Math.Round(_stageGrid.ActualHeight));
            double dpiX = 96.0 * (pxW / Math.Max(1.0, _stageGrid.ActualWidth));
            double dpiY = 96.0 * (pxH / Math.Max(1.0, _stageGrid.ActualHeight));

            var rtb = new RenderTargetBitmap(pxW, pxH, dpiX, dpiY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var vb = new VisualBrush(_stageGrid) { Stretch = Stretch.Fill };
                dc.DrawRectangle(vb, null, new Rect(0, 0, _stageGrid.ActualWidth, _stageGrid.ActualHeight));
            }
            rtb.Render(dv);

            string outDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Cove", "Markup");
            Directory.CreateDirectory(outDir);
            string outPath = System.IO.Path.Combine(outDir, $"Screenshot_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png");

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            encoder.Save(fs);
            return outPath;
        }
        catch
        {
            return null;
        }
    }

    private void CopyAnnotatedToClipboard()
    {
        string? exported = _strokes.Count == 0 && File.Exists(_sourceImagePath)
            ? _sourceImagePath
            : ExportAnnotatedToTempPng();
        if (string.IsNullOrEmpty(exported)) return;

        _clipboard.CopyImageFile(exported);
        _onExported?.Invoke(exported);
        _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Annotated screenshot copied", DurationMs: 1400));
        Close();
    }

    private void SaveAnnotatedPng()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Annotated Screenshot",
            Filter = "PNG Image (*.png)|*.png",
            FileName = $"Screenshot_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png",
            DefaultExt = ".png"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        string? exported = _strokes.Count == 0 && File.Exists(_sourceImagePath)
            ? _sourceImagePath
            : ExportAnnotatedToTempPng();
        if (string.IsNullOrEmpty(exported)) return;

        try
        {
            File.Copy(exported, dlg.FileName, overwrite: true);
            _onExported?.Invoke(dlg.FileName);
            _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE74E", "Screenshot saved", DurationMs: 1400));
            Close();
        }
        catch { }
    }

    private static BitmapSource? LoadBitmap(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = fs;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
