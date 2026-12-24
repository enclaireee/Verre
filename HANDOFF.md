# Verre — Engineering & Agent Handoff (`HANDOFF.md`)

> **Date:** 2026-12-24  
> **Canonical Local Path:** `C:\Users\muhfa\OneDrive\Documents\04_Proyek_dan_Teknis\Software_dan_Web\Verre`  
> **Status:** v2.1.0 Super Utility Polish Release — Release build green (`0 warnings`, `0 errors`), `17/17` xUnit tests passing, zero WinForms dependency, zero-WPF `--watchdog` force-kill taskbar/workspace guard verified live, Start-on-Windows-Login enabled, Flow Launcher cleanly uninstalled (config backed up under `%APPDATA%\Verre\backups\`), visually verified on Windows 11 26H2 (Build 26300).

---

## 1. Read These First (For Any New AI Agent Session)

Before editing code or UI, read these four short canonical documents in order:
1. [`PRODUCT.md`](PRODUCT.md) — Product purpose, target user (minimal desktop setup), and non-negotiable safety rules.
2. [`DESIGN.md`](DESIGN.md) — *Tahoe Liquid Rim* visual world (`pbakaus/impeccable` **Operate** mode), typography, adaptive glass palette, 1px specular rim, 4px density grid, and 120Hz damped-spring motion rules.
3. [`ARCHITECTURE.md`](ARCHITECTURE.md) — Unidirectional dependency graph and the 3-step recipe for adding a new top-bar widget.
4. [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) — Every live JSON config key + [`verre-settings.schema.json`](verre-settings.schema.json).

---

## 2. What Is Already Built & Working

Everything ships inside **one single application (`Verre.exe`)**, backed by a strictly decoupled 5-project `.NET 8` solution:

| Project | Target | Responsibilities |
| :--- | :--- | :--- |
| `src/Verre.Core` | `net8.0` (pure C#, zero UI/Win32 refs) | Contracts (`IShellModule`, `ITopBarWidget`, service interfaces), live-reloading `JsonSettingsStore` + `$schema` copy, `DampedSpring` interruptible physics, `LrcParser` + `LrcLibProvider` |
| `src/Verre.Win32` | `net8.0-windows10.0.22621.0` | All P/Invoke / COM / WinRT isolated behind `Verre.Core.Contracts`: `AppBarManager` (`SHAppBarMessage`), triple-safe `TaskbarGuard`, `FullscreenDetector`, `SmtcMediaService`, `WasapiAudioService` (`NAudio.Wasapi`), `MonitorBrightnessService` (WMI + DDC/CI), `WallpaperColorSampler`, `ForegroundWindowService`, `VirtualDesktopService`, `RunningAppsService`, `ExecutableIconExtractor` (`WM_GETICON` + `SHGetFileInfo`) |
| `src/Verre.DesignSystem` | `net8.0-windows10.0.22621.0` (WPF) | Centralized `Tokens.xaml` (sliders, pill toggle switches, bar/row buttons, adaptive brushes), `AdaptiveThemeManager`, `GlassSurface` (1px directional specular rim), `FluidFlyoutWindow`, 120Hz `SpringHost` (`0%` idle CPU, honors Reduce Motion) |
| `src/Verre.Modules` | `net8.0-windows10.0.22621.0` (WPF) | Pluggable UI modules: `SystemMenu`, `ActiveApp`, `Workspaces`, `MediaNotch`, `ControlCenter`, `Dock`, `Settings` (`SettingsWindow`) |
| `src/Verre.App` | `net8.0-windows10.0.22621.0` (WPF + WinForms tray) | Thin DI composition root (`ServiceRegistration.cs`), `TopBarWindow` (32px 3-zone bar + native DWM Acrylic blur + `Ctrl+Alt+Shift+T` hotkey), `App.xaml.cs` (tray icon, `--settings` flag, crash-safe exit) |
| `tests/Verre.Core.Tests` | `net8.0` (xUnit) | Unit tests for `DampedSpring` convergence/interruption, `LrcParser` timestamp parsing & binary search, `JsonSettingsStore` + `$schema` serialization, and `RgbColor` luminance |

### Implemented Features
- **Top Bar (32px):** `FrostedRail` (native DWM Acrylic blur + wallpaper-adaptive tint + 1px bottom specular line) or `BareTransparent`, optional `AppBar` space reservation, fullscreen auto-hide.
- **Left Zone:** Verre prism menu (`Settings…`, `Edit settings.json`, quick mode toggles, safe taskbar toggle, Lock/Sleep/Quit), active app label + quick actions (*Pin Always on Top*, *Mute App*, *Minimize*, *Close*), minimal Virtual Desktop dots (click or scroll).
- **Center Zone (Living Media & Lyrics Notch):** Whisper-quiet idle pill (`MinimalPill` or `HiddenUntilActive`), live Windows SMTC album art + track label, hover/click damped-spring flyout with playback controls, interactive seek slider, and live LRCLIB synced lyrics.
- **Right Zone (Status & Control Center):** Monochrome Wi-Fi, scroll-to-volume speaker, laptop battery, tabular clock → concentric Control Center flyout with Wi-Fi/BT/Night Light toggles, WMI + DDC/CI display brightness, master volume, and **WASAPI per-app audio mixer**.
- **Bottom Dock Replacement:** Floating concentric glass capsule with smart-detected pinned apps + hairline divider + running apps + crisp icons (`WM_GETICON`), rounded active indicators, fixed-hitbox hover lift, `SmartDodge` / `AlwaysVisible` / `AlwaysAutoHide`, and triple-safe `TaskbarGuard`.
- **In-App Settings UI + Documented Config:** Live-synced 6-section `SettingsWindow` (`Verre.exe --settings`) + `%APPDATA%\Verre\settings.json` + auto-copied `verre-settings.schema.json`.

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

Good high-impact follow-ups for the next agent session:
1. **Start-on-Windows-Login Toggle:** Add a clean HKCU `Run` registry toggle inside `SettingsWindow → Config & Safety` (off by default, opt-in).
2. **Spotlight-Style Quick Launcher (`Alt+Space`):** New self-contained module in `Verre.Modules/Launcher/` indexing Start Menu `.lnk` files + math evaluation + quick commands.
3. **Notch Productivity Tab:** Optional Pomodoro timer and drag-and-drop **File Drop-Shelf** inside the expanded Center Notch (`MediaNotch` or sibling center module).
4. **Multi-Monitor Support:** Spawn secondary `TopBarWindow` / `DockWindow` instances per active monitor in `Screen.AllScreens`.
5. **Custom Alt+Tab Switcher:** Low-level keyboard hook + DWM live window thumbnails (`DwmRegisterThumbnail`).
6. **Memory Trim & Single-File Installer:** Profile WPF working set (currently ~175 MB in Release due to WPF + WinForms + WinRT runtime), consider replacing WinForms `NotifyIcon` with pure Win32 `Shell_NotifyIcon` to drop the WinForms dependency completely.
7. **GitHub First-Push Checklist:** `.gitignore` is already configured to exclude `bin/`, `obj/`, `publish/`, `.vs/`, and `TestResults/`. Run `git init`, review `git status`, add a `LICENSE` (e.g. MIT), and push to your repository.
