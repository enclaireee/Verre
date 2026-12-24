# Verre — Modular Architecture (`ARCHITECTURE.md`)

Verre uses a strict unidirectional dependency graph so themes, OS APIs, and feature modules can be edited, swapped, or extended by humans or AI agents without breaking unrelated parts of the shell.

## 1. Solution Structure

```text
Verre.sln
├── src/
│   ├── Verre.Core/            # Pure C# (.NET 8, ZERO WPF or Win32 references)
│   │   ├── Contracts/         # Interfaces: IShellModule, ITopBarWidget, IMediaService, IAudioMixerService...
│   │   ├── Config/            # ShellSettings + JsonSettingsStore (live FileSystemWatcher hot-reload)
│   │   ├── Physics/           # DampedSpring (1D interruptible spring integrator)
│   │   └── Lyrics/            # LrcParser + LrcLibProvider (timestamped .lrc parsing & HTTP cache)
│   │
│   ├── Verre.Win32/           # Isolated OS Interop (ALL P/Invoke, COM, WinRT lives here)
│   │   ├── Native/            # Win32Methods, DwmInterop, AppBarInterop, AudioComInterop
│   │   ├── Shell/             # AppBarManager, TaskbarGuard, FullscreenDetector, RunningAppService, HotkeyManager
│   │   ├── Media/             # SmtcMediaService (Windows GlobalSystemMediaTransportControls)
│   │   ├── Audio/             # WasapiAudioService (Core Audio master volume + per-app mixer)
│   │   ├── Display/           # MonitorBrightnessService (WMI + DDC/CI), WallpaperColorSampler
│   │   └── Workspaces/        # ForegroundWindowService, VirtualDesktopService
│   │
│   ├── Verre.DesignSystem/    # Reusable WPF Design Tokens, Glass Primitives & Motion Host
│   │   ├── Tokens/            # Tokens.xaml (spacing, radii, typography, adaptive glass brushes)
│   │   ├── Controls/          # GlassSurface, GlassNoiseBrush, AcrylicGlassWindow, FluidFlyoutWindow, AdaptiveThemeManager
│   │   └── Motion/            # SpringHost (VSync-aligned re-entrancy-safe CompositionTarget.Rendering driver)
│   │
│   ├── Verre.Modules/         # Pluggable Self-Contained Feature Modules (Views + ViewModels)
│   │   ├── SystemMenu/        # Left zone: minimal system glyph, style cyclers & safe taskbar restore menu
│   │   ├── ActiveApp/         # Left zone: active window label + quick actions flyout
│   │   ├── Workspaces/        # Left zone: Linux-style Cloak Workspace pills
│   │   ├── MediaNotch/        # Center zone: living island + media/lyrics, Unified OSD, Drop Shelf & Focus Timer
│   │   ├── ControlCenter/     # Right zone: monochrome status tray + WASAPI mixer/output/brightness/telemetry flyout
│   │   ├── Dock/              # Bottom zone: GPU-composited glass dock (Capsule/Shelf/Minimal) + Smart Dodge
│   │   ├── AltTab/            # Fluid live-thumbnail Alt+Tab & Alt+` window switcher
│   │   ├── Spotlight/         # Pre-warmed Tahoe Spotlight launcher (Everything IPC, Frecency, inline tools)
│   │   ├── Clipboard/         # Local Clipboard History & Snippets overlay
│   │   ├── Scratchpad/        # Quick auto-saved Markdown scratchpad
│   │   ├── Capture/           # WinRT Screen OCR, 120Hz Color Picker, Region Capture & Pin-to-Screen
│   │   └── Settings/          # Live-synced 10-section Tahoe Settings UI
│   │
│   ├── Verre.App/             # Thin Composition Root (DI, TopBarWindow, SecondaryTopBarWindow, Named-Pipe IPC)
│   └── Verre.Watchdog/        # Standalone zero-WPF detached crash/kill recovery executable (shared WatchdogRecovery.cs)
│
└── tests/
    └── Verre.Core.Tests/      # xUnit tests for physics, LRC lyrics, config, and module contracts
```

## 2. Dependency Rules (Strictly Enforced)

```text
Verre.App
 ├── Verre.Modules      ──► Verre.DesignSystem ──► Verre.Core
 └── Verre.Win32        ─────────────────────────► Verre.Core
```

- **`Verre.Core`** has **no** WPF or Win32 dependency. All domain logic, config schemas, lyrics parsing, and spring math live here and are unit-tested.
- **`Verre.Win32`** implements `Verre.Core.Contracts.*`. No UI project may call Win32 P/Invoke directly.
- **`Verre.DesignSystem`** owns all visual tokens (`Tokens.xaml`), glass surfaces, concentric geometry, and the `SpringHost` animation driver.
- **`Verre.Modules`** only consumes interfaces from `Verre.Core` and controls/tokens from `Verre.DesignSystem`. Modules never reference each other directly.

## 3. How to Add a New Top-Bar Widget in 3 Steps

1. Create a folder in `src/Verre.Modules/<YourWidget>/` with a `UserControl` and a class implementing `ITopBarWidget`:
   ```csharp
   public sealed class PomodoroWidget : ITopBarWidget
   {
       public string Id => "pomodoro";
       public TopBarZone Zone => TopBarZone.Center;
       public int Order => 20;
       public FrameworkElement CreateView() => new PomodoroView(_vm);
       public Task StartAsync(CancellationToken ct) => ...;
       public void Dispose() => ...;
   }
   ```
2. Add an optional toggle entry in `ShellSettings.EnabledWidgets` (or check `settings.IsWidgetEnabled(Id)`).
3. Register one line in `src/Verre.App/ServiceRegistration.cs`:
   ```csharp
   services.AddSingleton<ITopBarWidget, PomodoroWidget>();
   ```
`TopBarWindow` discovers all `ITopBarWidget` registrations via DI, mounts them into Left/Center/Right zones sorted by `Order`, and wraps every lifecycle hook in an isolated error boundary.

## 4. Live Configuration (`settings.json`)
Settings are stored at `%APPDATA%\Verre\settings.json`, written atomically via temp-file replace (with automatic `.corrupt-*.bak` backups on parse failure), and hot-reloaded on external save/rename via `JsonSettingsStore`:
- Top bar height, visual style (`FloatingIslands`, `FrostedRail`, `BareTransparent`), island radius/margins, AppBar space reservation, and multi-monitor mirror bars.
- Center notch idle mode (`MinimalPill` or `HiddenUntilActive`), lyrics toggle, Unified OSD, Drop Shelf, and Focus Timer.
- Bottom dock style (`FloatingCapsule`, `DockedGlass`, `MinimalIcons`), visibility mode (`SmartDodge`, `AlwaysVisible`, `AlwaysAutoHide`), icon size/spacing/radius, hover magnification, launcher button, pinned apps, and `ReplaceWindowsTaskbar` toggle.
- Adaptive wallpaper tinting, accent presets (`AdaptiveWallpaper`, `SkyBlue`, `Indigo`, `Sage`, `Amber`, `Rose`, `Monochrome`), and theme overrides.

## 5. Build & Test Commands

```powershell
dotnet build Verre.sln
dotnet test Verre.sln
dotnet run --project src/Verre.App/Verre.App.csproj
# Single-file self-contained release build:
dotnet publish src/Verre.App/Verre.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
