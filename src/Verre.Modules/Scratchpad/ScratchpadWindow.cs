using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Scratchpad;

/// <summary>
/// Pre-warmed Tahoe Liquid Rim floating scratchpad (Alt+N) auto-saved locally to
/// %APPDATA%\Verre\scratchpad.md with monospace toggle, Pin-on-Top, and instant copy.
/// </summary>
public sealed class ScratchpadWindow : AcrylicGlassWindow, IDisposable
{
    private const double PadWidth = 456;
    private const double PadHeight = 360;

    private readonly ISettingsStore _settingsStore;
    private readonly IClipboardHistoryService _clipboard;
    private readonly IOsdBus _osd;
    private readonly string _notePath;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DispatcherTimer _saveDebounce;

    private readonly TextBox _editor;
    private readonly TextBlock _statsText;
    private readonly TextBlock _savedBadge;
    private readonly Button _pinBtn;
    private readonly Button _monoBtn;

    private bool _pinned;
    private bool _monospace;
    private bool _isOpen;
    private bool _prewarmed;

    public ScratchpadWindow(
        ISettingsStore settingsStore,
        IClipboardHistoryService clipboard,
        IOsdBus osd)
    {
        _settingsStore = settingsStore;
        _clipboard = clipboard;
        _osd = osd;

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Verre");
        Directory.CreateDirectory(dir);
        _notePath = Path.Combine(dir, "scratchpad.md");

        _pinned = settingsStore.Current.Scratchpad.PinOnTop;
        _monospace = settingsStore.Current.Scratchpad.UseMonospace;

        DarkAcrylicAlpha = 224;
        LightAcrylicAlpha = 236;
        GlassCornerRadius = new CornerRadius(8);
        Width = PadWidth;
        Height = PadHeight;
        Opacity = 0;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(40) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });

        // Header bar (draggable!)
        var header = new Grid { Background = Brushes.Transparent, Margin = new Thickness(12, 0, 8, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ico = new TextBlock { Text = "\uE70B", FontSize = 13, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        ico.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        ico.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var title = new TextBlock { Text = "Scratchpad", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleStack.Children.Add(ico);
        titleStack.Children.Add(title);
        header.Children.Add(titleStack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _monoBtn = MakeToolBtn("\uE943", "Toggle Monospace Font", ToggleMonospace);
        _pinBtn = MakeToolBtn("\uE718", "Keep Open When Unfocused", TogglePin);
        var copyBtn = MakeToolBtn("\uE8C8", "Copy All Text", () =>
        {
            string txt = _editor?.Text ?? string.Empty;
            if (!string.IsNullOrEmpty(txt))
            {
                _clipboard.CopyText(txt);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Scratchpad copied", DurationMs: 1000));
            }
        });
        var closeBtn = MakeToolBtn("\uE711", "Hide Scratchpad (Esc)", HideSmoothly);
        actions.Children.Add(_monoBtn);
        actions.Children.Add(_pinBtn);
        actions.Children.Add(copyBtn);
        actions.Children.Add(closeBtn);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        root.Children.Add(header);

        var div1 = new Border { Height = 1, Margin = new Thickness(10, 0, 10, 0) };
        div1.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(div1, 1);
        root.Children.Add(div1);

        // Editor inside a clean subtle glass card surface with custom scrollbar
        _editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(14, 12, 14, 12),
            FontSize = 13
        };
        _editor.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        _editor.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");
        var editorCard = new Border
        {
            Margin = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Child = _editor
        };
        editorCard.SetResourceReference(Border.BackgroundProperty, "GlassCardFill");
        editorCard.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
        Grid.SetRow(editorCard, 2);
        root.Children.Add(editorCard);

        var div2 = new Border { Height = 1, Margin = new Thickness(10, 0, 10, 0) };
        div2.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(div2, 3);
        root.Children.Add(div2);

        // Footer with keycap hint
        var footer = new Grid { Margin = new Thickness(14, 0, 14, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statsText = new TextBlock { FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center };
        _statsText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Typography.SetNumeralAlignment(_statsText, FontNumeralAlignment.Tabular);

        var rightFooter = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _savedBadge = new TextBlock { Text = "Saved locally", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        _savedBadge.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        rightFooter.Children.Add(_savedBadge);
        rightFooter.Children.Add(VerreUiChrome.MakeKeycapLegend(("Esc", "Hide")));
        Grid.SetColumn(rightFooter, 1);

        footer.Children.Add(_statsText);
        footer.Children.Add(rightFooter);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        SetGlassContent(root, new Thickness(0));

        _saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveDebounce.Tick += (_, _) =>
        {
            _saveDebounce.Stop();
            SaveNote();
        };

        LoadNote();
        ApplyFontAndPinVisuals();

        _editor.TextChanged += (_, _) =>
        {
            UpdateStats();
            _savedBadge.Text = "Saving…";
            _saveDebounce.Stop();
            _saveDebounce.Start();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                HideSmoothly();
            }
        };

        Deactivated += (_, _) =>
        {
            if (_isOpen && !_pinned)
                HideSmoothly();
        };
    }

    public void Prewarm()
    {
        if (_prewarmed) return;
        _prewarmed = true;
        Left = -10000;
        Top = -10000;
        Opacity = 0;
        Show();
        Hide();
    }

    public void Toggle()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isOpen) HideSmoothly();
            else OpenPad();
        });
    }

    public void HideIfOpen()
    {
        Dispatcher.BeginInvoke(() => { if (_isOpen) HideSmoothly(); });
    }

    private void OpenPad()
    {
        _isOpen = true;
        RefreshAcrylicBackdrop();
        PositionOnCursorMonitor(PadWidth, PadHeight, verticalBias: 0.42);
        Opacity = 0;
        Show();
        ForceForegroundActivate();
        _editor.Focus();
        Keyboard.Focus(_editor);
        _editor.CaretIndex = _editor.Text.Length;

        _openSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: -8, minScale: 0.965);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -8, minScale: 0.965), SpringConfig.SpotlightOpen);
    }

    private void HideSmoothly()
    {
        if (!_isOpen) return;
        SaveNote();
        _isOpen = false;
        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -5, minScale: 0.975), SpringConfig.SpotlightClose, onCompleted: () =>
        {
            if (!_isOpen) Hide();
        });
    }

    private void TogglePin()
    {
        _pinned = !_pinned;
        ApplyFontAndPinVisuals();
    }

    private void ToggleMonospace()
    {
        _monospace = !_monospace;
        ApplyFontAndPinVisuals();
    }

    private void ApplyFontAndPinVisuals()
    {
        if (_monospace)
            _editor.FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI");
        else
            _editor.SetResourceReference(TextBox.FontFamilyProperty, "FontPrimary");

        if (_pinBtn.Content is TextBlock ptb)
            ptb.SetResourceReference(TextBlock.ForegroundProperty, _pinned ? "AccentBrush" : "TextSecondaryBrush");
        if (_monoBtn.Content is TextBlock mtb)
            mtb.SetResourceReference(TextBlock.ForegroundProperty, _monospace ? "AccentBrush" : "TextSecondaryBrush");
    }

    private void LoadNote()
    {
        try
        {
            if (File.Exists(_notePath))
                _editor.Text = File.ReadAllText(_notePath);
        }
        catch { }
        UpdateStats();
    }

    private void SaveNote()
    {
        try
        {
            File.WriteAllText(_notePath, _editor.Text ?? string.Empty);
            _savedBadge.Text = "Saved";
        }
        catch { }
    }

    private void UpdateStats()
    {
        string text = _editor.Text ?? string.Empty;
        int words = string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        _statsText.Text = $"{words} word{(words == 1 ? "" : "s")} · {text.Length} chars";
    }

    private static Button MakeToolBtn(string glyph, string tooltip, Action click)
    {
        var tb = new TextBlock { Text = glyph, FontSize = 12 };
        tb.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        tb.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        var btn = new Button
        {
            Content = tb,
            Width = 28,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = tooltip
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        btn.Click += (_, _) => click();
        return btn;
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _saveDebounce.Stop();
        SaveNote();
        _springHost.Dispose();
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
        {
            try
            {
                Dispatcher.Invoke(() =>
                {
                    if (IsLoaded) Close();
                });
            }
            catch { }
        }
    }
}
