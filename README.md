<p align="center">
  <img src="assets/cove-hero.png" alt="Cove — Calm, fast desktop framing for Windows 11" width="100%" />
</p>

<h1 align="center">Cove</h1>

<p align="center">
  <strong>Calm, fast desktop framing for Windows 11.</strong><br />
  A free, local desktop shell and daily-driver utility suite built for 8+ hour focus sessions—with zero browser bloat and zero system file patching.
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows_11-Native_Win32_%2F_WPF-121215?style=flat-square&labelColor=1B1B22&color=E6A95C" alt="Windows 11 Native" />
  <img src="https://img.shields.io/badge/Speed-%3C5ms_Workspaces-121215?style=flat-square&labelColor=1B1B22&color=E6A95C" alt="Sub-5ms Workspaces" />
  <img src="https://img.shields.io/badge/Safety-Zero_Explorer_Patching-121215?style=flat-square&labelColor=1B1B22&color=34D399" alt="Zero Explorer Patching" />
  <img src="https://img.shields.io/badge/Idle_%26_Fullscreen-0%25_Animation_CPU-121215?style=flat-square&labelColor=1B1B22&color=E6A95C" alt="Zero Idle CPU" />
</p>

<p align="center">
  <a href="#tour-of-cove">Tour</a> ·
  <a href="#everyday-utilities">Utilities</a> ·
  <a href="#essential-shortcuts">Shortcuts</a> ·
  <a href="#built-for-safety">Safety</a> ·
  <a href="#get-started">Get Started</a>
</p>

---

## Why Cove?

Most desktop shells force a trade-off: either heavy web-based overlays that eat gigabytes of RAM, or fragile DIY scripts that break on every Windows update. **Cove** takes a quieter path inspired by architectural *cove lighting*—indirect, glare-free framing that stays out of your way until you reach for it:

- **Instant & Native:** Built directly on Windows 11 DWM and WPF (.NET 8)—no Electron, no WebView2, and `0%` animation CPU at rest or in fullscreen games.
- **Calm All Day:** Warm smoked basalt (`#121215`) and frosted alabaster (`#F5F4F0`) glass automatically adapts to your wallpaper for crisp legibility without harsh glare.
- **Everything in One Cohesive Shell:** Top bar, Center Cove, instant workspaces, fluid `Alt+Tab`, command launcher, clipboard history, screen OCR, color picker, scratchpad, and floating dock—all sharing one unified visual language and one settings window.
- **Completely Reversible & Safe:** Never patches `explorer.exe`. A detached watchdog restores your native Windows taskbar and every window even if Cove is force-killed in Task Manager.

---

## Tour of Cove

### 1. The Center Cove — Media, Synced Lyrics, OSD & Focus
Whisper-quiet when idle, alive the moment you play music, adjust volume, or hover. The **Center Cove** expands smoothly at 120Hz into a single surface for universal media controls (Spotify, YouTube, Apple Music, local players), live synced lyrics, mic/camera privacy dots, unified volume/brightness/workspace OSD, a drag-and-drop cross-workspace File Drop Shelf, and a built-in Focus Timer.

<p align="center">
  <img src="assets/cove-center-cove.png" alt="Center Cove — Media, Synced Lyrics, Privacy Indicators, Unified OSD and Focus Timer" width="100%" />
</p>

---

### 2. Cove Command (`Alt+Space`) — Launch, Search & Calculate in `<15ms`
Press `Alt+Space` from anywhere to launch apps, search your entire drive in milliseconds (via Voidtools Everything), evaluate math, convert units and currencies, inspect `#HEX` colors, search browser bookmarks, run shell commands (`>`), kill frozen processes (`kill`), or jump straight to web bangs (`!g`, `!yt`, `!gh`)—complete with a contextual Preview Pane (`Ctrl+P`) and Action Panel (`Ctrl+K`).

<p align="center">
  <img src="assets/cove-command.png" alt="Cove Command — Instant Launcher with Everything IPC, Inline Tools and Preview Pane" width="100%" />
</p>

---

### 3. Instant Workspaces (`Alt+1..9`), Fluid `Alt+Tab` & Floating Dock
Switch between 9 workspaces in **under 5ms** with zero animation stutter, snap windows cleanly with `Win+Alt+Arrows`, or toggle optional BSP auto-tiling (`Alt+T`). Your **Floating Bottom Dock** automatically filters to show only the current workspace's running apps (plus your pinned favorites) with smooth raised-cosine hover magnification, gliding tooltips, and Smart Dodge whenever a window maximizes.

<p align="center">
  <img src="assets/cove-workspaces-dock.png" alt="Instant Cloak Workspaces, Fluid Alt+Tab and Raised-Cosine Floating Dock" width="100%" />
</p>

---

### 4. Make It Yours — Live, Zero Restart
Click the top-left **Cove Mark** → **Cove Settings…** (or double-click the system tray icon) to switch between four one-click **Quick Look Presets** (*Floating Islands*, *Cove Classic*, *Sleek Shelf*, *Stealth Minimal*), pick **Adaptive Wallpaper** or signature **Cove Warm** accents, tune glass opacity, pin dock apps, and toggle widgets live. Power users can also edit `%APPDATA%\Cove\settings.json` directly with full JSON Schema autocomplete.

<p align="center">
  <img src="assets/cove-settings.png" alt="Cove Settings — Live Sync Presets, Adaptive Glass and Instant Configuration" width="100%" />
</p>

---

## Everyday Utilities

| Utility | Shortcut | What It Does |
| :--- | :--- | :--- |
| **Clipboard History & Snippets** | `Alt+V` | Local history for text, code, URLs, files, and images with pins, fuzzy search, and automatic password-manager exclusion. |
| **Offline Screen Text OCR** | `Alt+Shift+O` | Drag over any image, video, or unselectable dialog to copy its text instantly using built-in Windows OCR (100% offline). |
| **120Hz Color Picker Loupe** | `Alt+Shift+C` | Magnified circular pixel loupe with instant `HEX`, `RGB`, or `HSL` copy (right-click cycles format live). |
| **Region Capture & Pin-to-Screen** | `Alt+Shift+S` | Grab a region and float it on top of your windows as a clean reference clip while you work. |
| **Quick Scratchpad** | `Alt+N` | Minimal floating Markdown pad that auto-saves locally to `%APPDATA%\Cove\scratchpad.md`. |
| **Control Center & Audio Mixer** | Top-Right Bar | One-click audio output device switcher, per-app volume sliders, monitor brightness (laptop + external DDC/CI), and Caffeine keep-awake. |

---

## Essential Shortcuts

| Action | Shortcut |
| :--- | :--- |
| Open **Cove Command** | `Alt + Space` |
| Fluid **Alt+Tab** / Same-App Switcher | `Alt + Tab` / ``Alt + ` `` |
| Switch Workspace `1–9` | `Alt + 1..9` or `Ctrl + Alt + ←/→` |
| Move Active Window to Workspace | `Alt + Shift + 1..9` |
| Smart Window Snap (Halves / Thirds / Center) | `Win + Alt + Arrows` |
| Toggle Auto-Tiling / Float / Sticky Window | `Alt + T` / `Alt + F` / `Alt + P` |
| Clipboard History / Quick Scratchpad | `Alt + V` / `Alt + N` |
| Screen OCR / Color Picker / Region Pin | `Alt + Shift + O` / `C` / `S` |
| **Emergency Restore Taskbar / All Workspaces** | `Ctrl + Alt + Shift + T` / `Ctrl + Alt + Shift + W` |

> All hotkeys can be customized in `%APPDATA%\Cove\settings.json` and automatically pass through untouched while fullscreen games are running.

---

## Built for Safety

Replacing your taskbar shouldn't feel risky. Cove is engineered so you can never get locked out of your desktop:

1. **Zero OS Patching:** `explorer.exe` and Windows system files are never modified.
2. **Quadruple-Safe Taskbar & Window Guard:** A standalone, zero-UI `Cove.Watchdog.exe` monitors Cove at `0%` CPU. If Cove exits—or is force-killed in Task Manager—the watchdog immediately restores the native Windows taskbar and uncloaks every workspace window.
3. **Instant Emergency Recovery:** Press `Ctrl+Alt+Shift+T` anytime to restore the Windows taskbar, `Ctrl+Alt+Shift+W` to bring back all workspace windows, or run `Cove.exe --recover`.
4. **Fullscreen Game Friendly:** Automatically hides bars, pauses animations (`0%` CPU), and bypasses global hotkeys whenever a fullscreen game or video is active.

---

## Get Started

### Requirements
- **Windows 11** (x64)
- **[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)** (to build from source)
- *(Optional)* **[Voidtools Everything](https://www.voidtools.com/)** running in the background for instant `<2ms` full-drive file search in Cove Command

### Build & Launch

```powershell
# 1. Build Cove
dotnet build Cove.sln -c Release

# 2. Register Start Menu shortcut & Win+R -> "cove" (no admin required)
.\scripts\index-app.ps1

# 3. Launch Cove
dotnet run --project src/Cove.App/Cove.App.csproj -c Release
```

Once indexed, press **`Win + R` → `cove`** (or search **Cove** in Windows Start) anytime to launch.

> **Upgrading from Verre?** Your existing `%APPDATA%\Verre\settings.json` is automatically migrated to `%APPDATA%\Cove\settings.json` on first launch.

---

<details>
<summary><strong>For Developers & Contributors</strong></summary>

Cove is cleanly layered across `Cove.Core`, `Cove.Win32`, `Cove.DesignSystem`, `Cove.Modules`, `Cove.Watchdog`, and `Cove.App` with full unit test coverage:

```powershell
dotnet build Cove.sln
dotnet test Cove.sln
```

- [`PRODUCT.md`](PRODUCT.md) — Product truth, audience, and non-negotiable safety boundaries
- [`DESIGN.md`](DESIGN.md) — *Cove Indirect Glass* visual tokens, concentric geometry, and motion physics
- [`ARCHITECTURE.md`](ARCHITECTURE.md) — Modular layering & how to add a new top-bar widget in 3 steps
- [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) — Complete JSON configuration reference & setup recipes
- [`HANDOFF.md`](HANDOFF.md) — Architecture map, invariants, and engineering roadmap

</details>
