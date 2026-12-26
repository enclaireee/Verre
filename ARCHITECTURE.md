# Cove — Modular Architecture (`ARCHITECTURE.md`)

Cove uses a **"Composition Core + On-Demand WPF Helper"** architecture with a strict unidirectional dependency graph so the always-resident desktop shell (`Cove.exe`) runs with **zero WPF, zero D3D9, and zero hardware GPU driver heaps**, while heavy form/canvas windows (`Cove.UI.exe`) consume **0 MB RAM** when closed.

## 1. Solution Structure

```text
Cove.sln
├── src/
│   ├── Cove.Core/            # Pure C# (.NET 8, ZERO WPF/Win32/Composition references)
│   │   ├── Compose/           # RectF, PointF, DirtyTopics, HitTestTree, ComposeLayers, ShellWidgetCatalog
│   │   ├── Config/            # ShellSettings + JsonSettingsStore (atomic FileSystemWatcher hot-reload)
│   │   ├── Contracts/         # Pure interfaces for all OS, audio, workspace, spotlight, tray, and UI helper services
│   │   ├── Dock/              # Zero-allocation DockPhysicsEngine + DockMediaMatcher
│   │   ├── Focus/             # FocusTimerEngine
│   │   ├── Icons/             # CoveIconPaths (60+ 24x24 vector SVG paths) + SvgPathParser
│   │   ├── Ipc/               # CoveIpcProtocol (Named-Pipe & CLI framing between Cove.exe and Cove.UI.exe)
│   │   ├── Lyrics/            # LrcParser + LrcLibProvider
│   │   ├── Physics/           # DampedSpring + SpringHandoff (exact DWM Period = 1/omegaN) + TrackedSpring
│   │   ├── Spotlight/         # FuzzyMatcher, FrecencyStore, InlineToolEvaluator, SpotlightSearchCoordinator
│   │   └── Theme/             # RgbaColor + CoveThemePalette (WCAG >= 4.5:1 smoked basalt / frosted alabaster)
│   │
│   ├── Cove.Win32/           # Isolated OS Interop (P/Invoke, COM, WinRT behind Cove.Core.Contracts)
│   │   ├── Audio/             # WasapiAudioService, AudioOutputDeviceService
│   │   ├── Capture/           # ScreenCaptureOcrService
│   │   ├── Clipboard/         # ClipboardHistoryService
│   │   ├── Display/           # MonitorBrightnessService, WallpaperColorSampler
│   │   ├── Input/             # GlobalInputService (lock-free WH_KEYBOARD_LL)
│   │   ├── Media/             # SmtcMediaService
│   │   ├── Notifications/     # WindowsNotificationOtpService
│   │   ├── Search/            # EverythingIpcService, InstalledAppsService, BrowserBookmarksService
│   │   ├── Shell/             # AppBarManager, TaskbarGuard, FullscreenDetector, RunningAppsService,
│   │   │                      # SystemTrayHostService, Win32TrayIconService, WindowEffectsService, UiHelperClient
│   │   ├── SystemInfo/        # PrivacyMonitorService, SystemStatusService, CaffeineService, Telemetry, AiUsage
│   │   └── Workspaces/        # CloakWorkspaceService, ForegroundWindowService, VirtualDesktopService
│   │
│   ├── Cove.Compose/         # Always-On Composition + Direct2D WARP + DirectWrite UI Engine (ZERO WPF, ZERO D3D9)
│   │   ├── Interop/           # CsWin32 (allowMarshaling=false) + raw COM vtable CompositionInterop
│   │   ├── Effects/           # Zero-Win2D IGraphicsEffectD2D1Interop ComWrappers (HostAcrylic & NestedAcrylic)
│   │   ├── Rendering/         # WarpGraphicsContext (D3D_DRIVER_TYPE_WARP + D2D1 + DirectWrite tnum + WIC + IDXGIDevice3::Trim),
│   │   │                      # Canvas2D, PaintedSurface (ShrinkToMinimal on close)
│   │   ├── Primitives/        # GlassSurfaceNode (CompositionPropertySet + ExpressionAnimation + SpringNaturalMotion)
│   │   ├── Host/              # ComposeAppLoop (0%-CPU GetMessageW), MonitorHost (WS_EX_NOREDIRECTIONBITMAP + SetWindowRgn),
│   │   │                      # DwmThumbnailHost, ComposeTextInput, OleDropTarget
│   │   └── Surfaces/          # ComposeTopBarSurface (+ Secondary), ComposeCenterCoveSurface, ComposeDockSurface (+ Previews/Menu),
│   │                          # ComposeFlyoutHost (all 10 flyouts), ComposeAltTabOverlay, ComposeSpotlightOverlay, ComposeClipboardOverlay
│   │
│   ├── Cove.App/             # Always-On Shell Host (Cove.exe — ZERO WPF, Microsoft.NETCore.App only)
│   │   ├── Program.cs         # PerMonitorV2 DPI + CLI (--try, --version, --handover, --restore-taskbar, --watchdog)
│   │   ├── ComposeShellApp.cs # Single-instance mutex, Named-Pipe IPC, AppBar + TaskbarGuard, input routing, multi-monitor
│   │   └── ServiceRegistration.cs
│   │
│   ├── Cove.UI/              # On-Demand Heavy WPF Helper (Cove.UI.exe — 0 MB RAM when closed)
│   │   └── App.xaml.cs        # Hosts SettingsWindow, ScratchpadWindow, ScreenshotMarkupWindow, QuickCaptureSuite via Named-Pipe IPC
│   │
│   ├── Cove.DesignSystem/    # WPF design tokens & controls used exclusively by Cove.UI.exe
│   ├── Cove.Modules/         # WPF feature modules consumed by Cove.UI.exe (Settings, Scratchpad, Capture, Markup)
│   ├── Cove.Watchdog/        # Standalone zero-WPF detached crash/kill recovery executable (Cove.Watchdog.exe)
│   └── tests/Cove.Core.Tests/# xUnit tests (60/60) for physics, spring handoff, WCAG palette, SVG parser, hit-test, IPC, config
```

## 2. Dependency & Rendering Invariants

```text
Cove.exe (Always-On, ZERO WPF, ZERO D3D9/GPU driver heaps)
 ├── Cove.Compose ──► Cove.Core
 └── Cove.Win32   ──► Cove.Core

Cove.UI.exe (On-Demand WPF Helper, 0 MB RAM when closed)
 ├── Cove.Modules ──► Cove.DesignSystem ──► Cove.Core
 └── Cove.Win32   ────────────────────────► Cove.Core
```

- **`Cove.Core`** stays 100% pure `net8.0` with zero WPF, Win32, or Composition references.
- **`Cove.exe`** never initializes a hardware D3D9/D3D11 device: Direct2D runs strictly on `D3D_DRIVER_TYPE_WARP`, while `dwm.exe` composites live `HostBackdropBrush` / `NestedAcrylic` blur, clips, transforms, and 120Hz spring motion on the GPU.
- **Per-Monitor Window Pair (`MonitorHost`)**: one click-through `WS_EX_NOREDIRECTIONBITMAP` Visual Host HWND + one invisible `SetWindowRgn`-clipped Input Host HWND per monitor (zero ARGB redirection bitmaps).
- **Zero-Idle-CPU Discipline**: `ComposeAppLoop` sleeps in `GetMessageW` at rest (`0.00%–0.026%` CPU), detaches animation timers immediately when settled, and shrinks closed overlay surfaces to `4×4` + calls `IDXGIDevice3::Trim()`.

## 3. Live Configuration & IPC (`settings.json`)
Settings are stored at `%APPDATA%\Cove\settings.json`, written atomically via temp-file replace, and hot-reloaded via `FileSystemWatcher`. While dragging sliders in `Cove.UI.exe`, live preview frames stream over `Cove.Shell.IpcPipe.v2` (`settings-preview|<json>`) without thrashing disk I/O or `SHAppBarMessage`.

## 4. Build, Test & Publish Commands

```powershell
# Full Release build & unit tests (0 warnings, 0 errors, 60/60 tests)
dotnet build Cove.sln -c Release
dotnet test tests/Cove.Core.Tests/Cove.Core.Tests.csproj -c Release

# Single-file ReadyToRun release publish (Cove.exe + Cove.UI.exe + Cove.Watchdog.exe)
dotnet publish src/Cove.App/Cove.App.csproj -p:PublishProfile=win-x64-singlefile -o publish
dotnet publish src/Cove.UI/Cove.UI.csproj -p:PublishProfile=win-x64-singlefile -o publish
```
