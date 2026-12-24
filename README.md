# Verre

A free, local, ultra-minimal **macOS Tahoe–inspired** top bar, living media/lyrics notch, Control Center, and floating bottom dock for **Windows 11**, built with **C# / WPF (.NET 8)**.

## Features
- **Minimal Top Bar (32px):** Supports both `FrostedRail` (wallpaper-adaptive glass + 1px bottom specular rim) and `BareTransparent` modes, with optional Windows `AppBar` space reservation so maximized windows never hide under the bar.
- **Living Center Notch:** Whisper-quiet when idle, expands smoothly via a 120Hz interruptible damped spring into universal Windows SMTC media controls, album art, seek scrubber, and live synced lyrics (via LRCLIB).
- **Left Context Zone:** Minimal Verre prism menu, active app quick actions (*Pin Always on Top*, *Mute App*, *Minimize*, *Close*), and Windows 11 Virtual Desktop dots (click or scroll to switch).
- **Right Control Center:** Minimal monochrome status tray (scroll directly over the volume icon to adjust master volume) + concentric Control Center flyout with **per-app WASAPI audio mixer**, display brightness (WMI + DDC/CI), and Wi-Fi / Bluetooth / Night Light toggles.
- **Minimal Bottom Dock Replacement:** Floating concentric glass capsule with pinned + running apps, tiny 4px active dots, hover lift without neighbor jitter, and **Smart Dodge** (glides down when a window maximizes/overlaps, pops up on bottom-edge hover).
- **Triple-Safe Taskbar Guard:** Never patches `explorer.exe` or the registry. Automatically restores the native Windows taskbar on exit or crash, via the system tray menu, or immediately via **`Ctrl+Alt+Shift+T`**.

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
