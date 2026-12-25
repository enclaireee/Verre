using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.ActiveApp;

/// <summary>
/// macOS-style active application cluster in the Left zone: crisp 14px app icon + SemiBold app name.
/// Click opens a genuine Windows power-user flyout: Window Snapping (Left/Center/Max/Right),
/// Move to Workspace, Pin Always on Top, Mute App Audio, Open File Location, Minimize, and Close.
/// </summary>
public sealed class ActiveAppWidget : ITopBarWidget
{
    private readonly IForegroundWindowService _foreground;
    private readonly IAudioMixerService _audio;
    private readonly IWorkspaceService _workspaces;
    private readonly IBitmapIconCache _iconCache;

    private Button? _button;
    private Image? _appIcon;
    private TextBlock? _appNameText;
    private Border? _pinIndicator;
    private ActiveAppFlyout? _flyout;
    private string? _lastIconPath;
    private long _iconGen;
    private bool _disposed;

    public string Id => "active-app";
    public string DisplayName => "Active App Context";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 10;

    public ActiveAppWidget(
        IForegroundWindowService foreground,
        IAudioMixerService audio,
        IWorkspaceService workspaces,
        IBitmapIconCache iconCache)
    {
        _foreground = foreground;
        _audio = audio;
        _workspaces = workspaces;
        _iconCache = iconCache;
    }

    public object CreateView()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _appIcon = new Image
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(_appIcon, BitmapScalingMode.HighQuality);

        _appNameText = new TextBlock
        {
            Text = _foreground.Current.AppName,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 172,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _appNameText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _appNameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _pinIndicator = new Border
        {
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = CoveIcons.Create(CoveIcons.Pin, 10.5, "AccentBrush")
        };

        panel.Children.Add(_appIcon);
        panel.Children.Add(_appNameText);
        panel.Children.Add(_pinIndicator);

        _button = new Button
        {
            Content = panel,
            Padding = new Thickness(8, 0, 8, 0),
            ToolTip = "Active window actions & snapping"
        };
        _button.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _button.Click += (_, _) => ToggleFlyout();

        return _button;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _foreground.ForegroundChanged += OnForegroundChanged;
        _foreground.Start();
        UpdateUi(_foreground.Current);
        return Task.CompletedTask;
    }

    private void OnForegroundChanged(object? sender, ActiveAppSnapshot snapshot)
    {
        _button?.Dispatcher.BeginInvoke(() => UpdateUi(snapshot));
    }

    private void UpdateUi(ActiveAppSnapshot snap)
    {
        if (_appNameText is null || _pinIndicator is null || _appIcon is null) return;
        _appNameText.Text = string.IsNullOrWhiteSpace(snap.AppName) ? "Desktop" : snap.AppName;
        _pinIndicator.Visibility = snap.IsAlwaysOnTop ? Visibility.Visible : Visibility.Collapsed;

        if (!string.Equals(snap.ExecutablePath, _lastIconPath, StringComparison.OrdinalIgnoreCase))
        {
            _lastIconPath = snap.ExecutablePath;
            long gen = Interlocked.Increment(ref _iconGen);
            if (!snap.IsDesktopOrShell && !string.IsNullOrWhiteSpace(snap.ExecutablePath))
            {
                if (_iconCache.TryGet(snap.ExecutablePath, 0, decodePx: 32, out var cached))
                {
                    _appIcon.Source = cached;
                    _appIcon.Visibility = cached is not null ? Visibility.Visible : Visibility.Collapsed;
                }
                else
                {
                    _appIcon.Source = null;
                    _appIcon.Visibility = Visibility.Collapsed;
                    string path = snap.ExecutablePath;
                    _ = _iconCache.GetOrLoadAsync(path, 0, decodePx: 32).ContinueWith(t =>
                    {
                        if (_disposed || Volatile.Read(ref _iconGen) != gen) return;
                        var loaded = t.Status == TaskStatus.RanToCompletion ? t.Result : null;
                        _button?.Dispatcher.BeginInvoke(() =>
                        {
                            if (_disposed || Volatile.Read(ref _iconGen) != gen || _appIcon is null) return;
                            _appIcon.Source = loaded;
                            _appIcon.Visibility = loaded is not null ? Visibility.Visible : Visibility.Collapsed;
                        });
                    }, TaskScheduler.Default);
                }
            }
            else
            {
                _appIcon.Source = null;
                _appIcon.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ToggleFlyout()
    {
        if (_button is null || _foreground.Current.IsDesktopOrShell) return;

        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        var flyout = new ActiveAppFlyout(_foreground.Current, _foreground, _audio, _workspaces);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;
        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_button, FlyoutAnchorAlignment.Left);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Left);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _foreground.ForegroundChanged -= OnForegroundChanged;
        if (_flyout is { } flyout && !flyout.Dispatcher.HasShutdownStarted && !flyout.Dispatcher.HasShutdownFinished)
        {
            try { flyout.Dispatcher.Invoke(() => { if (flyout.IsLoaded) flyout.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class ActiveAppFlyout : FluidFlyoutWindow
    {
        public ActiveAppFlyout(
            ActiveAppSnapshot snap,
            IForegroundWindowService foreground,
            IAudioMixerService audio,
            IWorkspaceService workspaces)
        {
            var stack = new StackPanel { Width = 248 };

            var header = new TextBlock
            {
                Text = snap.AppName,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
                Margin = new Thickness(8, 2, 8, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            header.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            stack.Children.Add(header);

            if (!string.IsNullOrWhiteSpace(snap.WindowTitle) && !string.Equals(snap.WindowTitle, snap.AppName, StringComparison.OrdinalIgnoreCase))
            {
                var sub = new TextBlock
                {
                    Text = snap.WindowTitle,
                    FontSize = 11,
                    Margin = new Thickness(8, 0, 8, 8),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(sub);
            }

            // 1-Click Window Snap Bar (Left / Center / Maximize / Right)
            var snapGrid = new Grid { Margin = new Thickness(4, 2, 4, 8) };
            (string Icon, string Tip, WindowSnapDirection Dir)[] snaps =
            [
                (CoveIcons.SnapLeft, "Snap Left Half", WindowSnapDirection.Left),
                (CoveIcons.Maximize, "Maximize", WindowSnapDirection.Maximize),
                (CoveIcons.Crop, "Center Window", WindowSnapDirection.Center),
                (CoveIcons.SnapRight, "Snap Right Half", WindowSnapDirection.Right)
            ];
            for (int i = 0; i < snaps.Length; i++)
            {
                if (i > 0) snapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
                snapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var item = snaps[i];
                var b = new Button
                {
                    Content = CoveIcons.Create(item.Icon, 13, "TextPrimaryBrush"),
                    Padding = new Thickness(0, 6, 0, 6),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    ToolTip = item.Tip
                };
                b.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
                b.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
                b.Click += (_, _) =>
                {
                    AnimateClose();
                    workspaces.ActivateWindow(snap.WindowHandle);
                    workspaces.SnapForegroundWindow(item.Dir);
                };
                Grid.SetColumn(b, i * 2);
                snapGrid.Children.Add(b);
            }
            stack.Children.Add(snapGrid);

            // Quick Move to Workspace 1..5
            var wsRow = new Grid { Margin = new Thickness(4, 0, 4, 6) };
            wsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            wsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var wsLbl = new TextBlock { Text = "Move to", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0) };
            wsLbl.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            wsRow.Children.Add(wsLbl);

            var wsBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            int curWs = workspaces.GetWorkspaceForWindow(snap.WindowHandle) ?? workspaces.ActiveWorkspace;
            for (int i = 1; i <= 5; i++)
            {
                int targetWs = i;
                var wb = new Button
                {
                    Content = targetWs.ToString(),
                    Width = 24,
                    Height = 22,
                    MinHeight = 22,
                    FontSize = 11,
                    FontWeight = targetWs == curWs ? FontWeights.SemiBold : FontWeights.Normal,
                    Padding = new Thickness(0),
                    Margin = new Thickness(4, 0, 0, 0),
                    HorizontalContentAlignment = HorizontalAlignment.Center
                };
                wb.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
                if (targetWs == curWs)
                {
                    wb.SetResourceReference(Control.BackgroundProperty, "AccentBrush");
                    wb.SetResourceReference(Control.ForegroundProperty, "AccentForegroundBrush");
                }
                else
                {
                    wb.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
                }
                wb.Click += (_, _) =>
                {
                    workspaces.MoveWindowToWorkspace(snap.WindowHandle, targetWs, follow: false);
                    AnimateClose();
                };
                wsBtns.Children.Add(wb);
            }
            Grid.SetColumn(wsBtns, 1);
            wsRow.Children.Add(wsBtns);
            stack.Children.Add(wsRow);

            stack.Children.Add(MakeDivider());

            stack.Children.Add(MakeAction(
                CoveIcons.Pin,
                snap.IsAlwaysOnTop ? "Unpin from Top" : "Pin Always on Top",
                () => { foreground.ToggleAlwaysOnTop(snap.WindowHandle); AnimateClose(); }));

            bool isMuted = audio.IsProcessMuted(snap.ProcessId);
            stack.Children.Add(MakeAction(
                isMuted ? CoveIcons.SpeakerHigh : CoveIcons.SpeakerMute,
                isMuted ? "Unmute App Audio" : "Mute App Audio",
                () => { audio.ToggleProcessMute(snap.ProcessId); AnimateClose(); }));

            if (!string.IsNullOrWhiteSpace(snap.ExecutablePath) && File.Exists(snap.ExecutablePath))
            {
                stack.Children.Add(MakeAction(
                    CoveIcons.Folder,
                    "Reveal App Folder",
                    () =>
                    {
                        try { using var _ = Process.Start("explorer.exe", $"/select,\"{snap.ExecutablePath}\""); } catch { }
                        AnimateClose();
                    }));
            }

            stack.Children.Add(MakeAction(
                CoveIcons.Minimize,
                "Minimize",
                () => { foreground.MinimizeWindow(snap.WindowHandle); AnimateClose(); }));

            stack.Children.Add(MakeAction(
                CoveIcons.Close,
                "Close Window",
                () => { foreground.CloseWindow(snap.WindowHandle); AnimateClose(); },
                danger: true));

            SetFlyoutContent(stack, padding: new Thickness(8));
        }

        private static Button MakeAction(string iconPath, string text, Action click, bool danger = false)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = CoveIcons.Create(iconPath, 13, danger ? "StateDangerBrush" : "TextSecondaryBrush")
            };
            var lbl = new TextBlock { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, danger ? "StateDangerBrush" : "TextPrimaryBrush");
            Grid.SetColumn(lbl, 1);

            grid.Children.Add(icon);
            grid.Children.Add(lbl);

            var btn = new Button { Content = grid, Padding = new Thickness(8, 6, 8, 6), HorizontalContentAlignment = HorizontalAlignment.Stretch };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.Click += (_, _) => click();
            return btn;
        }

        private static Border MakeDivider() => CoveUiChrome.MakeHairlineDivider(verticalMargin: 4, horizontalMargin: 8);
    }
}
