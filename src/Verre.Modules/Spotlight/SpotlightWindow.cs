using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Verre.Core.Config;
using Verre.Core.Contracts;
using Verre.Core.Physics;
using Verre.DesignSystem.Controls;
using Verre.DesignSystem.Motion;

namespace Verre.Modules.Spotlight;

/// <summary>
/// Pre-warmed (&lt;15ms open) Tahoe Liquid Rim Spotlight launcher replacing Flow Launcher.
/// Compact 640px search bar that expands smoothly on keystroke, with automatic right-hand
/// Contextual Preview Pane (color swatches, images, text excerpts, file metadata) and
/// Raycast-style Action Panel (Ctrl+K / Tab).
/// </summary>
public sealed class SpotlightWindow : AcrylicGlassWindow, IDisposable
{
    private const double CompactWidth = 640;
    private const double ExpandedWidth = 930;
    private const double SearchBarHeight = 56;
    private const double RowHeight = 46;
    private const double FooterHeight = 32;

    private readonly SpotlightSearchCoordinator _coordinator;
    private readonly IIconProvider _icons;
    private readonly ISettingsStore _settingsStore;

    private readonly SpringHost _springHost = new();
    private readonly DampedSpring _openSpring = new(0, SpringConfig.SpotlightOpen);
    private readonly DampedSpring _widthSpring = new(CompactWidth, SpringConfig.SelectionGlide);
    private readonly DampedSpring _selectionYSpring = new(0, SpringConfig.SelectionGlide);
    private readonly DampedSpring _actionPanelSpring = new(0, SpringConfig.FlyoutOpen);
    private readonly TranslateTransform _selectionPillTransform = new(0, 0);
    private readonly TranslateTransform _actionPanelTransform = new(0, 10);

    private readonly TextBox _queryBox;
    private readonly TextBlock _placeholderText;
    private readonly TextBlock _scopePillText;
    private readonly Border _scopePill;
    private readonly Border _resultsDivider;
    private readonly Grid _bodyGrid;
    private readonly ColumnDefinition _previewColumn;
    private readonly Border _selectionPill;
    private readonly StackPanel _resultsPanel;
    private readonly Border _previewDivider;
    private readonly ScrollViewer _previewScroller;
    private readonly StackPanel _previewContent;
    private readonly Border _footerDivider;
    private readonly TextBlock _footerStatus;
    private readonly StackPanel _footerHints;
    private readonly Border _actionPanelOverlay;
    private readonly StackPanel _actionListPanel;

    private IReadOnlyList<SpotlightResult> _results = Array.Empty<SpotlightResult>();
    private IReadOnlyList<SpotlightAction> _activeActions = Array.Empty<SpotlightAction>();
    private int _selectedIndex;
    private int _selectedActionIndex;
    private bool _isActionPanelOpen;
    private bool _isOpen;
    private bool _prewarmed;
    private CancellationTokenSource? _queryCts;

    public SpotlightWindow(
        SpotlightSearchCoordinator coordinator,
        IIconProvider icons,
        ISettingsStore settingsStore)
    {
        _coordinator = coordinator;
        _icons = icons;
        _settingsStore = settingsStore;

        ApplyNoActivateStyle = false;
        DarkAcrylicAlpha = 220;
        LightAcrylicAlpha = 234;
        GlassCornerRadius = new CornerRadius(8);
        Opacity = 0;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(SearchBarHeight) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // divider
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // results + preview
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer divider
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // footer

        // 1. Search Input Row
        var searchRow = new Grid { Margin = new Thickness(16, 0, 14, 0) };
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var searchIcon = new TextBlock
        {
            Text = "\uE721", // Search glyph
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        searchIcon.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
        searchIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        var inputHost = new Grid { VerticalAlignment = VerticalAlignment.Center };

        _placeholderText = new TextBlock
        {
            Text = "Search apps, Everything files, math, > shell, kill, cb, !yt…",
            FontSize = 16.5,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Opacity = 0.6
        };
        _placeholderText.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        _placeholderText.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _queryBox = new TextBox
        {
            FontSize = 17,
            FontWeight = FontWeights.Normal,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0)
        };
        _queryBox.SetResourceReference(TextBox.FontFamilyProperty, "FontDisplay");
        _queryBox.SetResourceReference(TextBox.ForegroundProperty, "TextPrimaryBrush");
        _queryBox.SetResourceReference(TextBox.CaretBrushProperty, "AccentBrush");
        _queryBox.TextChanged += OnQueryTextChanged;

        inputHost.Children.Add(_placeholderText);
        inputHost.Children.Add(_queryBox);
        Grid.SetColumn(inputHost, 1);

        _scopePillText = new TextBlock
        {
            Text = "Spotlight",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold
        };
        _scopePillText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

        _scopePill = new Border
        {
            Padding = new Thickness(8, 3, 8, 3),
            CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
            Child = _scopePillText
        };
        _scopePill.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
        Grid.SetColumn(_scopePill, 2);

        searchRow.Children.Add(searchIcon);
        searchRow.Children.Add(inputHost);
        searchRow.Children.Add(_scopePill);
        rootGrid.Children.Add(searchRow);

        // 2. Results Divider
        _resultsDivider = new Border { Height = 1, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };
        _resultsDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(_resultsDivider, 1);
        rootGrid.Children.Add(_resultsDivider);

        // 3. Body Grid: Results list (left) + Contextual Preview Pane (right)
        _bodyGrid = new Grid { Visibility = Visibility.Collapsed };
        _bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _previewColumn = new ColumnDefinition { Width = new GridLength(0) };
        _bodyGrid.ColumnDefinitions.Add(_previewColumn);

        // 120Hz gliding Tahoe Liquid Rim selection capsule behind result rows
        _selectionPill = new Border
        {
            Height = RowHeight - 2,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(8, 7, 8, 0),
            IsHitTestVisible = false,
            RenderTransform = _selectionPillTransform,
            Visibility = Visibility.Collapsed
        };
        _selectionPill.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
        _selectionPill.SetResourceReference(Border.BorderBrushProperty, "AccentBorderBrush");

        _resultsPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 6) };
        var resultsLayer = new Grid();
        resultsLayer.Children.Add(_selectionPill);
        resultsLayer.Children.Add(_resultsPanel);
        _bodyGrid.Children.Add(resultsLayer);

        _previewDivider = new Border { Width = 1, Margin = new Thickness(0, 10, 0, 10), Visibility = Visibility.Collapsed };
        _previewDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetColumn(_previewDivider, 1);
        _bodyGrid.Children.Add(_previewDivider);

        _previewContent = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
        _previewScroller = new ScrollViewer
        {
            Content = _previewContent,
            Visibility = Visibility.Collapsed,
            MaxHeight = 390
        };
        _previewScroller.SetResourceReference(FrameworkElement.StyleProperty, "LiquidThinScrollViewer");
        Grid.SetColumn(_previewScroller, 2);
        _bodyGrid.Children.Add(_previewScroller);

        // Action Panel overlay floating at bottom-right inside body with spring reveal
        _actionListPanel = new StackPanel { MinWidth = 244 };
        _actionPanelOverlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 12, 8),
            Padding = new Thickness(6),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            RenderTransform = _actionPanelTransform,
            Child = _actionListPanel
        };
        _actionPanelOverlay.SetResourceReference(Border.BackgroundProperty, "GlassFlyoutFill");
        _actionPanelOverlay.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
        Grid.SetColumnSpan(_actionPanelOverlay, 3);
        _bodyGrid.Children.Add(_actionPanelOverlay);

        Grid.SetRow(_bodyGrid, 2);
        rootGrid.Children.Add(_bodyGrid);

        // 4. Footer with crisp Raycast-style glass keycap pills
        _footerDivider = new Border { Height = 1, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };
        _footerDivider.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        Grid.SetRow(_footerDivider, 3);
        rootGrid.Children.Add(_footerDivider);

        var footerGrid = new Grid { Height = FooterHeight + 2, Margin = new Thickness(14, 0, 14, 0) };
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _footerStatus = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        _footerStatus.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        _footerHints = VerreUiChrome.MakeKeycapLegend(("↵", "Open"), ("Ctrl+K", "Actions"), ("Esc", "Close"));
        Grid.SetColumn(_footerHints, 1);

        footerGrid.Children.Add(_footerStatus);
        footerGrid.Children.Add(_footerHints);
        Grid.SetRow(footerGrid, 4);
        rootGrid.Children.Add(footerGrid);

        SetGlassContent(rootGrid, new Thickness(0));

        PreviewKeyDown += OnSpotlightKeyDown;
        Deactivated += (_, _) =>
        {
            if (_isOpen) HideSmoothly();
        };
        _settingsStore.SettingsChanged += (_, s) =>
            Dispatcher.BeginInvoke(() => _springHost.RespectReduceMotion = s.Theme.RespectReduceMotion);
    }

    public void Prewarm()
    {
        if (_prewarmed) return;
        _prewarmed = true;
        _springHost.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;

        Left = -10000;
        Top = -10000;
        Width = CompactWidth;
        Height = SearchBarHeight + FooterHeight + 4;
        Opacity = 0;
        Show();
        Hide();
    }

    public void Toggle()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_isOpen) HideSmoothly();
            else OpenSpotlight();
        });
    }

    public void HideIfOpen()
    {
        Dispatcher.BeginInvoke(() => { if (_isOpen) HideSmoothly(); });
    }

    private void OpenSpotlight()
    {
        _isOpen = true;
        _isActionPanelOpen = false;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;
        RefreshAcrylicBackdrop();

        _queryBox.Text = string.Empty;
        _placeholderText.Visibility = Visibility.Visible;
        _scopePillText.Text = _coordinator.IsEverythingConnected ? "Everything Ready" : "Spotlight";

        _widthSpring.SnapTo(CompactWidth);
        Width = CompactWidth;
        Height = SearchBarHeight + FooterHeight + 6;
        PositionOnCursorMonitor(CompactWidth, 420, verticalBias: 0.24);

        Opacity = 0;
        Show();
        ForceForegroundActivate();
        _queryBox.Focus();
        Keyboard.Focus(_queryBox);

        _openSpring.SnapTo(0);
        ApplySpringPresence(0, slideDistanceDip: -12, minScale: 0.968);
        _springHost.Animate(_openSpring, 1.0, p => ApplySpringPresence(p, slideDistanceDip: -12, minScale: 0.968), SpringConfig.SpotlightOpen);

        TriggerSearch(string.Empty);
    }

    private void HideSmoothly()
    {
        if (!_isOpen) return;
        _isOpen = false;
        _isActionPanelOpen = false;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;
        _queryCts?.Cancel();

        _springHost.Animate(_openSpring, 0.0, p => ApplySpringPresence(p, slideDistanceDip: -8, minScale: 0.975), SpringConfig.SpotlightClose, onCompleted: () =>
        {
            if (!_isOpen) Hide();
        });
    }

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        string text = _queryBox.Text ?? string.Empty;
        _placeholderText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
        _isActionPanelOpen = false;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;

        UpdateScopePill(text);
        TriggerSearch(text);
    }

    private void UpdateScopePill(string text)
    {
        string t = text.TrimStart();
        _scopePillText.Text = t.StartsWith('>') ? "Shell"
            : t.StartsWith("kill", StringComparison.OrdinalIgnoreCase) ? "Process Killer"
            : t.StartsWith("cb", StringComparison.OrdinalIgnoreCase) ? "Clipboard"
            : t.StartsWith(';') ? "Snippets"
            : t.StartsWith("b ", StringComparison.OrdinalIgnoreCase) ? "Bookmarks"
            : t.StartsWith("s ", StringComparison.OrdinalIgnoreCase) ? "Windows Settings"
            : t.StartsWith("f ", StringComparison.OrdinalIgnoreCase) ? "Everything Files"
            : t.StartsWith('!') ? "Web Bang"
            : _coordinator.IsEverythingConnected ? "Everything Ready" : "Spotlight";
    }

    private void TriggerSearch(string query)
    {
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _queryCts = new CancellationTokenSource();
        var ct = _queryCts.Token;

        _ = Task.Run(async () =>
        {
            // Tiny 14ms coalesce on fast typing so Everything IPC runs once per burst
            if (!string.IsNullOrEmpty(query))
                await Task.Delay(14, ct).ConfigureAwait(false);

            var results = await _coordinator.SearchAsync(query, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (ct.IsCancellationRequested || !_isOpen) return;
                ApplyResults(results);
            });
        }, ct);
    }

    private void ApplyResults(IReadOnlyList<SpotlightResult> results)
    {
        _results = results;
        _selectedIndex = 0;
        RenderResultRows();
        UpdateSelectionAndPreview();
    }

    private void RenderResultRows()
    {
        _resultsPanel.Children.Clear();

        bool hasResults = _results.Count > 0;
        _resultsDivider.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        _bodyGrid.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        _footerDivider.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _results.Count; i++)
        {
            int idx = i;
            var item = _results[i];
            var row = BuildResultRow(item, idx);
            _resultsPanel.Children.Add(row);
        }

        _footerStatus.Text = hasResults
            ? $"{_results.Count} result{(_results.Count == 1 ? "" : "s")}" + (_coordinator.IsEverythingConnected ? " · Everything IPC" : "")
            : (_coordinator.IsEverythingConnected ? "Everything connected · Type to search" : "Type to search apps, math, or commands");

        double targetHeight = hasResults
            ? SearchBarHeight + (_results.Count * RowHeight) + 18 + FooterHeight
            : SearchBarHeight + FooterHeight + 6;
        Height = Math.Clamp(targetHeight, SearchBarHeight + FooterHeight + 6, 480);
    }

    private Border BuildResultRow(SpotlightResult item, int index)
    {
        var rowGrid = new Grid { Height = RowHeight - 4 };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Icon or Color Swatch inside a concentric squircle glass badge
        UIElement iconEl;
        if (!string.IsNullOrWhiteSpace(item.AccentHex) && TryParseColor(item.AccentHex, out var swatchColor))
        {
            var swatch = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(swatchColor),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
            iconEl = swatch;
        }
        else
        {
            var bmp = !string.IsNullOrWhiteSpace(item.IconSourcePath)
                ? BitmapHelper.FromBytes(_icons.GetAppIconPng(item.IconSourcePath), decodePixelWidth: 56)
                : null;
            if (bmp is not null)
            {
                var img = new Image
                {
                    Source = bmp,
                    Width = 22,
                    Height = 22,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                iconEl = VerreUiChrome.MakeSquircleIconBadge(img, size: 31, cornerRadius: 8);
            }
            else
            {
                var glyph = new TextBlock
                {
                    Text = item.IconGlyph ?? "\uE721",
                    FontSize = 14,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                glyph.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
                glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                iconEl = VerreUiChrome.MakeSquircleIconBadge(glyph, size: 31, cornerRadius: 8);
            }
        }
        rowGrid.Children.Add(iconEl);

        // Title with highlighted fuzzy match runs + Subtitle
        var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 8, 0) };
        var titleBlock = new TextBlock
        {
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        PopulateHighlightedTitle(titleBlock, item.Title, item.MatchedTitleIndices);

        var subBlock = new TextBlock
        {
            Text = item.Subtitle,
            FontSize = 10.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 1, 0, 0)
        };
        subBlock.SetResourceReference(TextBlock.FontFamilyProperty, "FontPrimary");
        subBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

        textStack.Children.Add(titleBlock);
        textStack.Children.Add(subBlock);
        Grid.SetColumn(textStack, 1);
        rowGrid.Children.Add(textStack);

        // Right category badge
        if (!string.IsNullOrWhiteSpace(item.BadgeText))
        {
            var badgeText = new TextBlock { Text = item.BadgeText, FontSize = 10, FontWeight = FontWeights.Medium };
            badgeText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            var badge = new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center,
                Child = badgeText
            };
            badge.SetResourceReference(Border.BackgroundProperty, "SubtleControlFill");
            Grid.SetColumn(badge, 2);
            rowGrid.Children.Add(badge);
        }

        var container = new Border
        {
            Height = RowHeight,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 2, 10, 2),
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            Child = rowGrid
        };

        container.MouseEnter += (_, _) =>
        {
            if (!_isActionPanelOpen && _selectedIndex != index)
            {
                _selectedIndex = index;
                UpdateSelectionAndPreview();
            }
        };

        container.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _selectedIndex = index;
            ExecuteSelected(shiftModifier: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        };

        return container;
    }

    private static void PopulateHighlightedTitle(TextBlock tb, string title, int[] matchedIndices)
    {
        if (matchedIndices.Length == 0)
        {
            tb.Text = title;
            tb.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            return;
        }

        var matchSet = new HashSet<int>(matchedIndices);
        int i = 0;
        while (i < title.Length)
        {
            bool isMatch = matchSet.Contains(i);
            int start = i;
            while (i < title.Length && matchSet.Contains(i) == isMatch) i++;

            var run = new Run(title[start..i]);
            if (isMatch)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
            }
            else
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
            }
            tb.Inlines.Add(run);
        }
    }

    private void UpdateSelectionAndPreview(bool snapSelection = false)
    {
        if (_results.Count == 0 || _selectedIndex < 0 || _selectedIndex >= _results.Count)
        {
            _selectionPill.Visibility = Visibility.Collapsed;
        }
        else
        {
            _selectionPill.Visibility = Visibility.Visible;
            double targetY = _selectedIndex * RowHeight;
            if (snapSelection)
            {
                _selectionYSpring.SnapTo(targetY);
                _selectionPillTransform.Y = targetY;
            }
            else
            {
                _springHost.Animate(_selectionYSpring, targetY, y => _selectionPillTransform.Y = y, SpringConfig.SelectionGlide);
            }
        }

        var selected = _selectedIndex >= 0 && _selectedIndex < _results.Count ? _results[_selectedIndex] : null;
        bool showPreview = _settingsStore.Current.Spotlight.EnablePreviewPane && selected?.Preview is not null;

        if (showPreview && selected!.Preview is { } preview)
        {
            RenderPreviewPane(preview);
            _previewColumn.Width = new GridLength(300);
            _previewDivider.Visibility = Visibility.Visible;
            _previewScroller.Visibility = Visibility.Visible;
            Height = Math.Max(Height, 356);
            AnimateWindowWidth(ExpandedWidth);
        }
        else
        {
            _previewColumn.Width = new GridLength(0);
            _previewDivider.Visibility = Visibility.Collapsed;
            _previewScroller.Visibility = Visibility.Collapsed;
            double compactH = _results.Count > 0
                ? SearchBarHeight + (_results.Count * RowHeight) + 18 + FooterHeight
                : SearchBarHeight + FooterHeight + 6;
            Height = Math.Clamp(compactH, SearchBarHeight + FooterHeight + 6, 480);
            AnimateWindowWidth(CompactWidth);
        }
    }

    private void AnimateWindowWidth(double targetWidth)
    {
        if (Math.Abs(Width - targetWidth) < 1) return;
        double centerX = Left + (Width / 2.0);
        _springHost.Animate(_widthSpring, targetWidth, w =>
        {
            Width = w;
            Left = centerX - (w / 2.0);
        }, SpringConfig.SelectionGlide);
    }

    private void RenderPreviewPane(SpotlightPreview preview)
    {
        _previewContent.Children.Clear();

        // Color Swatch Hero Card
        if (!string.IsNullOrWhiteSpace(preview.ColorHex) && TryParseColor(preview.ColorHex, out var swatch))
        {
            var swatchBox = new Border
            {
                Height = 84,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(swatch),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 10)
            };
            swatchBox.SetResourceReference(Border.BorderBrushProperty, "SpecularRimBrush");
            _previewContent.Children.Add(swatchBox);
        }

        // Image Preview
        if (preview.ImageBytes is { Length: > 0 })
        {
            var bmp = BitmapHelper.FromBytes(preview.ImageBytes, decodePixelWidth: 420);
            if (bmp is not null)
            {
                var img = new Image
                {
                    Source = bmp,
                    MaxHeight = 160,
                    Stretch = Stretch.Uniform
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                var imgFrame = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    ClipToBounds = true,
                    Margin = new Thickness(0, 0, 0, 10),
                    Child = img
                };
                _previewContent.Children.Add(imgFrame);
            }
        }

        // Title & Subtitle
        var title = new TextBlock
        {
            Text = preview.Title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        title.SetResourceReference(TextBlock.FontFamilyProperty, "FontDisplay");
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        _previewContent.Children.Add(title);

        if (!string.IsNullOrWhiteSpace(preview.Subtitle))
        {
            var sub = new TextBlock
            {
                Text = preview.Subtitle,
                FontSize = 11,
                Margin = new Thickness(0, 2, 0, 8),
                TextWrapping = TextWrapping.Wrap
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            _previewContent.Children.Add(sub);
        }

        // Body Text / Code / Clipboard excerpt
        if (!string.IsNullOrWhiteSpace(preview.BodyText))
        {
            var body = new TextBlock
            {
                Text = preview.BodyText.Length > 750 ? preview.BodyText[..750] + "…" : preview.BodyText,
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Code, Consolas, Segoe UI"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 10)
            };
            body.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            _previewContent.Children.Add(body);
        }

        // Key-Value Metadata rows (flat hairline layout — zero nested cards!)
        if (preview.Metadata is { Count: > 0 })
        {
            var div = new Border { Height = 1, Margin = new Thickness(0, 2, 0, 8) };
            div.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
            _previewContent.Children.Add(div);

            foreach (var kv in preview.Metadata)
            {
                var row = new Grid { Margin = new Thickness(0, 2.5, 0, 2.5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var k = new TextBlock { Text = kv.Key, FontSize = 11 };
                k.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");

                var v = new TextBlock
                {
                    Text = kv.Value,
                    FontSize = 11,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    ToolTip = kv.Value
                };
                v.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                Typography.SetNumeralAlignment(v, FontNumeralAlignment.Tabular);
                Grid.SetColumn(v, 1);

                row.Children.Add(k);
                row.Children.Add(v);
                _previewContent.Children.Add(row);
            }
        }
    }

    private void OnSpotlightKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_isActionPanelOpen)
            {
                CloseActionPanel();
            }
            else if (!string.IsNullOrEmpty(_queryBox.Text))
            {
                _queryBox.Text = string.Empty;
            }
            else
            {
                HideSmoothly();
            }
            return;
        }

        // Ctrl+K or Tab toggles Raycast-style Action Panel
        if ((e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) != 0) || e.Key == Key.Tab)
        {
            e.Handled = true;
            if (_isActionPanelOpen) CloseActionPanel();
            else OpenActionPanel();
            return;
        }

        if (_isActionPanelOpen)
        {
            if (e.Key == Key.Down && _activeActions.Count > 0)
            {
                e.Handled = true;
                _selectedActionIndex = (_selectedActionIndex + 1) % _activeActions.Count;
                HighlightActionRow();
            }
            else if (e.Key == Key.Up && _activeActions.Count > 0)
            {
                e.Handled = true;
                _selectedActionIndex = (_selectedActionIndex - 1 + _activeActions.Count) % _activeActions.Count;
                HighlightActionRow();
            }
            else if (e.Key == Key.Enter && _selectedActionIndex >= 0 && _selectedActionIndex < _activeActions.Count)
            {
                e.Handled = true;
                var action = _activeActions[_selectedActionIndex];
                RecordCurrentFrecency();
                HideSmoothly();
                action.Execute();
            }
            return;
        }

        if (e.Key == Key.Down && _results.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex + 1) % _results.Count;
            UpdateSelectionAndPreview();
        }
        else if (e.Key == Key.Up && _results.Count > 0)
        {
            e.Handled = true;
            _selectedIndex = (_selectedIndex - 1 + _results.Count) % _results.Count;
            UpdateSelectionAndPreview();
        }
        else if (e.Key == Key.Enter && _results.Count > 0)
        {
            e.Handled = true;
            ExecuteSelected(shiftModifier: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
        }
    }

    private void ExecuteSelected(bool shiftModifier)
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count) return;
        var item = _results[_selectedIndex];
        RecordCurrentFrecency();

        Action toRun = item.ExecutePrimary;
        if (shiftModifier && item.BuildActions is not null)
        {
            var actions = item.BuildActions();
            var shiftAct = actions.FirstOrDefault(a => string.Equals(a.ShortcutHint, "Shift+Enter", StringComparison.OrdinalIgnoreCase));
            if (shiftAct is not null)
                toRun = shiftAct.Execute;
        }

        HideSmoothly();
        toRun();
    }

    private void RecordCurrentFrecency()
    {
        if (_selectedIndex >= 0 && _selectedIndex < _results.Count && _settingsStore.Current.Spotlight.EnableFrecency)
        {
            _coordinator.Frecency.RecordUse(_results[_selectedIndex].Id, _queryBox.Text);
        }
    }

    private void OpenActionPanel()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _results.Count) return;
        var item = _results[_selectedIndex];
        if (item.BuildActions is null) return;

        var actions = item.BuildActions();
        if (actions.Count == 0) return;

        _activeActions = actions;
        _selectedActionIndex = 0;
        _isActionPanelOpen = true;
        _actionListPanel.Children.Clear();

        for (int i = 0; i < actions.Count; i++)
        {
            int idx = i;
            var act = actions[i];
            var g = new Grid { Margin = new Thickness(4, 2, 4, 2) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ico = new TextBlock { Text = act.IconGlyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            ico.SetResourceReference(TextBlock.FontFamilyProperty, "FontIcons");
            ico.SetResourceReference(TextBlock.ForegroundProperty, act.IsDanger ? "StateDangerBrush" : "TextSecondaryBrush");

            var lbl = new TextBlock { Text = act.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            lbl.SetResourceReference(TextBlock.ForegroundProperty, act.IsDanger ? "StateDangerBrush" : "TextPrimaryBrush");
            Grid.SetColumn(lbl, 1);

            g.Children.Add(ico);
            g.Children.Add(lbl);

            if (!string.IsNullOrWhiteSpace(act.ShortcutHint))
            {
                var hint = new TextBlock { Text = act.ShortcutHint, FontSize = 10, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                Grid.SetColumn(hint, 2);
                g.Children.Add(hint);
            }

            var b = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 5, 6, 5),
                Cursor = Cursors.Hand,
                Child = g
            };
            b.MouseEnter += (_, _) => { _selectedActionIndex = idx; HighlightActionRow(); };
            b.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                RecordCurrentFrecency();
                HideSmoothly();
                act.Execute();
            };
            _actionListPanel.Children.Add(b);
        }

        HighlightActionRow();
        _actionPanelOverlay.Visibility = Visibility.Visible;
        _actionPanelSpring.SnapTo(0);
        _springHost.Animate(_actionPanelSpring, 1.0, p =>
        {
            _actionPanelOverlay.Opacity = Math.Clamp(p, 0, 1);
            _actionPanelTransform.Y = 10.0 * (1.0 - p);
        }, SpringConfig.FlyoutOpen);
    }

    private void CloseActionPanel()
    {
        _isActionPanelOpen = false;
        _actionPanelOverlay.Visibility = Visibility.Collapsed;
    }

    private void HighlightActionRow()
    {
        for (int i = 0; i < _actionListPanel.Children.Count; i++)
        {
            if (_actionListPanel.Children[i] is Border row)
            {
                if (i == _selectedActionIndex) row.SetResourceReference(Border.BackgroundProperty, "AccentSoftFill");
                else row.Background = Brushes.Transparent;
            }
        }
    }

    private static bool TryParseColor(string hex, out Color color)
    {
        try
        {
            color = (Color)ColorConverter.ConvertFromString(hex);
            return true;
        }
        catch
        {
            color = Colors.Transparent;
            return false;
        }
    }

    public void Dispose()
    {
        _queryCts?.Cancel();
        _queryCts?.Dispose();
        _springHost.Dispose();
        Dispatcher.Invoke(() =>
        {
            if (IsLoaded) Close();
        });
    }
}
