using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Win32.Native;
using Verre.Win32.Shell;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOrientation = System.Windows.Controls.Orientation;

namespace Verre.App;

/// <summary>
/// Minimal 32px 3-zone macOS-style Top Bar shell host.
/// Dynamically mounts DI-registered ITopBarWidget modules with isolated error boundaries,
/// manages AppBar screen reservation, and listens for the Ctrl+Alt+Shift+T taskbar safety hotkey.
/// </summary>
public sealed class TopBarWindow : Window
{
    private const int HotkeyToggleTaskbarId = 0x5645; // 'VE'

    private readonly ISettingsStore _settingsStore;
    private readonly ITaskbarGuard _taskbarGuard;
    private readonly AppBarManager _appBar;
    private readonly IShellLogger _logger;
    private readonly IReadOnlyList<ITopBarWidget> _widgets;

    private readonly Border _barBackground;
    private readonly Border _bottomSpecularLine;
    private readonly StackPanel _leftZone;
    private readonly StackPanel _centerZone;
    private readonly StackPanel _rightZone;
    private readonly Dictionary<string, UIElement> _mountedViews = new(StringComparer.OrdinalIgnoreCase);

    private HwndSource? _hwndSource;
    private bool _isFullscreenHidden;
    private long _lastAppBarReapplyTick;

    public TopBarWindow(
        ISettingsStore settingsStore,
        ITaskbarGuard taskbarGuard,
        AppBarManager appBar,
        IEnumerable<ITopBarWidget> widgets,
        IShellLogger logger)
    {
        _settingsStore = settingsStore;
        _taskbarGuard = taskbarGuard;
        _appBar = appBar;
        _widgets = widgets.ToList();
        _logger = logger;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = WpfBrushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;

        _leftZone = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Left,
            Margin = new Thickness(6, 0, 0, 0)
        };

        _centerZone = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Center
        };

        _rightZone = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 6, 0)
        };

        var layoutGrid = new Grid();
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layoutGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Grid.SetColumn(_leftZone, 0);
        Grid.SetColumn(_centerZone, 1);
        Grid.SetColumn(_rightZone, 2);
        layoutGrid.Children.Add(_leftZone);
        layoutGrid.Children.Add(_centerZone);
        layoutGrid.Children.Add(_rightZone);

        _bottomSpecularLine = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false
        };
        _bottomSpecularLine.SetResourceReference(Border.BackgroundProperty, "SpecularBottomLineBrush");

        var topSheen = new Border
        {
            IsHitTestVisible = false
        };
        topSheen.SetResourceReference(Border.BackgroundProperty, "TopBarSheenBrush");

        var rootGrid = new Grid();
        rootGrid.Children.Add(topSheen);
        rootGrid.Children.Add(layoutGrid);
        rootGrid.Children.Add(_bottomSpecularLine);

        _barBackground = new Border
        {
            Child = rootGrid,
            SnapsToDevicePixels = true
        };
        _barBackground.SetResourceReference(Border.BackgroundProperty, "GlassTopBarFill");

        Content = _barBackground;

        SourceInitialized += OnSourceInitialized;
        _settingsStore.SettingsChanged += OnSettingsChanged;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.ApplyToolWindowStyle(hwnd, noActivate: false);

        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProc);

        // Emergency global hotkey: Ctrl+Alt+Shift+T restores/toggles the native Windows taskbar immediately
        Win32Interop.RegisterHotKey(
            hwnd,
            HotkeyToggleTaskbarId,
            Win32Interop.MOD_CONTROL | Win32Interop.MOD_ALT | Win32Interop.MOD_SHIFT | Win32Interop.MOD_NOREPEAT,
            (uint)'T');

        ApplyLayoutAndStyle(_settingsStore.Current);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY && wParam.ToInt32() == HotkeyToggleTaskbarId)
        {
            _taskbarGuard.ToggleNativeTaskbar();
            handled = true;
        }
        else if (_appBar.CallbackMessageId != 0 &&
                 msg == (int)_appBar.CallbackMessageId &&
                 wParam.ToInt32() == 1 && // ABN_POSCHANGED
                 !_isFullscreenHidden)
        {
            long now = Environment.TickCount64;
            if (now - _lastAppBarReapplyTick > 500)
            {
                _lastAppBarReapplyTick = now;
                Dispatcher.BeginInvoke(() => _taskbarGuard.ReapplyWorkAreaIfHidden());
            }
        }
        return 0;
    }

    public async Task MountAndStartWidgetsAsync(CancellationToken ct)
    {
        var settings = _settingsStore.Current;
        _leftZone.Children.Clear();
        _centerZone.Children.Clear();
        _rightZone.Children.Clear();

        foreach (var widget in _widgets.OrderBy(w => w.Order))
        {
            try
            {
                if (widget.CreateView() is UIElement view)
                {
                    var targetZone = widget.Zone switch
                    {
                        TopBarZone.Left => _leftZone,
                        TopBarZone.Center => _centerZone,
                        _ => _rightZone
                    };
                    view.Visibility = settings.IsWidgetEnabled(widget.Id) ? Visibility.Visible : Visibility.Collapsed;
                    _mountedViews[widget.Id] = view;
                    targetZone.Children.Add(view);
                }

                await widget.StartAsync(ct);
            }
            catch (Exception ex)
            {
                // Strict module isolation: one failing widget degrades safely without killing the shell
                _logger.Error(nameof(TopBarWindow), $"Widget '{widget.Id}' failed to start", ex);
            }
        }
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_settingsStore.Current.TopBar.HideOnFullscreen)
                return;

            if (hidden)
                Hide();
            else
            {
                Show();
                ApplyLayoutAndStyle(_settingsStore.Current);
            }
        });
    }

    public void ReapplyLayout()
    {
        Dispatcher.BeginInvoke(() => ApplyLayoutAndStyle(_settingsStore.Current));
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        Dispatcher.BeginInvoke(() => ApplyLayoutAndStyle(settings));
    }

    private void ApplyLayoutAndStyle(ShellSettings settings)
    {
        foreach (var kv in _mountedViews)
        {
            kv.Value.Visibility = settings.IsWidgetEnabled(kv.Key) ? Visibility.Visible : Visibility.Collapsed;
        }

        int heightDip = Math.Clamp(settings.TopBar.HeightPx, 26, 48);
        Height = heightDip;
        Width = SystemParameters.PrimaryScreenWidth;
        Left = 0;
        Top = 0;

        bool bare = settings.TopBar.Style == TopBarVisualStyle.BareTransparent;
        if (bare)
        {
            _barBackground.Background = WpfBrushes.Transparent;
            _bottomSpecularLine.Visibility = Visibility.Collapsed;
        }
        else
        {
            _barBackground.SetResourceReference(Border.BackgroundProperty, "GlassTopBarFill");
            _bottomSpecularLine.Visibility = Visibility.Visible;
        }

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;

        if (bare)
        {
            Win32Interop.DisableBlur(hwnd);
        }
        else
        {
            // Subtle native Windows 11 DWM Acrylic blur behind the full-width top bar
            byte tint = Verre.DesignSystem.Controls.AdaptiveThemeManager.IsCurrentlyLight ? (byte)236 : (byte)16;
            Win32Interop.EnableAcrylicBlur(hwnd, alpha: 110, r: tint, g: tint, b: (byte)Math.Min(255, tint + 6));
        }

        var source = PresentationSource.FromVisual(this);
        double dpiScaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
        double dpiScaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;

        int screenWidthPx = (int)Math.Round(SystemParameters.PrimaryScreenWidth * dpiScaleX);
        int barHeightPx = (int)Math.Round(heightDip * dpiScaleY);

        if (settings.TopBar.ReserveAppBarSpace && !_isFullscreenHidden)
        {
            _appBar.RegisterTopBar(hwnd, 0, 0, screenWidthPx, barHeightPx);
        }
        else
        {
            _appBar.Unregister();
        }

        // SHAppBarMessage recalculates work area from registered bars (including the hidden Windows taskbar).
        // Re-expand the bottom edge whenever the native taskbar is hidden by Verre.
        _taskbarGuard.ReapplyWorkAreaIfHidden();
    }

    protected override void OnClosed(EventArgs e)
    {
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0)
            Win32Interop.UnregisterHotKey(hwnd, HotkeyToggleTaskbarId);

        _hwndSource?.RemoveHook(WndProc);
        _appBar.Unregister();

        foreach (var w in _widgets)
        {
            try { w.Dispose(); } catch { }
        }
        base.OnClosed(e);
    }
}
