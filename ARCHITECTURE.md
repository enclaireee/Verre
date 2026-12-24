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
│   │   ├── Controls/          # GlassSurface, LiquidPill, FluidFlyoutWindow, AdaptiveThemeManager
│   │   └── Motion/            # SpringHost (120Hz CompositionTarget.Rendering driver + Reduce Motion)
│   │
│   ├── Verre.Modules/         # Pluggable Self-Contained Feature Modules (Views + ViewModels)
│   │   ├── SystemMenu/        # Left zone: minimal system glyph + safe taskbar restore menu
│   │   ├── ActiveApp/         # Left zone: active window label + quick actions flyout
│   │   ├── Workspaces/        # Left zone: Windows 11 virtual desktop dots/pills
│   │   ├── MediaNotch/        # Center zone: living island + expanded media & synced lyrics flyout
│   │   ├── ControlCenter/     # Right zone: monochrome status tray + WASAPI mixer/brightness flyout
│   │   └── Dock/              # Bottom zone: floating concentric glass dock + Smart Dodge
│   │
│   └── Verre.App/             # Thin Composition Root (DI, TopBarWindow, TrayIcon, crash-safe lifecycle)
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
Settings are stored at `%APPDATA%\Verre\settings.json` and hot-reloaded on save via `JsonSettingsStore`:
- Top bar height, bare-transparent vs. frosted rail mode, AppBar space reservation.
- Center notch idle mode (`MinimalPill` or `HiddenUntilActive`), lyrics toggle.
- Bottom dock mode (`SmartDodge`, `AlwaysVisible`, `AlwaysAutoHide`), icon size, pinned apps, `ReplaceWindowsTaskbar` toggle.
- Adaptive wallpaper tinting & theme overrides.

## 5. Build & Test Commands

```powershell
dotnet build Verre.sln
dotnet test Verre.sln
dotnet run --project src/Verre.App/Verre.App.csproj
# Single-file self-contained release build:
dotnet publish src/Verre.App/Verre.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```
