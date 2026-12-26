using System.Numerics;
using Cove.Compose.Host;
using Cove.Compose.Interop;
using Cove.Compose.Primitives;
using Cove.Compose.Rendering;
using Cove.Core.Compose;
using Cove.Core.Config;
using Cove.Core.Contracts;
using Cove.Core.Dock;
using Cove.Core.Icons;
using Cove.Core.Physics;
using Cove.Core.Theme;
using Windows.UI.Composition;

namespace Cove.Compose.Surfaces;

/// <summary>
/// 120Hz GPU-composited Bottom Dock on Cove.Compose (Windows.UI.Composition + D2D WARP).
/// Zero WARP repaints during wave motion: icon tiles paint once at peak resolution and are
/// translated/scaled purely on DWM's GPU via zero-allocation DockPhysicsEngine spans.
/// Detaches frame loop completely when settled (0.00% idle CPU).
/// </summary>
public sealed class ComposeDockSurface : IDisposable
{
    public const string HitPrefix = "dock.";
    private const float DragThresholdDip = 7f;
    private const float SeparatorWidthDip = 14f;
    private const float TopHoverHeadroomDip = 44f;

    private static readonly SpringConfig CursorFollowSpring = new(Stiffness: 920, Damping: 54, Precision: 0.15);
    private static readonly SpringConfig HoverEngageSpring = new(Stiffness: 360, Damping: 32, Precision: 0.001);
    private static readonly SpringConfig HoverReleaseSpring = new(Stiffness: 280, Damping: 30, Precision: 0.001);

    private sealed class DockTileNode : IDisposable
    {
        public string Key = string.Empty;
        public bool IsLauncher;
        public bool IsSeparator;
        public DockAppInfo? App;
        public PaintedSurface? Surface;
        public SpriteVisual? SepVisual;
        public DecodedBitmap? CachedIcon;
        public bool IsRunning;
        public bool IsFocused;
        public bool IsAttention;
        public double BounceElapsed = -1.0;
        public float LastCenterX;
        public float LastScale = 1f;

        public void Dispose()
        {
            Surface?.Dispose();
            SepVisual?.Dispose();
        }
    }

    private readonly ComposeAppLoop _loop;
    private readonly MonitorHost _host;
    private readonly ISettingsStore _settingsStore;
    private readonly IRunningAppsService _runningApps;
    private readonly IWindowEffectsService _effects;
    private readonly IMediaService _media;
    private readonly IShellActions _actions;
    private readonly DwmThumbnailHost _thumbHost;

    private readonly ContainerVisual _assemblyRoot;
    private readonly GlassSurfaceNode _capsuleGlass;
    private readonly SpriteVisual _hoverHaloVisual;
    private readonly CompositionColorBrush _hoverHaloBrush;
    private readonly CompositionRoundedRectangleGeometry _haloClipGeom;
    private readonly ContainerVisual _tilesContainer;
    private readonly GlassSurfaceNode _tooltipGlass;
    private readonly PaintedSurface _tooltipSurface;

    private readonly ComposeDockPreviewSurface _previewPopup;
    private readonly ComposeDockContextMenu _contextMenu;

    private readonly List<DockTileNode> _slots = new(24);
    private DockSlotInput[] _inputsBuf = new DockSlotInput[32];
    private DockSlotLayout[] _outputsBuf = new DockSlotLayout[32];
    private readonly List<double> _dragCentersScratch = new(16);

    // 120Hz springs
    private readonly DampedSpring _visibilitySpring = new(1.0, SpringConfig.DockSlide);
    private readonly DampedSpring _hoverStrengthSpring = new(0.0, HoverEngageSpring);
    private readonly DampedSpring _cursorXSpring = new(0.0, CursorFollowSpring);
    private readonly DampedSpring _capsuleWidthSpring = new(220.0, SpringConfig.DockReflow);
    private readonly DampedSpring _haloXSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _haloOpacitySpring = new(0.0, SpringConfig.FlyoutOpen);
    private readonly DampedSpring _tooltipXSpring = new(0.0, SpringConfig.DockGlide);
    private readonly DampedSpring _tooltipOpacitySpring = new(0.0, SpringConfig.FlyoutOpen);

    private CoveThemePalette _palette;
    private float _iconSize = 38f;
    private float _itemSpacing = 8f;
    private float _bottomMargin = 8f;
    private float _cornerRadius = 18f;
    private float _capsuleHeight = 56f;
    private float _horizPad = 12f;
    private float _restingCapsuleWidth = 220f;
    private float _currentCapsuleWidth = 220f;
    private float _rawCursorXFromCenter = float.NaN;

    private int _hoveredIndex = -1;
    private string _lastTooltipText = string.Empty;
    private float _tooltipWidth = 80f;
    private bool _pointerOverDock;
    private bool _pointerOverPreview;
    private bool _isFullscreenHidden;
    private bool _isDodgedHidden;
    private bool _frameLoopActive;
    private bool _disposed;

    // Press & drag-to-reorder state
    private int _pressedSlotIndex = -1;
    private int _draggedSlotIndex = -1;
    private float _pressDownX;
    private bool _dragMoved;

    private nuint _dodgeTimer;
    private nuint _previewOpenTimer;
    private nuint _previewCloseTimer;
    private int _pendingPreviewIndex = -1;

    public bool IsContextMenuOpen => _contextMenu.IsOpen;
    public bool IsPreviewOpen => _previewPopup.IsOpen;
    public bool IsHaulingPreviewWindow => _previewPopup.IsHauling;

    public ComposeDockSurface(
        ComposeAppLoop loop,
        MonitorHost host,
        ISettingsStore settingsStore,
        IRunningAppsService runningApps,
        IWindowEffectsService effects,
        IMediaService media,
        IShellActions actions,
        DwmThumbnailHost thumbHost,
        CoveThemePalette initialPalette)
    {
        _loop = loop;
        _host = host;
        _settingsStore = settingsStore;
        _runningApps = runningApps;
        _effects = effects;
        _media = media;
        _actions = actions;
        _thumbHost = thumbHost;
        _palette = initialPalette;

        var dockLayer = _host.GetLayer(ComposeLayers.Dock);
        _assemblyRoot = _loop.Compositor.CreateContainerVisual();
        dockLayer.Children.InsertAtTop(_assemblyRoot);

        _capsuleGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.HostAcrylic, withMicroGrain: true, dpiScale: _host.DpiScale);
        _assemblyRoot.Children.InsertAtTop(_capsuleGlass.RootVisual);

        _hoverHaloBrush = _loop.Compositor.CreateColorBrush(_palette.HoverPillFill.ToWinUiColor());
        _hoverHaloVisual = _loop.Compositor.CreateSpriteVisual();
        _hoverHaloVisual.Brush = _hoverHaloBrush;
        _hoverHaloVisual.Opacity = 0f;
        _haloClipGeom = _loop.Compositor.CreateRoundedRectangleGeometry();
        _hoverHaloVisual.Clip = _loop.Compositor.CreateGeometricClip(_haloClipGeom);
        _assemblyRoot.Children.InsertAtTop(_hoverHaloVisual);

        _tilesContainer = _loop.Compositor.CreateContainerVisual();
        _assemblyRoot.Children.InsertAtTop(_tilesContainer);

        _tooltipGlass = new GlassSurfaceNode(_loop.Graphics, GlassBackdropMode.NestedAcrylic, withMicroGrain: false, dpiScale: _host.DpiScale);
        _tooltipGlass.SetVisible(false);
        _tooltipSurface = new PaintedSurface(_loop.Graphics, 160, 30, _host.DpiScale);
        _tooltipGlass.ContentContainer.Children.InsertAtTop(_tooltipSurface.Visual);
        _host.GetLayer(ComposeLayers.Tooltip).Children.InsertAtTop(_tooltipGlass.RootVisual);

        _previewPopup = new ComposeDockPreviewSurface(
            _loop, _host, _runningApps, _media, _thumbHost, _palette,
            onPointerEntered: () => { _pointerOverPreview = true; _loop.StopTimer(ref _previewCloseTimer); },
            onPointerLeft: () => { _pointerOverPreview = false; SchedulePreviewClose(); },
            onDismissed: () => { _pointerOverPreview = false; });

        _contextMenu = new ComposeDockContextMenu(
            _loop, _host, _runningApps, _settingsStore, _palette,
            onSettingsMutated: () => { RefreshItems(); },
            onDismissed: () => { });

        _runningApps.AppsChanged += OnAppsChanged;

        ApplyTheme(_palette);
        ApplySettings();
        RefreshItems();
        SyncDodgeTimer();
    }

    private void OnAppsChanged(object? s, EventArgs e) => _loop.MarkDirty(DirtyTopics.DockApps);

    public void ApplyTheme(CoveThemePalette palette)
    {
        _palette = palette;
        _capsuleGlass.ApplyTheme(palette, palette.GlassCapsuleFill, 24f);
        _tooltipGlass.ApplyTheme(palette, palette.TooltipFill, 18f);
        _hoverHaloBrush.Color = palette.HoverPillFill.ToWinUiColor();
        _previewPopup.ApplyTheme(palette);
        _contextMenu.ApplyTheme(palette);
        RepaintAllTiles();
    }

    public void ApplySettings()
    {
        if (_disposed) return;
        var d = _settingsStore.Current.Dock;
        _iconSize = Math.Clamp(d.IconSizePx, 28, 56);
        _itemSpacing = Math.Clamp(d.ItemSpacingPx, 4, 18);
        _bottomMargin = d.Style == DockVisualStyle.DockedGlass ? 0f : Math.Clamp(d.BottomMarginPx, 2, 24);
        _cornerRadius = d.Style == DockVisualStyle.DockedGlass ? Math.Clamp(d.CornerRadiusPx, 8, 18) : Math.Clamp(d.CornerRadiusPx, 10, 26);
        _capsuleHeight = _iconSize + 18f;
        _horizPad = 12f;

        bool showGlass = d.Style != DockVisualStyle.MinimalIcons;
        _capsuleGlass.SetChromeVisibility(
            showShadow: showGlass,
            showRim: showGlass && d.ShowBorder,
            showTopCatch: showGlass && d.ShowBorder,
            showBackdrop: showGlass);
        _capsuleGlass.RespectReduceMotion = _settingsStore.Current.Theme.RespectReduceMotion;

        _assemblyRoot.IsVisible = d.Enabled && !_isFullscreenHidden;
        RefreshItems();
        SyncDodgeTimer();
        SyncHitNodes();
    }

    public void SetDpiScale(float dpiScale)
    {
        _capsuleGlass.SetDpiScale(dpiScale);
        _tooltipGlass.SetDpiScale(dpiScale);
        _previewPopup.SetDpiScale(dpiScale);
        _contextMenu.SetDpiScale(dpiScale);
        RepaintAllTiles();
        LayoutFrameImmediate();
    }

    public void SetFullscreenHidden(bool hidden)
    {
        _isFullscreenHidden = hidden && _settingsStore.Current.TopBar.HideOnFullscreen;
        _assemblyRoot.IsVisible = _settingsStore.Current.Dock.Enabled && !_isFullscreenHidden;
        if (_isFullscreenHidden)
        {
            _previewPopup.Hide();
            _contextMenu.Hide();
            _tooltipGlass.SetVisible(false);
        }
        SyncDodgeTimer();
        SyncHitNodes();
    }

    public void HandleDirty(DirtyTopics dirty)
    {
        if (_disposed) return;
        if ((dirty & DirtyTopics.DockApps) != 0)
            RefreshItems();
    }

    public void DismissPopups()
    {
        _previewPopup.Hide();
        _contextMenu.Hide();
    }

    public bool HandleKeyDown(KeyInputEvent e)
    {
        if (_contextMenu.IsOpen && _contextMenu.HandleKeyDown(e))
            return true;
        if (_previewPopup.IsOpen && e.VirtualKey == 0x1B) // Esc
        {
            _previewPopup.CancelHaul();
            _previewPopup.Hide();
            return true;
        }
        return false;
    }

    public bool HandleHover(HoverTransition transition)
    {
        if (_contextMenu.HandleHover(transition))
            return true;
        if (_previewPopup.HandleHover(transition))
            return true;

        bool overDock = transition.Current?.Id is { } id && id.StartsWith(HitPrefix, StringComparison.Ordinal);
        if (overDock != _pointerOverDock)
        {
            _pointerOverDock = overDock;
            if (!overDock && _draggedSlotIndex < 0)
            {
                _rawCursorXFromCenter = float.NaN;
                _hoveredIndex = -1;
                _hoverStrengthSpring.SetTarget(0.0, HoverReleaseSpring);
                _haloOpacitySpring.SetTarget(0.0, SpringConfig.FlyoutClose);
                _tooltipOpacitySpring.SetTarget(0.0, SpringConfig.FlyoutClose);
                _loop.StopTimer(ref _previewOpenTimer);
                SchedulePreviewClose();
                EnsureFrameLoop();
            }
        }
        return overDock;
    }

    public bool HandlePointerMove(float xDip, float yDip)
    {
        if (_previewPopup.HandlePointerMove(xDip, yDip))
            return true;

        if (!_pointerOverDock && _draggedSlotIndex < 0)
            return false;

        float centerX = _host.WidthDip * 0.5f;
        float relX = xDip - centerX;
        _rawCursorXFromCenter = relX;

        if (_pressedSlotIndex >= 0 && _draggedSlotIndex < 0 && MathF.Abs(relX - _pressDownX) >= DragThresholdDip)
        {
            var slot = _pressedSlotIndex < _slots.Count ? _slots[_pressedSlotIndex] : null;
            if (slot?.App is { IsPinned: true })
            {
                _draggedSlotIndex = _pressedSlotIndex;
                _dragMoved = false;
                _previewPopup.Hide();
                _host.SetInputCapture("dock.strip");
            }
        }

        if (_draggedSlotIndex >= 0)
        {
            HandlePinnedReorderMove(relX);
        }

        if (!double.IsFinite(_cursorXSpring.Value) || _hoverStrengthSpring.Value < 0.05)
            _cursorXSpring.SnapTo(relX);
        else
            _cursorXSpring.SetTarget(relX, CursorFollowSpring);

        _hoverStrengthSpring.SetTarget(1.0, HoverEngageSpring);
        EnsureFrameLoop();
        return true;
    }

    public bool HandlePointerDown(PointerEvent e)
    {
        if (_contextMenu.IsOpen)
        {
            if (_contextMenu.HandlePointerDown(e))
                return true;
            _contextMenu.Hide();
        }

        if (_previewPopup.IsOpen && _previewPopup.HandlePointerDown(e))
            return true;

        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
            return false;

        float relX = e.XDip - (_host.WidthDip * 0.5f);
        int idx = FindNearestInteractiveSlot(relX);
        if (idx < 0 || idx >= _slots.Count) return true;

        var slot = _slots[idx];

        if (e.Button == PointerButton.Left)
        {
            _pressedSlotIndex = idx;
            _pressDownX = relX;
            _dragMoved = false;
            return true;
        }

        if (e.Button == PointerButton.Middle && slot.App is { } midApp)
        {
            if (_settingsStore.Current.Dock.MiddleClickAction == DockMiddleClickAction.CloseApp && midApp.IsRunning)
                _runningApps.CloseAllWindows(midApp);
            else
                _runningApps.LaunchNewInstance(midApp);
            return true;
        }

        if (e.Button == PointerButton.Right && slot.App is { } ctxApp)
        {
            _previewPopup.Hide();
            float anchorX = _host.WidthDip * 0.5f + slot.LastCenterX;
            float dockTopY = _host.HeightDip - _bottomMargin - _capsuleHeight;
            _contextMenu.ShowForApp(ctxApp, anchorX, dockTopY);
            return true;
        }

        return true;
    }

    public bool HandlePointerUp(PointerEvent e)
    {
        if (_previewPopup.HandlePointerUp(e))
            return true;

        if (_draggedSlotIndex >= 0)
        {
            _draggedSlotIndex = -1;
            _pressedSlotIndex = -1;
            _host.SetInputCapture(null);
            if (_dragMoved)
                _settingsStore.PersistCurrent();
            return true;
        }

        if (_pressedSlotIndex >= 0 && e.Button == PointerButton.Left)
        {
            int idx = _pressedSlotIndex;
            _pressedSlotIndex = -1;
            if (idx >= 0 && idx < _slots.Count)
            {
                var slot = _slots[idx];
                if (slot.IsLauncher)
                {
                    _actions.OpenSpotlight();
                }
                else if (slot.App is { } app)
                {
                    if (!app.IsRunning)
                    {
                        slot.BounceElapsed = 0.0;
                        EnsureFrameLoop();
                    }
                    _previewPopup.Hide();
                    _runningApps.ActivateOrLaunch(app);
                }
            }
            return true;
        }

        return false;
    }

    public bool HandleWheel(WheelEvent e)
    {
        if (e.Target is null || !e.Target.Id.StartsWith(HitPrefix, StringComparison.Ordinal))
            return false;

        float relX = e.XDip - (_host.WidthDip * 0.5f);
        int idx = FindNearestInteractiveSlot(relX);
        if (idx >= 0 && idx < _slots.Count && _slots[idx].App is { IsRunning: true } app)
        {
            _runningApps.CycleAppWindow(app, e.Delta > 0 ? -1 : 1);
            return true;
        }
        return false;
    }

    public void RefreshItems()
    {
        if (_disposed) return;
        var d = _settingsStore.Current.Dock;
        var apps = _runningApps.GetDockItems(d.PinnedApps);

        var nextKeys = new List<(string Key, bool IsLauncher, bool IsSep, DockAppInfo? App)>(apps.Count + 3);
        if (d.ShowLauncherButton)
            nextKeys.Add(("__launcher", true, false, null));

        bool addedPinned = false;
        bool addedSep = false;
        foreach (var app in apps)
        {
            if (app.IsPinned)
            {
                addedPinned = true;
                nextKeys.Add(($"pin:{app.Id}:{app.ExecutablePath}", false, false, app));
            }
            else
            {
                if (addedPinned && !addedSep)
                {
                    addedSep = true;
                    nextKeys.Add(("__sep", false, true, null));
                }
                nextKeys.Add(($"run:{app.Id}:{app.ExecutablePath}", false, false, app));
            }
        }

        // Reuse existing tile surfaces by key so icons never flicker or re-allocate
        var existingByKey = new Dictionary<string, DockTileNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _slots)
            existingByKey[s.Key] = s;

        var nextList = new List<DockTileNode>(nextKeys.Count);
        foreach (var (key, isLauncher, isSep, app) in nextKeys)
        {
            if (existingByKey.Remove(key, out var reused))
            {
                bool stateChanged = app is not null &&
                    (reused.IsRunning != app.IsRunning || reused.IsFocused != app.IsFocused || reused.IsAttention != app.IsDemandingAttention);
                reused.App = app;
                if (app is not null)
                {
                    reused.IsRunning = app.IsRunning;
                    reused.IsFocused = app.IsFocused;
                    reused.IsAttention = app.IsDemandingAttention;
                }
                if (stateChanged)
                    PaintTile(reused);
                nextList.Add(reused);
            }
            else
            {
                var node = CreateTileNode(key, isLauncher, isSep, app);
                nextList.Add(node);
            }
        }

        // Dispose removed tiles cleanly
        foreach (var dead in existingByKey.Values)
        {
            if (dead.Surface is not null) _tilesContainer.Children.Remove(dead.Surface.Visual);
            if (dead.SepVisual is not null) _tilesContainer.Children.Remove(dead.SepVisual);
            dead.Dispose();
        }

        _slots.Clear();
        _slots.AddRange(nextList);

        // Kick off async icon loading for uncached tiles
        foreach (var tile in _slots)
        {
            if (tile.App is { } a && tile.CachedIcon is null)
            {
                nint hwnd = a.WindowHandles.Count > 0 ? a.WindowHandles[0] : 0;
                if (_loop.Graphics.IconCache.TryGet(a.ExecutablePath, hwnd, 72, out var bmp))
                {
                    tile.CachedIcon = bmp;
                    PaintTile(tile);
                }
                else
                {
                    var captured = tile;
                    _ = _loop.Graphics.IconCache.GetOrLoadAsync(a.ExecutablePath, hwnd, 72).ContinueWith(t =>
                    {
                        if (t.Status == TaskStatus.RanToCompletion && t.Result is not null)
                        {
                            _loop.Post(() =>
                            {
                                if (_disposed || !_slots.Contains(captured)) return;
                                captured.CachedIcon = t.Result;
                                PaintTile(captured);
                            });
                        }
                    }, TaskScheduler.Default);
                }
            }
        }

        LayoutFrameImmediate();
        SyncHitNodes();
    }

    private DockTileNode CreateTileNode(string key, bool isLauncher, bool isSep, DockAppInfo? app)
    {
        var node = new DockTileNode
        {
            Key = key,
            IsLauncher = isLauncher,
            IsSeparator = isSep,
            App = app,
            IsRunning = app?.IsRunning == true,
            IsFocused = app?.IsFocused == true,
            IsAttention = app?.IsDemandingAttention == true
        };

        if (isSep)
        {
            var sep = _loop.Compositor.CreateSpriteVisual();
            sep.Brush = _loop.Compositor.CreateColorBrush(_palette.Divider.ToWinUiColor());
            sep.Size = new Vector2(1f, MathF.Round((_iconSize * 0.65f) * _host.DpiScale));
            node.SepVisual = sep;
            _tilesContainer.Children.InsertAtTop(sep);
        }
        else
        {
            int px = Math.Max(32, (int)MathF.Ceiling((_iconSize + 8f) * 1.45f * _host.DpiScale));
            node.Surface = new PaintedSurface(_loop.Graphics, px, px, _host.DpiScale);
            _tilesContainer.Children.InsertAtTop(node.Surface.Visual);
            PaintTile(node);
        }

        return node;
    }

    private void RepaintAllTiles()
    {
        foreach (var slot in _slots)
            PaintTile(slot);
    }

    private void PaintTile(DockTileNode tile)
    {
        if (tile.IsSeparator)
        {
            if (tile.SepVisual?.Brush is CompositionColorBrush cb)
                cb.Color = _palette.Divider.ToWinUiColor();
            return;
        }
        if (tile.Surface is null) return;

        float boxDip = _iconSize + 8f;
        float dpi = _host.DpiScale * 1.35f; // Pre-rasterized at peak magnification so 120Hz scale stays razor-sharp!
        tile.Surface.Paint(boxDip, boxDip, dpi, (c, w, h) =>
        {
            c.Clear();
            float iconInset = 4f;
            var iconRect = new RectF(iconInset, 2f, _iconSize, _iconSize);

            if (tile.IsLauncher)
            {
                c.FillRoundedRect(iconRect, _iconSize * 0.28f, _palette.AccentSoftFill);
                c.StrokeRoundedRect(iconRect, _iconSize * 0.28f, _palette.AccentBorder, 1f);
                c.DrawIcon(CoveIconPaths.Search, iconRect.CenterX - _iconSize * 0.26f, iconRect.CenterY - _iconSize * 0.26f, _iconSize * 0.52f, _palette.Accent, strokeWidth24: 1.9f);
            }
            else if (tile.CachedIcon is not null)
            {
                // Subtle contact shadow beneath icon
                c.FillEllipse(iconRect.CenterX, iconRect.Bottom + 0.5f, _iconSize * 0.34f, 2f, RgbaColor.FromArgb(52, 0, 0, 0));
                c.DrawBitmap(tile.CachedIcon, iconRect, cornerRadius: 8f);
            }
            else
            {
                c.FillRoundedRect(iconRect, 9f, _palette.SubtleControlFill);
                c.DrawIcon(CoveIconPaths.DockLayout, iconRect.CenterX - 9f, iconRect.CenterY - 9f, 18f, _palette.TextSecondary);
            }

            // Running / focused / attention indicator dot beneath icon
            if (tile.IsAttention)
            {
                c.FillRoundedRect(new RectF(w * 0.5f - 5f, h - 4.5f, 10f, 3.2f), 1.6f, _palette.StateWarning);
            }
            else if (tile.IsRunning && _settingsStore.Current.Dock.ShowRunningIndicators)
            {
                float dotW = tile.IsFocused ? 10f : 4f;
                var dotCol = tile.IsFocused ? _palette.Accent : _palette.TextSecondary.ScaleAlpha(0.85);
                c.FillRoundedRect(new RectF((w - dotW) * 0.5f, h - 4.5f, dotW, 3f), 1.5f, dotCol);
            }
        });

        // Visual displayed at base boxDip * host.DpiScale; scaling up to 1.35x uses full pre-baked pixels!
        float dispPx = boxDip * _host.DpiScale;
        tile.Surface.Visual.Size = new Vector2(dispPx, dispPx);
        tile.Surface.Visual.CenterPoint = new Vector3(dispPx * 0.5f, dispPx * 0.85f, 0f);
    }

    private void HandlePinnedReorderMove(float relX)
    {
        if (_draggedSlotIndex < 0 || _draggedSlotIndex >= _slots.Count) return;
        var pinned = _settingsStore.Current.Dock.PinnedApps;
        if (pinned.Count <= 1) return;

        int pinOffset = _settingsStore.Current.Dock.ShowLauncherButton ? 1 : 0;
        int curPinIdx = _draggedSlotIndex - pinOffset;
        if (curPinIdx < 0 || curPinIdx >= pinned.Count) return;

        _dragCentersScratch.Clear();
        for (int i = 0; i < pinned.Count && (pinOffset + i) < _slots.Count; i++)
            _dragCentersScratch.Add(_outputsBuf[pinOffset + i].RestCenterX);

        int targetPinIdx = DockPhysicsEngine.ComputeReorderIndex(relX, _dragCentersScratch, curPinIdx);
        if (targetPinIdx != curPinIdx && targetPinIdx >= 0 && targetPinIdx < pinned.Count)
        {
            (pinned[curPinIdx], pinned[targetPinIdx]) = (pinned[targetPinIdx], pinned[curPinIdx]);
            (_slots[_draggedSlotIndex], _slots[pinOffset + targetPinIdx]) = (_slots[pinOffset + targetPinIdx], _slots[_draggedSlotIndex]);
            _draggedSlotIndex = pinOffset + targetPinIdx;
            _dragMoved = true;
        }
    }

    private void EnsureFrameLoop()
    {
        if (_frameLoopActive || _disposed) return;
        _frameLoopActive = true;
        _loop.RequestFrameLoop(StepDockPhysics);
    }

    private bool StepDockPhysics(double dt)
    {
        if (_disposed)
        {
            _frameLoopActive = false;
            return false;
        }

        bool reduced = _settingsStore.Current.Theme.RespectReduceMotion && !NativeHelpers.IsClientAreaAnimationEnabled();
        if (reduced)
        {
            _visibilitySpring.SnapTo(_visibilitySpring.Target);
            _hoverStrengthSpring.SnapTo(_hoverStrengthSpring.Target);
            _cursorXSpring.SnapTo(_cursorXSpring.Target);
            _capsuleWidthSpring.SnapTo(_capsuleWidthSpring.Target);
            _haloXSpring.SnapTo(_haloXSpring.Target);
            _haloOpacitySpring.SnapTo(_haloOpacitySpring.Target);
            _tooltipXSpring.SnapTo(_tooltipXSpring.Target);
            _tooltipOpacitySpring.SnapTo(_tooltipOpacitySpring.Target);
        }
        else
        {
            _visibilitySpring.Step(dt);
            _hoverStrengthSpring.Step(dt);
            _cursorXSpring.Step(dt);
            _capsuleWidthSpring.Step(dt);
            _haloXSpring.Step(dt);
            _haloOpacitySpring.Step(dt);
            _tooltipXSpring.Step(dt);
            _tooltipOpacitySpring.Step(dt);
        }

        bool anyBounce = false;
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].BounceElapsed >= 0.0)
            {
                _slots[i].BounceElapsed += dt;
                var b = DockPhysicsEngine.EvaluateLaunchBounce(_slots[i].BounceElapsed, 18.0);
                if (b.IsComplete) _slots[i].BounceElapsed = -1.0;
                else anyBounce = true;
            }
        }

        LayoutFrameImmediate();

        bool stillAnimating =
            !_visibilitySpring.IsSettled ||
            !_hoverStrengthSpring.IsSettled ||
            !_cursorXSpring.IsSettled ||
            !_capsuleWidthSpring.IsSettled ||
            !_haloXSpring.IsSettled ||
            !_haloOpacitySpring.IsSettled ||
            !_tooltipXSpring.IsSettled ||
            !_tooltipOpacitySpring.IsSettled ||
            anyBounce;

        if (!stillAnimating)
        {
            _frameLoopActive = false;
            SyncHitNodes();
        }
        return stillAnimating;
    }

    private void LayoutFrameImmediate()
    {
        int count = _slots.Count;
        if (count == 0) return;

        if (_inputsBuf.Length < count)
        {
            _inputsBuf = new DockSlotInput[count * 2];
            _outputsBuf = new DockSlotLayout[count * 2];
        }

        float tileBaseW = _iconSize + _itemSpacing;
        for (int i = 0; i < count; i++)
        {
            bool sep = _slots[i].IsSeparator;
            _inputsBuf[i] = new DockSlotInput(sep ? SeparatorWidthDip : tileBaseW, IsInteractive: !sep, Presence01: 1.0);
        }

        var d = _settingsStore.Current.Dock;
        double mag = d.EnableHoverMagnification ? Math.Clamp(d.MagnificationStrength, 1.0, 1.55) : 1.0;
        double cursorX = double.IsFinite(_rawCursorXFromCenter) ? _cursorXSpring.Value : double.NaN;

        var summary = DockPhysicsEngine.ComputeLayout(
            _inputsBuf.AsSpan(0, count),
            _outputsBuf.AsSpan(0, count),
            _iconSize,
            _itemSpacing,
            _horizPad,
            cursorX,
            _hoverStrengthSpring.Value,
            mag,
            _draggedSlotIndex);

        _restingCapsuleWidth = (float)summary.RestingTotalWidth + _horizPad * 2f;
        _capsuleWidthSpring.SetTarget(summary.CapsuleWidth, SpringConfig.DockReflow);
        if (!_frameLoopActive)
            _capsuleWidthSpring.SnapTo(summary.CapsuleWidth);
        _currentCapsuleWidth = (float)_capsuleWidthSpring.Value;

        float dpi = _host.DpiScale;
        float hiddenSlide = (_capsuleHeight + _bottomMargin + 20f) * (1f - (float)Math.Clamp(_visibilitySpring.Value, 0.0, 1.0));
        _assemblyRoot.Offset = new Vector3(0f, hiddenSlide * dpi, 0f);

        float monCenterX = _host.WidthDip * 0.5f;
        float capLeftDip = monCenterX - _currentCapsuleWidth * 0.5f;
        float capTopDip = _host.HeightDip - _bottomMargin - _capsuleHeight;

        _capsuleGlass.SnapBoundsDip(capLeftDip, capTopDip, _currentCapsuleWidth, _capsuleHeight, _cornerRadius);

        // Update tile transforms purely on DWM GPU (ZERO WARP repaint!)
        float boxDip = _iconSize + 8f;
        float tileRestTopDip = capTopDip + (_capsuleHeight - boxDip) * 0.5f + 1f;

        for (int i = 0; i < count; i++)
        {
            var slot = _slots[i];
            var lay = _outputsBuf[i];
            slot.LastCenterX = (float)lay.CenterX;
            slot.LastScale = (float)lay.Scale;

            if (slot.IsSeparator && slot.SepVisual is not null)
            {
                float sx = (monCenterX + (float)lay.CenterX) * dpi;
                float sy = (capTopDip + (_capsuleHeight - _iconSize * 0.65f) * 0.5f) * dpi;
                slot.SepVisual.Offset = new Vector3(sx, sy, 0f);
            }
            else if (slot.Surface is not null)
            {
                float bounceY = 0f;
                float bSx = 1f, bSy = 1f;
                if (slot.BounceElapsed >= 0.0)
                {
                    var b = DockPhysicsEngine.EvaluateLaunchBounce(slot.BounceElapsed, 18.0);
                    bounceY = (float)b.OffsetY;
                    bSx = (float)b.ScaleX;
                    bSy = (float)b.ScaleY;
                }

                float tx = (monCenterX + (float)lay.CenterX - boxDip * 0.5f) * dpi;
                float ty = (tileRestTopDip + (float)lay.LiftY + bounceY) * dpi;
                slot.Surface.Visual.Offset = new Vector3(tx, ty, 0f);
                slot.Surface.Visual.Scale = new Vector3((float)lay.Scale * bSx, (float)lay.Scale * bSy, 1f);
            }
        }

        // Update hovered index, gliding hover halo, tooltip pill, and hover window preview trigger
        int nextHover = _pointerOverDock ? summary.HoveredSlotIndex : -1;
        if (nextHover != _hoveredIndex)
        {
            _hoveredIndex = nextHover;
            OnHoveredSlotChanged(nextHover, monCenterX, capTopDip);
        }

        if (_hoveredIndex >= 0 && _hoveredIndex < count)
        {
            float targetCenter = monCenterX + (float)_outputsBuf[_hoveredIndex].CenterX;
            _haloXSpring.SetTarget(targetCenter, SpringConfig.DockGlide);
            _haloOpacitySpring.SetTarget(1.0, SpringConfig.FlyoutOpen);
            _tooltipXSpring.SetTarget(targetCenter, SpringConfig.DockGlide);
            if (d.ShowTooltips && !_previewPopup.IsOpen && !_contextMenu.IsOpen)
                _tooltipOpacitySpring.SetTarget(1.0, SpringConfig.FlyoutOpen);
        }

        // Position hover halo
        float haloW = (_iconSize + 10f) * dpi;
        float haloH = (_capsuleHeight - 10f) * dpi;
        _haloClipGeom.Size = new Vector2(haloW, haloH);
        float haloR = MathF.Max(6f, _cornerRadius - 6f) * dpi;
        _haloClipGeom.CornerRadius = new Vector2(haloR, haloR);
        _hoverHaloVisual.Size = new Vector2(haloW, haloH);
        _hoverHaloVisual.Offset = new Vector3((float)_haloXSpring.Value * dpi - haloW * 0.5f, (capTopDip + 5f) * dpi, 0f);
        _hoverHaloVisual.Opacity = (float)Math.Clamp(_haloOpacitySpring.Value, 0.0, 1.0);

        // Position tooltip glass
        float tipOp = (float)Math.Clamp(_tooltipOpacitySpring.Value, 0.0, 1.0);
        if (tipOp > 0.01f && !string.IsNullOrEmpty(_lastTooltipText) && !_previewPopup.IsOpen && !_contextMenu.IsOpen)
        {
            _tooltipGlass.SetVisible(true);
            float tipX = Math.Clamp((float)_tooltipXSpring.Value - _tooltipWidth * 0.5f, 8f, _host.WidthDip - _tooltipWidth - 8f);
            float tipY = capTopDip - 36f;
            _tooltipGlass.SnapBoundsDip(tipX, tipY, _tooltipWidth, 26f, 7f);
            _tooltipGlass.SnapOpacity(tipOp);
        }
        else
        {
            _tooltipGlass.SetVisible(false);
        }
    }

    private void OnHoveredSlotChanged(int index, float monCenterX, float capTopDip)
    {
        _loop.StopTimer(ref _previewOpenTimer);
        if (index < 0 || index >= _slots.Count)
        {
            _lastTooltipText = string.Empty;
            SchedulePreviewClose();
            return;
        }

        var slot = _slots[index];
        string label = slot.IsLauncher ? "Cove Command" : (slot.App?.Name ?? string.Empty);
        if (!string.IsNullOrEmpty(label) && !string.Equals(label, _lastTooltipText, StringComparison.Ordinal))
        {
            _lastTooltipText = label;
            _tooltipWidth = Math.Clamp(label.Length * 7.2f + 22f, 54f, 220f);
            _tooltipSurface.Paint(_tooltipWidth, 26f, _host.DpiScale, (c, w, h) =>
            {
                c.Clear();
                c.DrawText(label, new RectF(0, 0, w, h), _palette.TextPrimary, 11.5f, TextFontRole.Primary, TextWeight.Medium, centerH: true);
            });
        }

        // Schedule live DWM hover preview for running apps
        if (_settingsStore.Current.Dock.ShowHoverWindowPreviews &&
            !_contextMenu.IsOpen &&
            slot.App is { IsRunning: true, WindowHandles.Count: > 0 } app)
        {
            _pendingPreviewIndex = index;
            _loop.StopTimer(ref _previewCloseTimer);
            _previewOpenTimer = _loop.StartTimer(240, () =>
            {
                _loop.StopTimer(ref _previewOpenTimer);
                if (_disposed || !_pointerOverDock || _pendingPreviewIndex != _hoveredIndex || _hoveredIndex < 0 || _hoveredIndex >= _slots.Count)
                    return;
                var curSlot = _slots[_hoveredIndex];
                if (curSlot.App is { IsRunning: true } curApp)
                {
                    float ax = _host.WidthDip * 0.5f + curSlot.LastCenterX;
                    float topY = _host.HeightDip - _bottomMargin - _capsuleHeight;
                    _previewPopup.ShowForApp(curApp, ax, topY, _settingsStore.Current.Dock.EnableDockMediaControls);
                    _tooltipGlass.SetVisible(false);
                }
            });
        }
        else
        {
            SchedulePreviewClose();
        }
    }

    private void SchedulePreviewClose()
    {
        _loop.StopTimer(ref _previewCloseTimer);
        if (!_previewPopup.IsOpen) return;
        _previewCloseTimer = _loop.StartTimer(220, () =>
        {
            _loop.StopTimer(ref _previewCloseTimer);
            if (!_pointerOverDock && !_pointerOverPreview && !_previewPopup.IsHauling)
                _previewPopup.Hide();
        });
    }

    private int FindNearestInteractiveSlot(float relX)
    {
        int best = -1;
        float bestDist = float.MaxValue;
        for (int i = 0; i < _slots.Count; i++)
        {
            if (_slots[i].IsSeparator) continue;
            float d = MathF.Abs(relX - _slots[i].LastCenterX);
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return bestDist <= (_iconSize + _itemSpacing) * 0.9f ? best : -1;
    }

    private void SyncHitNodes()
    {
        _host.HitTree.RemoveByPrefix(HitPrefix);
        if (_isFullscreenHidden || !_settingsStore.Current.Dock.Enabled)
        {
            _host.RebuildInputRegion();
            return;
        }

        if (_isDodgedHidden && _visibilitySpring.Value < 0.2)
        {
            // Keep a whisper-thin 4px reveal strip at bottom-center when auto-hidden
            float w = MathF.Max(220f, _restingCapsuleWidth);
            _host.HitTree.Add(new HitNode("dock.edge", ComposeLayers.Dock, new RectF((_host.WidthDip - w) * 0.5f, _host.HeightDip - 4f, w, 4f)));
        }
        else
        {
            float w = MathF.Max(_restingCapsuleWidth, _currentCapsuleWidth) + 16f;
            float topY = _host.HeightDip - _bottomMargin - _capsuleHeight - (_pointerOverDock ? TopHoverHeadroomDip : 6f);
            float h = _host.HeightDip - topY;
            _host.HitTree.Add(new HitNode("dock.strip", ComposeLayers.Dock, new RectF((_host.WidthDip - w) * 0.5f, topY, w, h), AllowWheel: true, Cursor: HitCursor.Hand));
        }

        _host.RebuildInputRegion();
    }

    private void SyncDodgeTimer()
    {
        var mode = _settingsStore.Current.Dock.VisibilityMode;
        bool needTimer = !_disposed && !_isFullscreenHidden && _settingsStore.Current.Dock.Enabled && mode != DockVisibilityMode.AlwaysVisible;
        if (needTimer && _dodgeTimer == 0)
        {
            _dodgeTimer = _loop.StartTimer(140, EvaluateSmartDodge);
        }
        else if (!needTimer)
        {
            _loop.StopTimer(ref _dodgeTimer);
            SetDodged(false);
        }
    }

    private void EvaluateSmartDodge()
    {
        if (_disposed || _isFullscreenHidden) return;
        if (_pointerOverDock || _pointerOverPreview || _contextMenu.IsOpen || _draggedSlotIndex >= 0)
        {
            SetDodged(false);
            return;
        }

        var mode = _settingsStore.Current.Dock.VisibilityMode;
        float dpi = _host.DpiScale;
        double minX = (_host.Monitor.BoundsPx.Left + (_host.WidthDip - _restingCapsuleWidth) * 0.5 * dpi) - 24;
        double maxX = (_host.Monitor.BoundsPx.Left + (_host.WidthDip + _restingCapsuleWidth) * 0.5 * dpi) + 24;

        bool cursorAtEdge = _runningApps.IsCursorAtBottomEdge(6, minX, maxX);
        if (mode == DockVisibilityMode.AlwaysAutoHide)
        {
            SetDodged(!cursorAtEdge);
            return;
        }

        // SmartDodge: hide only when an active window overlaps the bottom dock zone and cursor isn't revealing it
        int zonePx = (int)Math.Ceiling((_capsuleHeight + _bottomMargin + 4f) * dpi);
        bool overlapped = _runningApps.IsActiveWindowOverlappingBottomZone(zonePx, minX, maxX);
        SetDodged(overlapped && !cursorAtEdge);
    }

    private void SetDodged(bool dodged)
    {
        if (_isDodgedHidden == dodged) return;
        _isDodgedHidden = dodged;
        _visibilitySpring.SetTarget(dodged ? 0.0 : 1.0, SpringConfig.DockSlide);
        EnsureFrameLoop();
        SyncHitNodes();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _frameLoopActive = false;
        _loop.CancelFrameLoop(StepDockPhysics);
        _loop.StopTimer(ref _dodgeTimer);
        _loop.StopTimer(ref _previewOpenTimer);
        _loop.StopTimer(ref _previewCloseTimer);
        _runningApps.AppsChanged -= OnAppsChanged;

        _previewPopup.Dispose();
        _contextMenu.Dispose();
        foreach (var s in _slots) s.Dispose();
        _slots.Clear();
        _host.HitTree.RemoveByPrefix(HitPrefix);
        _tooltipSurface.Dispose();
        _tooltipGlass.Dispose();
        _hoverHaloVisual.Dispose();
        _hoverHaloBrush.Dispose();
        _haloClipGeom.Dispose();
        _tilesContainer.Dispose();
        _capsuleGlass.Dispose();
        _assemblyRoot.Dispose();
    }
}
