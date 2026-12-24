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
/// %APPDATA%\Verre\scratchpad.md. Full-bleed borderless writing canvas (zero nested card-in-card),
/// comfortable line height, subtle placeholder, sleek pill scrollbar, and unified VerreIcons.
/// </summary>
public sealed class ScratchpadWindow : AcrylicGlassWindow, IDisposable
{
    private const double PadWidth = 464;
    private const double PadHeight = 368;

    private readonly ISettingsStore _settingsStore;
    private readonly IClipboardHistoryService _clipboard;
    private readonly IOsdBus _osd;
    private readonly string _notePath;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DispatcherTimer _saveDebounce;
    private readonly EventHandler<ShellSettings> _settingsChangedHandler;

    private readonly TextBox _editor;
    private readonly TextBlock _placeholderText;
    private readonly TextBlock _statsText;
    private readonly TextBlock _savedBadge;
    private readonly Button _pinBtn;
    private readonly Border _pinIconHost;
    private readonly Button _monoBtn;
    private readonly Border _monoIconHost;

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
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });

        // 1. Draggable header bar
        var header = new Grid { Background = Brushes.Transparent, Margin = new Thickness(16, 0, 10, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var ico = new Border
        {
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.Create(VerreIcons.Note, 14, "AccentBrush")
        };

        var title = new TextBlock { Text = "Scratchpad", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleStack.Children.Add(ico);
        titleStack.Children.Add(title);
        header.Children.Add(titleStack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _monoBtn = MakeToolBtn(VerreIcons.Code, "Toggle Monospace Font", ToggleMonospace, out _monoIconHost);
        _pinBtn = MakeToolBtn(VerreIcons.Pin, "Keep Open When Unfocused", TogglePin, out _pinIconHost);
        var copyBtn = MakeToolBtn(VerreIcons.Copy, "Copy All Text", () =>
        {
            string txt = _editor?.Text ?? string.Empty;
            if (!string.IsNullOrEmpty(txt))
            {
                _clipboard.CopyText(txt);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Scratchpad copied", DurationMs: 1000));
            }
        }, out _);
        var closeBtn = MakeToolBtn(VerreIcons.Close, "Hide Scratchpad (Esc)", HideSmoothly, out _);

        actions.Children.Add(_monoBtn);
        actions.Children.Add(_pinBtn);
        actions.Children.Add(copyBtn);
        actions.Children.Add(closeBtn);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        root.Children.Add(header);

        var div1 = VerreUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 12);
        Grid.SetRow(div1, 1);
        root.Children.Add(div1);

        // 2. Full-bleed borderless writing canvas (zero nested card-inside-card, sleek implicit pill scrollbar!)
        var editorHost = new Grid();

        _placeholderText = new TextBlock
        {
            Text = "Write a quick note, snippet, or checklist…",
            FontSize = 13,
            Margin = new Thickness(20, 14, 20, 14),
            IsHitTestVisible = false,
            Opacity = 0.50
        };
        _placeholderText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _placeholderText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(20, 14, 20, 14),
            FontSize = 13
        };
        TextBlock.SetLineHeight(_editor, 20);
        _editor.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        _editor.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");

        editorHost.Children.Add(_placeholderText);
        editorHost.Children.Add(_editor);
        Grid.SetRow(editorHost, 2);
        root.Children.Add(editorHost);

        var div2 = VerreUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 12);
        Grid.SetRow(div2, 3);
        root.Children.Add(div2);

        // 3. Footer
        var footer = new Grid { Margin = new Thickness(16, 0, 16, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _statsText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _statsText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        Typography.SetNumeralAlignment(_statsText, FontNumeralAlignment.Tabular);

        var rightFooter = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _savedBadge = new TextBlock { Text = "Saved", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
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

        _settingsChangedHandler = (_, s) =>
            Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
        _settingsStore.SettingsChanged += _settingsChangedHandler;
    }

    public void Prewarm()
    {
        if (_prewarmed) return;
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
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
        ApplySpringPresence(0, slideDistanceDip: -8, minScale: 0.972);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -8, minScale: 0.972), SpringConfig.SpotlightOpen);
    }

    private void HideSmoothly()
    {
        if (!_isOpen) return;
        SaveNote();
        _isOpen = false;
        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -5, minScale: 0.978), SpringConfig.SpotlightClose, onCompleted: () =>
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
        _editor.SetResourceReference(TextBox.FontFamilyProperty, _monospace ? "FontMono" : "FontPrimary");

        _pinIconHost.Child = VerreIcons.Create(VerreIcons.Pin, 13, _pinned ? "AccentBrush" : "TextSecondaryBrush");
        if (_pinned) _pinBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        else _pinBtn.Background = Brushes.Transparent;

        _monoIconHost.Child = VerreIcons.Create(VerreIcons.Code, 13, _monospace ? "AccentBrush" : "TextSecondaryBrush");
        if (_monospace) _monoBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        else _monoBtn.Background = Brushes.Transparent;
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
        _placeholderText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        int words = string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        _statsText.Text = $"{words} word{(words == 1 ? "" : "s")} · {text.Length} chars";
    }

    private static Button MakeToolBtn(string iconPath, string tooltip, Action click, out Border iconHost)
    {
        iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = VerreIcons.Create(iconPath, 13, "TextSecondaryBrush")
        };
        var btn = new Button
        {
            Content = iconHost,
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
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

        _settingsStore.SettingsChanged -= _settingsChangedHandler;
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
