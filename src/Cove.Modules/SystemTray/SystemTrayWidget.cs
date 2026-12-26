using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.SystemTray;

/// <summary>
/// Top-Bar right-zone widget hosting pinned Windows notification-area (system tray) icons
/// plus a compact chevron overflow flyout for unpinned background apps.
/// Completely hides itself when no third-party tray icons are active so the resting bar stays calm.
/// </summary>
public sealed class SystemTrayWidget : ITopBarWidget
{
    private readonly ISystemTrayHostService _trayHost;
    private readonly IBitmapIconCache _iconCache;
    private readonly ISettingsStore _settingsStore;

    private readonly StackPanel _rootPanel;
    private readonly StackPanel _pinnedStrip;
    private readonly Button _overflowButton;
    private TrayOverflowFlyout? _flyout;
    private bool _disposed;

    public string Id => "system-tray";
    public string DisplayName => "System Tray Icons";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 5;

    public SystemTrayWidget(
        ISystemTrayHostService trayHost,
        IBitmapIconCache iconCache,
        ISettingsStore settingsStore)
    {
        _trayHost = trayHost;
        _iconCache = iconCache;
        _settingsStore = settingsStore;

        _pinnedStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _overflowButton = new Button
        {
            Content = CoveIcons.Create(CoveIcons.ChevronUp, 11.5, "TextSecondaryBrush", strokeThickness: 1.7),
            Padding = new Thickness(6, 0, 6, 0),
            ToolTip = "Background tray icons · Click to open",
            Visibility = Visibility.Collapsed
        };
        _overflowButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _overflowButton.Click += (_, _) => ToggleOverflowFlyout();

        _rootPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _rootPanel.Children.Add(_overflowButton);
        _rootPanel.Children.Add(_pinnedStrip);
    }

    public object CreateView() => _rootPanel;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _trayHost.IconsChanged += OnIconsChanged;
        _settingsStore.SettingsChanged += OnSettingsChanged;
        _trayHost.Start();

        _rootPanel.Dispatcher.Invoke(RebuildBarIcons);
        return Task.CompletedTask;
    }

    private void OnIconsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _rootPanel.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            RebuildBarIcons();
            if (_flyout is { IsVisible: true } f)
                f.RefreshIcons();
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        if (_disposed) return;
        _rootPanel.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            if (settings.TopBar.EnableSystemTrayHost)
                _trayHost.Start();
            RebuildBarIcons();
            if (_flyout is { IsVisible: true } f)
                f.RefreshIcons();
        });
    }

    private void RebuildBarIcons()
    {
        _pinnedStrip.Children.Clear();

        var cur = _settingsStore.Current;
        if (!cur.TopBar.EnableSystemTrayHost || !cur.IsWidgetEnabled(Id))
        {
            _rootPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var all = _trayHost.GetIcons();
        if (all.Count == 0)
        {
            _rootPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var pinnedSet = new HashSet<string>(cur.TopBar.PinnedTrayIcons, StringComparer.OrdinalIgnoreCase);
        int pinnedCount = 0;
        int unpinnedCount = 0;

        foreach (var icon in all)
        {
            if (pinnedSet.Contains(icon.Key))
            {
                _pinnedStrip.Children.Add(BuildPinnedBarIcon(icon));
                pinnedCount++;
            }
            else
            {
                unpinnedCount++;
            }
        }

        _overflowButton.Visibility = unpinnedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        _overflowButton.ToolTip = unpinnedCount == 1
            ? "1 background app · Click to view or pin"
            : $"{unpinnedCount} background apps · Click to view or pin";
        _rootPanel.Visibility = (pinnedCount > 0 || unpinnedCount > 0) ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement BuildPinnedBarIcon(HostedTrayIcon icon)
    {
        var img = BuildTrayImage(icon, 15, _iconCache);
        var btn = new Button
        {
            Content = img,
            Padding = new Thickness(5, 0, 5, 0),
            ToolTip = $"{icon.Tooltip}\nShift+Right-click to unpin"
        };
        btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");

        btn.PreviewMouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var pt = btn.PointToScreen(e.GetPosition(btn));
            _trayHost.SendClick(icon, rightClick: false, doubleClick: e.ClickCount >= 2, (int)pt.X, (int)pt.Y);
        };
        btn.PreviewMouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                TogglePin(icon.Key);
                return;
            }
            var pt = btn.PointToScreen(e.GetPosition(btn));
            _trayHost.SendClick(icon, rightClick: true, doubleClick: false, (int)pt.X, (int)pt.Y);
        };

        return btn;
    }

    private void TogglePin(string iconKey)
    {
        var settings = _settingsStore.Current;
        int idx = settings.TopBar.PinnedTrayIcons.FindIndex(k => string.Equals(k, iconKey, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            settings.TopBar.PinnedTrayIcons.RemoveAt(idx);
        else
            settings.TopBar.PinnedTrayIcons.Add(iconKey);

        _settingsStore.Save(settings);
    }

    private void ToggleOverflowFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _trayHost.PruneDeadIcons();
        _flyout?.Close();
        var flyout = new TrayOverflowFlyout(_trayHost, _iconCache, _settingsStore, TogglePin);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_overflowButton, FlyoutAnchorAlignment.Right);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Right);
    }

    internal static UIElement BuildTrayImage(HostedTrayIcon icon, double size, IBitmapIconCache iconCache)
    {
        BitmapSource? bmp = BitmapHelper.FromBytes(icon.IconPngBytes, decodePixelWidth: 32);
        if (bmp is null && !string.IsNullOrWhiteSpace(icon.ExecutablePath))
            iconCache.TryGet(icon.ExecutablePath, icon.OwnerHwnd, decodePx: 32, out bmp);

        if (bmp is not null)
        {
            var img = new Image
            {
                Source = bmp,
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        return CoveIcons.Create(CoveIcons.LayoutGrid, size - 1, "TextSecondaryBrush");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _trayHost.IconsChanged -= OnIconsChanged;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class TrayOverflowFlyout : FluidFlyoutWindow
    {
        private readonly ISystemTrayHostService _trayHost;
        private readonly IBitmapIconCache _iconCache;
        private readonly ISettingsStore _settingsStore;
        private readonly Action<string> _togglePin;

        private readonly WrapPanel _iconsPanel;
        private readonly Border _pinModeBtn;
        private readonly TextBlock _pinModeLabel;
        private readonly TextBlock _hintText;
        private bool _pinMode;

        public TrayOverflowFlyout(
            ISystemTrayHostService trayHost,
            IBitmapIconCache iconCache,
            ISettingsStore settingsStore,
            Action<string> togglePin)
        {
            _trayHost = trayHost;
            _iconCache = iconCache;
            _settingsStore = settingsStore;
            _togglePin = togglePin;

            var root = new StackPanel { Width = 248 };

            // Header row: title + Pin Icons toggle
            var header = new Grid { Margin = new Thickness(2, 0, 2, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = "Background Apps",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            header.Children.Add(title);

            _pinModeLabel = new TextBlock
            {
                Text = "Pin icons",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _pinModeLabel.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            _pinModeLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            _pinModeBtn = new Border
            {
                Height = 22,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Child = _pinModeLabel
            };
            _pinModeBtn.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            _pinModeBtn.SetResourceReference(Border.BorderBrushProperty, "DividerBrush");
            _pinModeBtn.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _pinMode = !_pinMode;
                UpdatePinModeChrome();
                RefreshIcons();
            };
            Grid.SetColumn(_pinModeBtn, 1);
            header.Children.Add(_pinModeBtn);
            root.Children.Add(header);

            _iconsPanel = new WrapPanel { Orientation = Orientation.Horizontal };
            root.Children.Add(_iconsPanel);

            _hintText = new TextBlock
            {
                Text = "Left-click to open · Right-click for app menu",
                FontSize = 10,
                Margin = new Thickness(2, 8, 2, 0)
            };
            _hintText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
            _hintText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            root.Children.Add(_hintText);

            SetFlyoutContent(root, padding: new Thickness(10));
            RefreshIcons();
        }

        private void UpdatePinModeChrome()
        {
            _pinModeLabel.Text = _pinMode ? "Done" : "Pin icons";
            _pinModeLabel.SetResourceReference(TextBlock.ForegroundProperty, _pinMode ? "AccentForegroundBrush" : "TextSecondaryBrush");
            _pinModeBtn.SetResourceReference(Border.BackgroundProperty, _pinMode ? "AccentBrush" : "SubtleControlFill");
            _pinModeBtn.SetResourceReference(Border.BorderBrushProperty, _pinMode ? "AccentBrush" : "DividerBrush");
            _hintText.Text = _pinMode
                ? "Click any icon to pin or unpin it on the top bar"
                : "Left-click to open · Right-click for app menu";
        }

        public void RefreshIcons()
        {
            _iconsPanel.Children.Clear();
            var icons = _trayHost.GetIcons();
            var pinned = new HashSet<string>(_settingsStore.Current.TopBar.PinnedTrayIcons, StringComparer.OrdinalIgnoreCase);

            if (icons.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "No background tray icons active",
                    FontSize = 11.5,
                    Margin = new Thickness(2, 6, 2, 4)
                };
                empty.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                _iconsPanel.Children.Add(empty);
                return;
            }

            foreach (var icon in icons)
            {
                bool isPinned = pinned.Contains(icon.Key);
                var tile = new Border
                {
                    Width = 36,
                    Height = 36,
                    Margin = new Thickness(2),
                    CornerRadius = new CornerRadius(7),
                    BorderThickness = new Thickness(1),
                    Cursor = Cursors.Hand,
                    ToolTip = isPinned ? $"{icon.Tooltip} (Pinned)" : icon.Tooltip,
                    Child = BuildTrayImage(icon, 18, _iconCache)
                };

                tile.SetResourceReference(Border.BackgroundProperty, isPinned && _pinMode ? "AccentSoftFill" : "SubtleControlFill");
                tile.SetResourceReference(Border.BorderBrushProperty, isPinned && _pinMode ? "AccentBrush" : "DividerBrush");

                tile.MouseEnter += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, "HoverPillFill");
                tile.MouseLeave += (_, _) => tile.SetResourceReference(Border.BackgroundProperty, isPinned && _pinMode ? "AccentSoftFill" : "SubtleControlFill");

                tile.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (_pinMode)
                    {
                        _togglePin(icon.Key);
                        RefreshIcons();
                        return;
                    }
                    var pt = tile.PointToScreen(e.GetPosition(tile));
                    AnimateClose();
                    _trayHost.SendClick(icon, rightClick: false, doubleClick: e.ClickCount >= 2, (int)pt.X, (int)pt.Y);
                };

                tile.MouseRightButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || _pinMode)
                    {
                        _togglePin(icon.Key);
                        RefreshIcons();
                        return;
                    }
                    var pt = tile.PointToScreen(e.GetPosition(tile));
                    AnimateClose();
                    _trayHost.SendClick(icon, rightClick: true, doubleClick: false, (int)pt.X, (int)pt.Y);
                };

                _iconsPanel.Children.Add(tile);
            }
        }
    }
}
