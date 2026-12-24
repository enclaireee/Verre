# Verre — Engineering & Agent Handoff (`HANDOFF.md`)

> **Date:** 2026-12-24  
> **Canonical Local Path:** `C:\Users\muhfa\OneDrive\Documents\04_Proyek_dan_Teknis\Software_dan_Web\Verre`  
> **Status:** v2.2.0 Liquid Glass & Reliability Release — Release build green (`0 warnings`, `0 errors`), `24/24` xUnit tests passing, zero WinForms dependency, standalone `Verre.Watchdog.exe` (shared `WatchdogRecovery` engine), Named-Pipe single-instance IPC, atomic settings/guard writes, `TaskbarCreated` Explorer-restart self-healing, Floating Islands Top Bar & GPU-composited Dock styles, Start-on-Windows-Login enabled, visually verified on Windows 11 26H2 (Build 26300).

---

## 1. Read These First (For Any New AI Agent Session)

Before editing code or UI, read these four short canonical documents in order:
1. [`PRODUCT.md`](PRODUCT.md) — Product purpose, target user (minimal desktop setup), and non-negotiable safety rules.
2. [`DESIGN.md`](DESIGN.md) — *Tahoe Liquid Rim* visual world (`pbakaus/impeccable` **Operate** mode), typography, adaptive glass palette, 1px specular rim, 4px density grid, and 120Hz damped-spring motion rules.
3. [`ARCHITECTURE.md`](ARCHITECTURE.md) — Unidirectional dependency graph and the 3-step recipe for adding a new top-bar widget.
4. [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) — Every live JSON config key + [`verre-settings.schema.json`](verre-settings.schema.json).

---

## 2. What Is Already Built & Working

Everything ships inside **one primary application (`Verre.exe`) + zero-UI detached watchdog (`Verre.Watchdog.exe`)**, backed by a strictly decoupled 6-project `.NET 8` solution:

| Project | Target | Responsibilities |
| :--- | :--- | :--- |
| `src/Verre.Core` | `net8.0` (pure C#, zero UI/Win32 refs) | Contracts (`IShellModule`, `ITopBarWidget`, service interfaces), atomic live-reloading `JsonSettingsStore` + corrupt backup + `$schema` copy, `DampedSpring` interruptible physics, `LrcParser` + `LrcLibProvider`, `WorkspaceEngine`, `FocusTimerEngine`, `OsdBus`, `FuzzyMatcher`, `FrecencyStore`, `InlineToolEvaluator`, `SnippetStore` |
| `src/Verre.Win32` | `net8.0-windows10.0.22621.0` | All P/Invoke / COM / WinRT isolated behind `Verre.Core.Contracts`: `AppBarManager`, quadruple-safe `TaskbarGuard`, `FullscreenDetector` (DWM extended bounds + maximized-frame exclusion), `GlobalInputService` (self-healing `WH_KEYBOARD_LL`), `Win32TrayIconService` (`TaskbarCreated` aware), `CloakWorkspaceService` + atomic `WorkspaceGuard`, `SmtcMediaService`, `WasapiAudioService`, `AudioOutputDeviceService`, `MonitorBrightnessService`, `WallpaperColorSampler`, `ForegroundWindowService`, `RunningAppsService`, `EverythingIpcService`, `InstalledAppsService`, `BrowserBookmarksService`, `ClipboardHistoryService`, `ScreenCaptureOcrService`, `CaffeineAndTelemetryServices`, `StartupRegistryService` |
| `src/Verre.DesignSystem` | `net8.0-windows10.0.22621.0` (WPF) | Centralized `Tokens.xaml`, `AdaptiveThemeManager` (wallpaper adaptive + 6 accent presets), `GlassSurface`, `GlassNoiseBrush` (frozen optical micro-grain), `AcrylicGlassWindow`, `FluidFlyoutWindow`, VSync-paced re-entrancy-safe `SpringHost` (`0%` idle CPU, honors Reduce Motion) |
| `src/Verre.Modules` | `net8.0-windows10.0.22621.0` (WPF) | Pluggable UI modules: `SystemMenu`, `ActiveApp`, `Workspaces`, `MediaNotch` (Media + Synced Lyrics + Unified OSD + File Drop Shelf + Pomodoro Focus), `ControlCenter` (WASAPI mixer, audio output switcher, brightness, Caffeine, telemetry), `Dock` (Floating Capsule / Docked Shelf / Minimal Icons, Gaussian wave magnification, in-window gliding glass tooltips, DPI-accurate Smart Dodge), `AltTab`, `Spotlight`, `Clipboard`, `Scratchpad`, `Capture`, `Settings` (`SettingsWindow`) |
| `src/Verre.App` | `net8.0-windows10.0.22621.0` (WPF, zero WinForms) | Thin DI composition root (`ServiceRegistration.cs`), `TopBarWindow` (`FloatingIslands` / `FrostedRail` / `BareTransparent`, `TaskbarCreated` recovery), in-place updating `SecondaryTopBarWindow`, `App.xaml.cs` (Named-Pipe single-instance IPC, cached wallpaper sampling, crash-safe exit) |
| `src/Verre.Watchdog` | `net8.0-windows10.0.22621.0` (zero WPF) | Standalone detached crash/kill recovery process (`Verre.Watchdog.exe`) sharing `WatchdogRecovery.cs` with `Verre.App`'s `--watchdog` / `--recover` CLI fallback |
| `tests/Verre.Core.Tests` | `net8.0` (xUnit) | 24 unit tests covering `DampedSpring` physics/NaN guards, `LrcParser`, atomic `JsonSettingsStore` / corrupt-JSON backup & reload preservation, `WorkspaceEngine`, `FuzzyMatcher`, `InlineToolEvaluator`, `SnippetStore`, and `RgbColor` luminance |

### Implemented Features
- **Top Bar (32px, Multi-Monitor):** `FloatingIslands` (default floating glass pills with micro-grain & directional specular rim), `FrostedRail` (native DWM Acrylic blur + adaptive tint + 1px bottom specular line), or `BareTransparent`, optional `AppBar` space reservation, fullscreen auto-hide, `TaskbarCreated` Explorer-restart recovery, and live in-place updating `SecondaryTopBarWindow` on secondary displays.
- **Left Zone:** Verre prism menu (`Settings…`, `Edit settings.json`, Top Bar & Dock style cyclers, safe taskbar toggle, Lock/Sleep/Quit), active app label + quick actions (*Pin Always on Top*, *Mute App*, *Minimize*, *Close*), and Hyprland-style Linux Cloak Workspace pills (`Alt+1..9`, `Alt+Shift+1..9`, `Ctrl+Alt+←/→`).
- **Center Zone (Living Media, OSD, Drop Shelf & Focus Notch):** Whisper-quiet idle pill (`MinimalPill` or `HiddenUntilActive`), live Windows SMTC album art + track label, hover/click damped-spring flyout with playback controls, interactive seek slider, live LRCLIB synced lyrics, unified OSD (Volume/Brightness/Workspaces/CapsLock), drag-and-drop File Drop Shelf, and Pomodoro Focus Timer.
- **Right Zone (Status & Control Center):** Monochrome Caffeine dot, Wi-Fi, scroll-to-volume speaker, laptop battery (toggleable %), tabular clock → concentric Control Center flyout with Wi-Fi/BT/Night Light/Caffeine toggles, one-click Audio Output Device switcher, WMI + DDC/CI display brightness, master volume, **WASAPI per-app audio mixer**, and on-demand CPU/RAM/Net telemetry.
- **Bottom Dock Replacement:** GPU-composited zero-DWM-lag `FloatingCapsule` / `DockedGlass` / `MinimalIcons` styles, optional Spotlight launcher button, smart-detected pinned apps + hairline divider + workspace-filtered running apps, crisp cached icons, Gaussian-wave hover magnification, gliding hover halo & in-window glass tooltip, DPI-accurate `SmartDodge` / `AlwaysVisible` / `AlwaysAutoHide`, and quadruple-safe `TaskbarGuard` + `Verre.Watchdog.exe`.
- **Super Utility Suite:** Pre-warmed Tahoe Spotlight (`Alt+Space` + Everything IPC + Frecency + inline tools + `Ctrl+K` actions), Fluid Live-Thumbnail `Alt+Tab` / ``Alt+` `` switcher, Clipboard History & Snippets (`Alt+V`), Markdown Scratchpad (`Alt+N`), and Quick Screen Capture Suite (WinRT OCR `Alt+Shift+O`, 120Hz Color Picker `Alt+Shift+C`, Region Pin `Alt+Shift+S`).
- **In-App Settings UI + Documented Config:** Live-synced 10-section `SettingsWindow` (`Verre.exe --settings`) + atomic `%APPDATA%\Verre\settings.json` + auto-copied `verre-settings.schema.json`.

---

## 3. Essential Commands

```powershell
# Build & test (requires .NET 8 SDK)
dotnet build Verre.sln -c Release
dotnet test Verre.sln -c Release

# Run Verre (or open straight into Settings UI)
dotnet run --project src/Verre.App/Verre.App.csproj -c Release
dotnet run --project src/Verre.App/Verre.App.csproj -c Release -- --settings

# Re-index Verre in Windows Start Menu Search & App Paths (Win+R -> verre)
.\scripts\index-app.ps1

# Optional: publish standalone single-file executable
dotnet publish src/Verre.App/Verre.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

---

## 4. Non-Negotiable Safety & Engineering Invariants

1. **Never break the dependency graph:** `Verre.Core` must stay 100% pure `net8.0` (zero WPF/Win32). All P/Invoke/COM/WinRT stays inside `Verre.Win32`. Modules never reference each other directly.
2. **Never patch `explorer.exe` or destructive registry keys:** Taskbar hiding must stay strictly inside `TaskbarGuard` (`ShowWindow(Shell_TrayWnd, SW_HIDE/SW_SHOW)`) with guaranteed restore on `OnExit`, `ProcessExit`, `UnhandledException`, tray icon, and `Ctrl+Alt+Shift+T`.
3. **Never introduce hover neighbor-jitter or idle animation polling:** Keep hitboxes fixed (animate child visuals only) and keep `SpringHost` detached from `CompositionTarget.Rendering` when settled.
4. **Visually verify UI edits:** Always run `Verre.exe` and inspect live screenshots for contrast (`>= 4.5:1`), alignment, specular rim clarity, and icon sharpness after any UI change.
5. **Respect `impeccable` craft rules:** No nested cards inside cards, no emoji as UI icons (use `Segoe Fluent Icons` or vector `Path`), tabular numerals on all live numbers, exit animations faster than entrance animations.

---

## 5. Known Polish Opportunities & Next-Session Backlog

Good high-impact follow-ups for future sessions:
1. **Secondary-Monitor Work Area Expansion:** Extend `TaskbarGuard` + `WatchdogRecovery` so secondary monitors also expand/restore their bottom work area when `Shell_SecondaryTrayWnd` is hidden.
2. **Multi-Monitor Dock Option:** Optional setting to follow the active monitor or mirror `DockWindow` across secondary displays.
3. **Additional Unit & Integration Tests:** Extract `HotkeyChord` into `Verre.Core` for full chord-parsing coverage, and add headless tests for `SpringHost` re-entrancy and `WatchdogRecovery` argument parsing.
4. **Single-File Release Packaging & Installer:** Automate GitHub Releases workflow with self-contained single-file `Verre.exe` + `Verre.Watchdog.exe` + `LICENSE`.
