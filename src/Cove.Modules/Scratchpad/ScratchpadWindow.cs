using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Physics;
using Cove.DesignSystem.Controls;
using Cove.DesignSystem.Motion;

namespace Cove.Modules.Scratchpad;

/// <summary>
/// Pre-warmed Cove Indirect Glass floating scratchpad (Alt+N) auto-saved locally to
/// %APPDATA%\Cove\scratchpad.md. Full-bleed borderless writing canvas (zero nested card-in-card),
/// comfortable line height, subtle placeholder, sleek pill scrollbar, and unified CoveIcons.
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

    private const long DeactivateGraceMs = 180;
    private readonly DispatcherTimer _hideFailsafeTimer = new() { Interval = TimeSpan.FromMilliseconds(260) };
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private volatile bool _pinned;
    private bool _monospace;
    private volatile bool _isOpen;
    private volatile bool _isShown;
    private volatile bool _isWindowActive;
    private bool _isOpening;
    private long _openedAtTickMs;
    private bool _prewarmed;
    private HwndSource? _hwndSource;
    private bool _noteLoaded;
    private bool _noteLoading;
    private bool _suppressTextChanged;
    private volatile bool _isDirty;
    private int _saveGeneration;
    private string _latestText = string.Empty;

    public ScratchpadWindow(
        ISettingsStore settingsStore,
        IClipboardHistoryService clipboard,
        IOsdBus osd)
    {
        _settingsStore = settingsStore;
        _clipboard = clipboard;
        _osd = osd;

        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Cove");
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
            Child = CoveIcons.Create(CoveIcons.Note, 14, "AccentBrush")
        };

        var title = new TextBlock { Text = "Scratchpad", FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        titleStack.Children.Add(ico);
        titleStack.Children.Add(title);
        header.Children.Add(titleStack);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _monoBtn = MakeToolBtn(CoveIcons.Code, "Toggle Monospace Font", ToggleMonospace, out _monoIconHost);
        _pinBtn = MakeToolBtn(CoveIcons.Pin, "Keep Open When Unfocused", TogglePin, out _pinIconHost);
        var copyBtn = MakeToolBtn(CoveIcons.Copy, "Copy All Text", () =>
        {
            string txt = _editor?.Text ?? string.Empty;
            if (!string.IsNullOrEmpty(txt))
            {
                _clipboard.CopyText(txt);
                _osd.Publish(new OsdNotification(OsdKind.Toast, "\uE8C8", "Scratchpad copied", DurationMs: 1000));
            }
        }, out _);
        var closeBtn = MakeToolBtn(CoveIcons.Close, "Hide Scratchpad (Esc)", HideSmoothly, out _);

        actions.Children.Add(_monoBtn);
        actions.Children.Add(_pinBtn);
        actions.Children.Add(copyBtn);
        actions.Children.Add(closeBtn);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        root.Children.Add(header);

        var div1 = CoveUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 12);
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

        var div2 = CoveUiChrome.MakeHairlineDivider(verticalMargin: 0, horizontalMargin: 12);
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
        rightFooter.Children.Add(CoveUiChrome.MakeKeycapLegend(("Esc", "Hide")));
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
            TriggerSaveIfDirty();
        };

        UpdateStats();
        ApplyFontAndPinVisuals();

        _editor.TextChanged += (_, _) =>
        {
            _latestText = _editor.Text ?? string.Empty;
            UpdateStats();
            if (_suppressTextChanged)
                return;

            _isDirty = true;
            _savedBadge.Text = "Saving…";
            _saveDebounce.Stop();
            _saveDebounce.Start();
        };

        SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != 0)
            {
                _hwndSource = HwndSource.FromHwnd(hwnd);
                _hwndSource?.AddHook(WndProc);
            }
        };

        PreviewKeyDown += (_, e) =>
        {
            Key key = e.Key == Key.System
                ? e.SystemKey
                : e.Key == Key.ImeProcessed
                    ? e.ImeProcessedKey
                    : e.Key;

            if (key == Key.Escape)
            {
                e.Handled = true;
                HandleEscape();
            }
        };

        _hideFailsafeTimer.Tick += (_, _) =>
        {
            _hideFailsafeTimer.Stop();
            if (!_isOpen && (IsVisible || _isShown))
                FinishHide();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _isShown = false;
                _isWindowActive = false;
            }
        };
        Activated += (_, _) => _isWindowActive = true;
        Deactivated += (_, _) =>
        {
            _isWindowActive = false;
            if (_isOpening || (Environment.TickCount64 - Volatile.Read(ref _openedAtTickMs)) < DeactivateGraceMs)
                return;
            if ((_isOpen || IsVisible) && !_pinned)
                HideSmoothly();
        };

        _settingsChangedHandler = (_, s) =>
            Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
        _settingsStore.SettingsChanged += _settingsChangedHandler;
    }

    public void Prewarm()
    {
        if (_prewarmed || _isOpen || IsVisible || IsLoaded)
        {
            _prewarmed = true;
            return;
        }
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;
        Left = -10000;
        Top = -10000;
        Opacity = 0;
        Show();
        Hide();
        _isShown = false;
    }

    public void Toggle()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isOpen) HideSmoothly();
            else OpenPad();
        });
    }

    public bool IsPadOpen => _isOpen || _isShown;

    /// <summary>
    /// Unpinned scratchpad always intercepts Escape globally; pinned scratchpad intercepts Escape
    /// while active or right after launch so Escape still works normally in other apps when pinned aside.
    /// </summary>
    public bool ShouldInterceptGlobalEscape =>
        (_isOpen || _isShown) &&
        (!_pinned || _isWindowActive || (Environment.TickCount64 - Volatile.Read(ref _openedAtTickMs)) < 1500);

    public void HandleEscapeAsync()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Send, HandleEscape);
    }

    public void HandleEscape()
    {
        if (!_isOpen && !IsVisible && !_isShown)
            return;
        HideSmoothly();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const int VK_ESCAPE = 0x1B;

        if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && wParam.ToInt32() == VK_ESCAPE && (_isOpen || IsVisible || _isShown))
        {
            handled = true;
            HandleEscape();
        }

        return 0;
    }

    public void HideIfOpen()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Send, () => { if (_isOpen || IsVisible || _isShown) HideSmoothly(); });
    }

    private void OpenPad()
    {
        _hideFailsafeTimer.Stop();
        _isOpening = true;
        Volatile.Write(ref _openedAtTickMs, Environment.TickCount64);
        _isOpen = true;
        EnsureNoteLoadedAsync();
        RefreshAcrylicBackdrop();
        PositionOnCursorMonitor(PadWidth, PadHeight, verticalBias: 0.42);

        try
        {
            Opacity = 0;
            _isShown = true;
            Show();
            ForceForegroundActivate();
            _editor.Focus();
            Keyboard.Focus(_editor);
            _editor.CaretIndex = _editor.Text.Length;
        }
        finally
        {
            _isOpening = false;
            Volatile.Write(ref _openedAtTickMs, Environment.TickCount64);
        }

        if (!_isOpen)
        {
            FinishHide();
            return;
        }

        // Re-assert keyboard focus at Input priority so tray/Dock/Alt+N launches stick reliably
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (_isOpen && IsVisible)
            {
                ForceForegroundActivate();
                _editor.Focus();
                Keyboard.Focus(_editor);
            }
        });

        _openSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: -8, minScale: 0.972);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -8, minScale: 0.972), SpringConfig.SpotlightOpen);
    }

    private void HideSmoothly()
    {
        if (!_isOpen)
        {
            if (IsVisible || _isShown)
                FinishHide();
            return;
        }
        _saveDebounce.Stop();
        TriggerSaveIfDirty();
        _isOpen = false;

        if (_openSpring.Value <= 0.02 || Opacity <= 0.02)
        {
            FinishHide();
            return;
        }

        _hideFailsafeTimer.Stop();
        _hideFailsafeTimer.Start();
        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -5, minScale: 0.978), SpringConfig.SpotlightClose, onCompleted: () =>
        {
            if (!_isOpen)
                FinishHide();
        });
    }

    public bool CloseOnDismiss { get; set; }

    private void FinishHide()
    {
        _hideFailsafeTimer.Stop();
        _springHost.Cancel(_openSpring);
        _openSpring.SnapTo(0);
        Opacity = 0;
        _isShown = false;
        _isWindowActive = false;
        if (CloseOnDismiss)
        {
            FlushDirtySync();
            try { Close(); } catch { }
            return;
        }
        if (IsVisible)
            Hide();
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

        _pinIconHost.Child = CoveIcons.Create(CoveIcons.Pin, 13, _pinned ? "AccentBrush" : "TextSecondaryBrush");
        if (_pinned) _pinBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        else _pinBtn.Background = Brushes.Transparent;

        _monoIconHost.Child = CoveIcons.Create(CoveIcons.Code, 13, _monospace ? "AccentBrush" : "TextSecondaryBrush");
        if (_monospace) _monoBtn.SetResourceReference(Control.BackgroundProperty, "AccentSoftFill");
        else _monoBtn.Background = Brushes.Transparent;
    }

    private void EnsureNoteLoadedAsync()
    {
        if (_noteLoaded || _noteLoading)
            return;
        _noteLoading = true;

        _ = Task.Run(async () =>
        {
            string? loaded = null;
            try
            {
                if (File.Exists(_notePath))
                    loaded = await File.ReadAllTextAsync(_notePath).ConfigureAwait(false);
            }
            catch { }

            if (_disposed) return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                _noteLoading = false;
                _noteLoaded = true;
                if (_disposed || _isDirty)
                    return;

                if (!string.IsNullOrEmpty(loaded))
                {
                    _suppressTextChanged = true;
                    try
                    {
                        _editor.Text = loaded;
                        _latestText = loaded;
                        _editor.CaretIndex = loaded.Length;
                    }
                    finally { _suppressTextChanged = false; }
                    UpdateStats();
                }
                _savedBadge.Text = "Saved";
            });
        });
    }

    private void TriggerSaveIfDirty()
    {
        if (!_isDirty || _disposed)
            return;

        string snapshot = _editor.Text ?? string.Empty;
        _latestText = snapshot;
        _isDirty = false;
        int gen = Interlocked.Increment(ref _saveGeneration);

        _ = SaveNoteAsync(snapshot, gen);
    }

    private async Task SaveNoteAsync(string content, int generation)
    {
        bool acquired = false;
        try
        {
            await _saveGate.WaitAsync().ConfigureAwait(false);
            acquired = true;

            if (generation != Volatile.Read(ref _saveGeneration))
                return;

            string? dir = Path.GetDirectoryName(_notePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            await File.WriteAllTextAsync(_notePath, content).ConfigureAwait(false);

            if (!_disposed && generation == Volatile.Read(ref _saveGeneration) && !_isDirty)
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_disposed && !_isDirty)
                        _savedBadge.Text = "Saved";
                });
            }
        }
        catch { }
        finally
        {
            if (acquired)
            {
                try { _saveGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void FlushDirtySync()
    {
        if (!_isDirty) return;
        string snapshot = _latestText;
        _isDirty = false;
        Interlocked.Increment(ref _saveGeneration);

        bool acquired = false;
        try
        {
            acquired = _saveGate.Wait(500);
            string? dir = Path.GetDirectoryName(_notePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_notePath, snapshot);
        }
        catch { }
        finally
        {
            if (acquired)
            {
                try { _saveGate.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void UpdateStats()
    {
        string text = _editor.Text ?? string.Empty;
        _placeholderText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        int words = CountWords(text.AsSpan());
        _statsText.Text = $"{words} word{(words == 1 ? "" : "s")} · {text.Length} chars";
    }

    private static int CountWords(ReadOnlySpan<char> text)
    {
        int words = 0;
        bool inWord = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                words++;
            }
        }
        return words;
    }

    private static Button MakeToolBtn(string iconPath, string tooltip, Action click, out Border iconHost)
    {
        iconHost = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = CoveIcons.Create(iconPath, 13, "TextSecondaryBrush")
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

    private volatile bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _settingsStore.SettingsChanged -= _settingsChangedHandler;
        _hideFailsafeTimer.Stop();
        _saveDebounce.Stop();
        FlushDirtySync();
        _hwndSource?.RemoveHook(WndProc);
        _saveGate.Dispose();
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
