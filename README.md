# Verre

A free, local, ultra-minimal **macOS Tahoe–inspired Windows 11 Super Utility Shell**, built with **C# / WPF (.NET 8)** with zero `explorer.exe` patching and zero WinForms overhead.

## Features
- **Customizable Top Bar (32px, Multi-Monitor):** `FloatingIslands` (SketchyBar/Waybar-inspired floating glass pills with micro-grain & specular rim), `FrostedRail` (native Acrylic blur + adaptive tint + 1px bottom specular rim), or `BareTransparent`, AppBar space reservation, `TaskbarCreated` Explorer-restart self-healing, and live-updating mirror top bars on secondary monitors.
- **Linux-Style Instant Cloak Workspaces (`Alt+1..9`):** `<5ms` DWM-cloaked workspace switching (`WCA_CLOAK`), `Alt+Shift+1..9` move window, `Ctrl+Alt+←/→` cycle, `Alt+P` sticky windows, `Win+Alt+Arrows` smart snapping (halves/thirds/center/maximize with gaps), opt-in `Alt+T` BSP auto-tiling (`Alt+F` float), dynamic Hyprland Top Bar pills, and triple-safe `WorkspaceGuard` (`Ctrl+Alt+Shift+W`).
- **Fluid Tahoe Glass `Alt+Tab` & ``Alt+` `` Switcher:** Hardware-accelerated `AcrylicGlassWindow` with 120Hz live `DwmRegisterThumbnail` previews, spring-gliding selection halo, current-workspace default (`Space` toggles All Workspaces), `W` close, `M` minimize, and `1–9` toss-to-workspace.
- **Verre Spotlight (`Alt+Space`):** Pre-warmed `<15ms` Tahoe Glass launcher with direct zero-DLL Voidtools **Everything IPC**, Start Menu + UWP apps, Frecency ranking, live Math/Units/Currency/Color/UUID/Base64 inline tools, Shell `>`, `kill` process killer, browser bookmarks, web bangs (`!g`, `!yt`, `!gh`), Contextual Right-Hand Preview Pane, and Raycast-style `Ctrl+K` Action Panel.
- **Clipboard History & Snippets (`Alt+V`):** Local text, code, URL, file, and image history with SHA-256 deduplication, password-manager exclusion, pins, fuzzy search, and instant paste-back.
- **Living Center Notch (Media · Unified OSD · Drop Shelf · Focus Timer):** SMTC media & synced LRCLIB lyrics, unified glass OSD for Volume/Brightness/Workspaces/CapsLock, drag-and-drop cross-workspace File Drop Shelf, and built-in Pomodoro Focus timer.
- **Quick Screen Capture Suite:** Zero-dependency offline WinRT Screen OCR (`Alt+Shift+O`), 120Hz Loupe Color Picker (`Alt+Shift+C`), and Region Capture + Pin-to-Screen floating clips (`Alt+Shift+S`).
- **Control Center Power-Ups & Floating Scratchpad (`Alt+N`):** One-click Audio Output Device Switcher (`IPolicyConfig`), WASAPI per-app mixer, WMI/DDC brightness, Caffeine Keep-Awake, on-demand CPU/RAM/Net telemetry, and auto-saved Markdown Scratchpad.
- **Workspace-Filtered Floating Bottom Dock & Quadruple-Safe Watchdog Guard:** Customizable `FloatingCapsule`, `DockedGlass`, and `MinimalIcons` styles with optional Spotlight launcher button, strictly active-workspace running apps + pinned apps, Gaussian-wave hover magnification, gliding in-window glass tooltips, DPI-accurate Smart Dodge, and a standalone zero-WPF `Verre.Watchdog.exe` guard (sharing recovery logic with `--watchdog` / `--recover`) that restores the native Windows taskbar and all background workspace windows even if Verre is force-killed in Task Manager (`Ctrl+Alt+Shift+T` taskbar, `Ctrl+Alt+Shift+W` workspaces).

## Quick Start

```powershell
dotnet build Verre.sln
dotnet test Verre.sln
dotnet run --project src/Verre.App/Verre.App.csproj
```

## Configuration (UI + Documented JSON)
- **Settings UI:** Click the top-left Verre prism icon → **Settings…**, double-click the system tray icon, or run `Verre.exe --settings`. Every change updates the running bar and dock immediately.
- **Config File:** `%APPDATA%\Verre\settings.json` (hot-reloads automatically on save and ships with `verre-settings.schema.json` for editor autocomplete & validation).
- **Full Config Docs:** See [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) for every setting key, allowed values, and minimal setup recipes.

## Docs for Humans & AI Agents
- [`HANDOFF.md`](HANDOFF.md) — Current build status, architecture map, safety invariants, and next-session backlog
- [`PRODUCT.md`](PRODUCT.md) — Product truth, audience, and safety boundaries
- [`DESIGN.md`](DESIGN.md) — *Tahoe Liquid Rim* visual system, tokens, and motion rules
- [`ARCHITECTURE.md`](ARCHITECTURE.md) — Clean modular layering & how to add a new top-bar widget in 3 steps
- [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) — Complete JSON configuration reference & recipes

## Windows Search Indexing
Run `.\scripts\index-app.ps1` after building to register the Start Menu shortcut (`Verre.lnk`) and `App Paths` (`Win+R` → `verre`).
