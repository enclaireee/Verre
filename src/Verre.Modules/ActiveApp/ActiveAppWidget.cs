using System.Windows;
using System.Windows.Controls;
using Verre.Core.Contracts;
using Verre.DesignSystem.Controls;

namespace Verre.Modules.ActiveApp;

/// <summary>
/// Quiet active application label in the Left zone (macOS-style bold app name).
/// Click reveals genuine Windows-native power actions: Pin Always on Top, Mute App, Minimize, Close.
/// </summary>
public sealed class ActiveAppWidget : ITopBarWidget
{
    private readonly IForegroundWindowService _foreground;
    private readonly IAudioMixerService _audio;

    private Button? _button;
    private TextBlock? _appNameText;
    private TextBlock? _pinIndicator;
    private ActiveAppFlyout? _flyout;

    public string Id => "active-app";
    public string DisplayName => "Active App Context";
    public TopBarZone Zone => TopBarZone.Left;
    public int Order => 10;

    public ActiveAppWidget(IForegroundWindowService foreground, IAudioMixerService audio)
    {
        _foreground = foreground;
        _audio = audio;
    }

    public object CreateView()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        _appNameText = new TextBlock
        {
            Text = _foreground.Current.AppName,
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 180,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _appNameText.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        _appNameText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        _pinIndicator = new TextBlock
        {
            Text = "\uE718", // Pin glyph
            FontSize = 10,
            Margin = new Thickness(5, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _pinIndicator.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        _pinIndicator.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        panel.Children.Add(_appNameText);
        panel.Children.Add(_pinIndicator);

        _button = new Button
        {
            Content = panel,
            Padding = new Thickness(8, 3, 8, 3),
            ToolTip = "Active window actions"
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
        if (_appNameText is null || _pinIndicator is null) return;
        _appNameText.Text = string.IsNullOrWhiteSpace(snap.AppName) ? "Desktop" : snap.AppName;
        _pinIndicator.Visibility = snap.IsAlwaysOnTop ? Visibility.Visible : Visibility.Collapsed;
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
        _flyout = new ActiveAppFlyout(_foreground.Current, _foreground, _audio);
        var screenPt = _button.PointToScreen(new Point(_button.ActualWidth / 2.0, _button.ActualHeight));
        var source = PresentationSource.FromVisual(_button);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        _flyout.ShowAnchoredBelow(screenPt.X * dpiX, (screenPt.Y * dpiY) + 4);
    }

    private bool _disposed;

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
        public ActiveAppFlyout(ActiveAppSnapshot snap, IForegroundWindowService foreground, IAudioMixerService audio)
        {
            var stack = new StackPanel { Width = 216 };

            var header = new TextBlock
            {
                Text = snap.AppName,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                Margin = new Thickness(10, 4, 10, 2),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            stack.Children.Add(header);

            if (!string.IsNullOrWhiteSpace(snap.WindowTitle) && !string.Equals(snap.WindowTitle, snap.AppName, StringComparison.OrdinalIgnoreCase))
            {
                var sub = new TextBlock
                {
                    Text = snap.WindowTitle,
                    FontSize = 11,
                    Margin = new Thickness(10, 0, 10, 6),
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(sub);
            }

            var div = new Border { Height = 1, Margin = new Thickness(8, 2, 8, 4) };
            div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            stack.Children.Add(div);

            stack.Children.Add(MakeAction(
                "\uE718",
                snap.IsAlwaysOnTop ? "Unpin from Top" : "Pin Always on Top",
                () => { foreground.ToggleAlwaysOnTop(snap.WindowHandle); AnimateClose(); }));

            bool isMuted = audio.IsProcessMuted(snap.ProcessId);
            stack.Children.Add(MakeAction(
                isMuted ? "\uE767" : "\uE74F",
                isMuted ? "Unmute App Audio" : "Mute App Audio",
                () => { audio.ToggleProcessMute(snap.ProcessId); AnimateClose(); }));

            stack.Children.Add(MakeAction(
                "\uE921",
                "Minimize",
                () => { foreground.MinimizeWindow(snap.WindowHandle); AnimateClose(); }));

            stack.Children.Add(MakeAction(
                "\uE8BB",
                "Close Window",
                () => { foreground.CloseWindow(snap.WindowHandle); AnimateClose(); },
                danger: true));

            SetFlyoutContent(stack, new CornerRadius(14), new Thickness(6));
        }

        private static Button MakeAction(string glyph, string text, Action click, bool danger = false)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var icon = new TextBlock { Text = glyph, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            icon.SetResourceReference(TextBlock.ForegroundProperty, danger ? "StateDangerBrush" : "TextSecondaryBrush");

            var lbl = new TextBlock { Text = text, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, danger ? "StateDangerBrush" : "TextPrimaryBrush");
            Grid.SetColumn(lbl, 1);

            grid.Children.Add(icon);
            grid.Children.Add(lbl);

            var btn = new Button { Content = grid };
            btn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            btn.Click += (_, _) => click();
            return btn;
        }
    }
}
