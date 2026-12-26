using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.DesignSystem.Controls;

namespace Cove.Modules.AiUsage;

/// <summary>
/// Opt-in Top-Bar right-zone widget showing quiet miniature usage rings per tracked AI plan.
/// Quiet monochrome while plenty remains; turns warm amber (&lt;25%) or danger (&lt;10%) when running low.
/// Completely hidden (0% CPU) unless explicitly enabled in Settings.
/// </summary>
public sealed class AiUsageWidget : ITopBarWidget
{
    private readonly IAiUsageService _aiUsage;
    private readonly ISettingsStore _settingsStore;

    private readonly Button _triggerButton;
    private readonly StackPanel _ringsStrip;
    private AiUsageFlyout? _flyout;
    private bool _disposed;

    public string Id => "ai-usage";
    public string DisplayName => "AI Plan Limits Ring";
    public TopBarZone Zone => TopBarZone.Right;
    public int Order => 3;

    public AiUsageWidget(IAiUsageService aiUsage, ISettingsStore settingsStore)
    {
        _aiUsage = aiUsage;
        _settingsStore = settingsStore;

        _ringsStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _triggerButton = new Button
        {
            Content = _ringsStrip,
            Padding = new Thickness(7, 0, 7, 0),
            ToolTip = "AI Plan Limits · Click for details",
            Visibility = Visibility.Collapsed
        };
        _triggerButton.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
        _triggerButton.Click += (_, _) => ToggleFlyout();
    }

    public object CreateView() => _triggerButton;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _aiUsage.Updated += OnUsageUpdated;
        _settingsStore.SettingsChanged += OnSettingsChanged;

        _triggerButton.Dispatcher.Invoke(RebuildRings);
        if (IsWidgetEnabled(_settingsStore.Current))
            _ = _aiUsage.RefreshAsync(cancellationToken);

        return Task.CompletedTask;
    }

    private bool IsWidgetEnabled(ShellSettings s) =>
        s.AiUsage.Enabled || s.IsWidgetEnabled(Id);

    private void OnUsageUpdated(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            RebuildRings();
            if (_flyout is { IsVisible: true } f)
                f.RefreshContent();
        });
    }

    private void OnSettingsChanged(object? sender, ShellSettings settings)
    {
        if (_disposed) return;
        _triggerButton.Dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            RebuildRings();
            if (_flyout is { IsVisible: true } f)
                f.RefreshContent();
        });
    }

    private void RebuildRings()
    {
        _ringsStrip.Children.Clear();
        var cur = _settingsStore.Current;
        if (!IsWidgetEnabled(cur))
        {
            _triggerButton.Visibility = Visibility.Collapsed;
            return;
        }

        _triggerButton.Visibility = Visibility.Visible;
        var accounts = _aiUsage.Accounts;

        if (accounts.Count == 0)
        {
            // Quiet single empty ring when enabled but no local JSON files detected yet
            _ringsStrip.Children.Add(BuildMiniRing(100.0, "TextMutedBrush"));
            _triggerButton.ToolTip = "AI Plan Limits · Click to connect a local JSON source";
            return;
        }

        foreach (var acc in accounts.Take(4))
        {
            double rem = acc.LowestRemainingPercent;
            string brushKey = rem <= 10.0 ? "StateDangerBrush"
                : rem <= 25.0 ? "StateWarningBrush"
                : "TextPrimaryBrush";

            var ring = BuildMiniRing(cur.AiUsage.ShowUsedInsteadOfRemaining ? (100.0 - rem) : rem, brushKey);
            if (_ringsStrip.Children.Count > 0)
                ring.Margin = new Thickness(5, 0, 0, 0);
            _ringsStrip.Children.Add(ring);
        }

        _triggerButton.ToolTip = string.Join(" · ", accounts.Select(a => $"{a.Name}: {Math.Round(a.LowestRemainingPercent)}% left"));
    }

    private static FrameworkElement BuildMiniRing(double fillPercent, string strokeBrushKey)
    {
        const double size = 13.0;
        const double stroke = 1.8;
        double radius = (size - stroke) / 2.0;
        double cx = size / 2.0;
        double cy = size / 2.0;

        var track = new Ellipse
        {
            Width = size,
            Height = size,
            StrokeThickness = stroke,
            Opacity = 0.25
        };
        track.SetResourceReference(Shape.StrokeProperty, "TextSecondaryBrush");

        var grid = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(track);

        double frac = Math.Clamp(fillPercent / 100.0, 0.0, 1.0);
        if (frac >= 0.99)
        {
            var full = new Ellipse { Width = size, Height = size, StrokeThickness = stroke };
            full.SetResourceReference(Shape.StrokeProperty, strokeBrushKey);
            grid.Children.Add(full);
        }
        else if (frac > 0.02)
        {
            double angle = frac * 2.0 * Math.PI;
            double startX = cx;
            double startY = cy - radius;
            double endX = cx + (radius * Math.Sin(angle));
            double endY = cy - (radius * Math.Cos(angle));
            bool largeArc = frac > 0.5;

            var fig = new PathFigure { StartPoint = new Point(startX, startY), IsClosed = false };
            fig.Segments.Add(new ArcSegment(
                new Point(endX, endY),
                new Size(radius, radius),
                0,
                largeArc,
                SweepDirection.Clockwise,
                isStroked: true));

            var geom = new PathGeometry();
            geom.Figures.Add(fig);

            var arc = new System.Windows.Shapes.Path
            {
                Data = geom,
                StrokeThickness = stroke,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            arc.SetResourceReference(Shape.StrokeProperty, strokeBrushKey);
            grid.Children.Add(arc);
        }

        return grid;
    }

    private void ToggleFlyout()
    {
        if (_flyout is { IsVisible: true })
        {
            _flyout.AnimateClose();
            return;
        }

        _flyout?.Close();
        var flyout = new AiUsageFlyout(_aiUsage, _settingsStore);
        flyout.Closed += (_, _) => { if (ReferenceEquals(_flyout, flyout)) _flyout = null; };
        _flyout = flyout;

        var (anchorX, bottomY) = FluidFlyoutWindow.GetAnchorPoint(_triggerButton, FlyoutAnchorAlignment.Right);
        flyout.ShowAnchoredBelow(anchorX, bottomY, FlyoutAnchorAlignment.Right);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _aiUsage.Updated -= OnUsageUpdated;
        _settingsStore.SettingsChanged -= OnSettingsChanged;
        if (_flyout is { } f && !f.Dispatcher.HasShutdownStarted && !f.Dispatcher.HasShutdownFinished)
        {
            try { f.Dispatcher.Invoke(() => { if (f.IsLoaded) f.Close(); }); } catch { }
        }
        _flyout = null;
    }

    private sealed class AiUsageFlyout : FluidFlyoutWindow
    {
        private readonly IAiUsageService _aiUsage;
        private readonly ISettingsStore _settingsStore;
        private readonly StackPanel _accountsPanel;

        public AiUsageFlyout(IAiUsageService aiUsage, ISettingsStore settingsStore)
        {
            _aiUsage = aiUsage;
            _settingsStore = settingsStore;

            var root = new StackPanel { Width = 304 };

            var header = new Grid { Margin = new Thickness(2, 0, 2, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = "AI Plan Limits",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            header.Children.Add(title);

            var refreshBtn = new Button
            {
                Content = CoveIcons.Create(CoveIcons.Refresh, 12, "TextSecondaryBrush"),
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                ToolTip = "Refresh limits now"
            };
            refreshBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidBarButtonStyle");
            refreshBtn.Click += (_, _) => _ = _aiUsage.RefreshAsync();
            Grid.SetColumn(refreshBtn, 1);
            header.Children.Add(refreshBtn);
            root.Children.Add(header);

            _accountsPanel = new StackPanel();
            root.Children.Add(_accountsPanel);

            root.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 10));

            var openFolderBtn = new Button
            {
                Content = "Open ai-usage JSON folder…",
                FontSize = 11.5,
                Padding = new Thickness(8, 6, 8, 6),
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            openFolderBtn.SetResourceReference(FrameworkElement.StyleProperty, "LiquidRowButtonStyle");
            openFolderBtn.SetResourceReference(Control.BackgroundProperty, "SubtleControlFill");
            openFolderBtn.Click += (_, _) =>
            {
                try
                {
                    Directory.CreateDirectory(_aiUsage.LocalDropDirectory);
                    using var _ = Process.Start(new ProcessStartInfo(_aiUsage.LocalDropDirectory) { UseShellExecute = true });
                }
                catch { }
                AnimateClose();
            };
            root.Children.Add(openFolderBtn);

            SetFlyoutContent(root, padding: new Thickness(12));
            RefreshContent();
        }

        public void RefreshContent()
        {
            _accountsPanel.Children.Clear();
            var accounts = _aiUsage.Accounts;
            bool showUsed = _settingsStore.Current.AiUsage.ShowUsedInsteadOfRemaining;

            if (accounts.Count == 0)
            {
                var empty = new TextBlock
                {
                    Text = "No local usage files found yet.\nDrop a JSON file into %APPDATA%\\Cove\\ai-usage or add a file/URL under \"aiUsage.customSources\" in settings.json.",
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(2, 4, 2, 4)
                };
                empty.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                empty.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                _accountsPanel.Children.Add(empty);
                return;
            }

            for (int a = 0; a < accounts.Count; a++)
            {
                if (a > 0)
                    _accountsPanel.Children.Add(CoveUiChrome.MakeHairlineDivider(verticalMargin: 8));

                var acc = accounts[a];
                var accTitle = new TextBlock
                {
                    Text = acc.Name,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(2, 0, 2, 6)
                };
                accTitle.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
                accTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                _accountsPanel.Children.Add(accTitle);

                foreach (var w in acc.Windows)
                {
                    double displayPct = showUsed ? w.UsedPercent : w.RemainingPercent;
                    string barBrush = w.RemainingPercent <= 10.0 ? "StateDangerBrush"
                        : (w.RemainingPercent <= 25.0 || w.IsOverPace) ? "StateWarningBrush"
                        : "AccentBrush";

                    var rowHdr = new Grid { Margin = new Thickness(2, 2, 2, 3) };
                    var lbl = new TextBlock { Text = w.Label, FontSize = 11 };
                    lbl.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

                    string valStr = w.DetailValue is not null
                        ? $"{w.DetailValue} ({Math.Round(displayPct)}%)"
                        : $"{Math.Round(displayPct)}% {(showUsed ? "used" : "left")}";
                    var val = new TextBlock { Text = valStr, FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
                    val.SetResourceReference(TextBlock.ForegroundProperty, barBrush);
                    Typography.SetNumeralAlignment(val, FontNumeralAlignment.Tabular);

                    rowHdr.Children.Add(lbl);
                    rowHdr.Children.Add(val);
                    _accountsPanel.Children.Add(rowHdr);

                    var fill = new Border
                    {
                        Height = 4,
                        Width = Math.Max(4, Math.Round(276.0 * Math.Clamp(displayPct / 100.0, 0.0, 1.0))),
                        CornerRadius = new CornerRadius(2),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    fill.SetResourceReference(Border.BackgroundProperty, barBrush);

                    var track = new Border
                    {
                        Height = 4,
                        CornerRadius = new CornerRadius(2),
                        Margin = new Thickness(2, 0, 2, 4),
                        Child = fill
                    };
                    track.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
                    _accountsPanel.Children.Add(track);

                    if (!string.IsNullOrWhiteSpace(w.PaceSummary))
                    {
                        var pace = new TextBlock
                        {
                            Text = w.PaceSummary,
                            FontSize = 10,
                            Margin = new Thickness(2, 0, 2, 4)
                        };
                        pace.SetResourceReference(TextBlock.ForegroundProperty, w.IsOverPace ? "StateWarningBrush" : "TextMutedBrush");
                        _accountsPanel.Children.Add(pace);
                    }
                }
            }
        }
    }
}
