# Verre — Configuration Reference (`SETTINGS_REFERENCE.md`)

Verre can be configured in two synchronized ways:
1. **In-App Settings UI:** Click the top-left **Verre prism icon → Settings…** (or right-click the **system tray icon → Open Settings…**).
2. **Live JSON File:** Edit `%APPDATA%\Verre\settings.json` directly in any editor. Changes hot-reload automatically within ~200ms—no restart needed.

> **Editor Autocomplete:** Verre automatically writes `verre-settings.schema.json` next to `settings.json` and links `"$schema": "./verre-settings.schema.json"` so VS Code and modern editors provide inline hover docs, enum dropdowns, and validation.

---

## Full Schema Reference

### `topBar` — Minimal Top Bar
| Key | Type | Default | Allowed Values / Notes |
| :--- | :--- | :--- | :--- |
| `heightPx` | `integer` | `32` | `26`–`48`. Height of the top bar in device-independent pixels. |
| `style` | `enum` | `"FrostedRail"` | `"FrostedRail"` (native Windows 11 Acrylic blur + adaptive tint + 1px specular bottom line) or `"BareTransparent"` (completely transparent strip with floating text/icons). |
| `reserveAppBarSpace` | `boolean` | `true` | Registers a Win32 `AppBar` so maximized windows snap cleanly below the top bar instead of being covered. |
| `hideOnFullscreen` | `boolean` | `true` | Automatically hides the top bar and dock when a fullscreen game or video runs on the primary monitor. |
| `clockFormat` | `string` | `"ddd, HH:mm"` | Any standard [.NET DateTime format string](https://learn.microsoft.com/en-us/dotnet/standard/base-types/custom-date-and-time-format-strings) (e.g., `"HH:mm"`, `"h:mm tt"`, `"ddd d MMM, HH:mm"`). |

---

### `notch` — Living Center Notch (Media + Synced Lyrics)
| Key | Type | Default | Allowed Values / Notes |
| :--- | :--- | :--- | :--- |
| `idleMode` | `enum` | `"MinimalPill"` | `"MinimalPill"` (discreet tiny obsidian pill at rest) or `"HiddenUntilActive"` (nearly invisible until hovered or media plays). |
| `enableSyncedLyrics` | `boolean` | `true` | Fetches timestamped `.lrc` lyrics automatically from LRCLIB for the current track. |
| `expandOnHover` | `boolean` | `true` | Expands the center notch via damped-spring physics when you hover over it. |
| `hoverExpandDelayMs` | `integer` | `140` | `50`–`600`. Hover settle delay in milliseconds to avoid accidental pops when moving the mouse near the top edge. |

---

### `dock` — Minimal Bottom Dock (Windows Taskbar Replacement)
| Key | Type | Default | Allowed Values / Notes |
| :--- | :--- | :--- | :--- |
| `enabled` | `boolean` | `true` | Turns the floating bottom dock on or off. |
| `replaceWindowsTaskbar` | `boolean` | `true` | Cleanly hides the native Windows taskbar while Verre runs (emergency hotkey **`Ctrl+Alt+Shift+T`**). |
| `restoreTaskbarOnExitOrKill` | `boolean` | `true` | Optional zero-CPU crash/kill watchdog: automatically unhides the native Windows taskbar whenever Verre is closed OR force-killed via Task Manager. |
| `visibilityMode` | `enum` | `"SmartDodge"` | `"SmartDodge"` (visible on desktop, glides away when any window maximizes/overlaps it, pops back on bottom-edge hover), `"AlwaysVisible"`, or `"AlwaysAutoHide"`. |
| `iconSizePx` | `integer` | `36` | `28`–`52`. Icon size inside the floating dock capsule. |
| `bottomMarginPx` | `integer` | `8` | `0`–`32`. Gap in pixels above the bottom screen edge. |
| `enableHoverMagnification` | `boolean` | `true` | Spring-damped hover lift/scale on dock icons (fixed hitbox—neighboring icons never shift). |
| `pinnedApps` | `array` | Auto-detected | Array of `{ "id", "name", "executablePath", "arguments" }` entries pinned left of the hairline divider. |

---

### `theme` — Tahoe Liquid Rim Material & Motion
| Key | Type | Default | Allowed Values / Notes |
| :--- | :--- | :--- | :--- |
| `mode` | `enum` | `"AdaptiveWallpaper"` | `"AdaptiveWallpaper"` (samples wallpaper top/bottom luminance & accent automatically), `"DarkGlass"`, or `"LightGlass"`. |
| `glassOpacity` | `number` | `0.76` | `0.35`–`0.96`. Tinted glass density. |
| `specularRimIntensity` | `number` | `1.0` | `0.2`–`1.5`. Brightness multiplier for the 1px directional glass edge highlight. |
| `respectReduceMotion` | `boolean` | `true` | Honors Windows' *Animation Effects / Reduce Motion* setting by replacing spring travel with clean fades. |

---

### `enabledWidgets` — Pluggable Top-Bar Modules
Set any widget ID to `true` or `false` to show/hide it live:
- `"system-menu"` — Top-left Verre prism menu (recommended to keep `true`).
- `"active-app"` — Foreground app name + quick actions (*Pin Always on Top*, *Mute App*, *Minimize*, *Close*).
- `"workspaces"` — Minimal Windows 11 Virtual Desktop dot switcher.
- `"media-notch"` — Center Living Media & Synced Lyrics Notch.
- `"control-center"` — Right status tray (scroll-to-volume, Wi-Fi, battery, clock) + WASAPI mixer/brightness flyout.

---

## Ready-to-Use Recipes

### 1. Ultra-Minimal Bare Wallpaper Setup
```json
{
  "$schema": "./verre-settings.schema.json",
  "topBar": {
    "heightPx": 30,
    "style": "BareTransparent",
    "reserveAppBarSpace": false
  },
  "notch": {
    "idleMode": "HiddenUntilActive"
  },
  "dock": {
    "replaceWindowsTaskbar": true,
    "visibilityMode": "SmartDodge",
    "iconSizePx": 34
  }
}
```

### 2. Always-Visible Classic Mac Style
```json
{
  "$schema": "./verre-settings.schema.json",
  "topBar": {
    "heightPx": 32,
    "style": "FrostedRail",
    "reserveAppBarSpace": true
  },
  "dock": {
    "replaceWindowsTaskbar": true,
    "visibilityMode": "AlwaysVisible",
    "iconSizePx": 38,
    "bottomMarginPx": 10
  }
}
```

### 3. Pinning a Custom App
You can either click **Verre Settings → Bottom Dock → + Add App (.exe)**, right-click any running app in the dock → **Pin to Dock**, or add an entry under `dock.pinnedApps`:
```json
{
  "id": "vscode",
  "name": "VS Code",
  "executablePath": "C:\\Users\\<you>\\AppData\\Local\\Programs\\Microsoft VS Code\\Code.exe",
  "arguments": null
}
```

---

### `workspaces` — Linux-Style Instant Cloak Workspaces & Snapping
| Key | Type | Default | Notes |
| :--- | :--- | :--- | :--- |
| `enabled` | `boolean` | `true` | Enables instant `<5ms` `WCA_CLOAK` workspaces (`Alt+1..9`, `Alt+Shift+1..9`, `Ctrl+Alt+Left/Right`). |
| `dockFilterCurrentWorkspace` | `boolean` | `true` | Filters Bottom Dock running apps strictly to the active workspace (+ pinned apps). |
| `followMovedWindow` | `boolean` | `true` | Follows a window to its destination workspace on `Alt+Shift+1..9`. |
| `defaultAutoTile` | `boolean` | `false` | Starts workspaces in BSP auto-tiling mode (always toggleable per workspace with `Alt+T`). |
| `gapOuterPx` / `gapInnerPx` | `integer` | `8` | Pixel gaps for `Win+Alt+Arrows` snapping and BSP auto-tiling. |
| `appRules` | `array` | `[]` | Auto-route new windows by process name, e.g. `{ "processName": "Code", "workspaceIndex": 2 }`. |

### `altTab` — Fluid Tahoe Glass Switcher
| Key | Type | Default | Notes |
| :--- | :--- | :--- | :--- |
| `enabled` | `boolean` | `true` | Replaces native Windows `Alt+Tab` with hardware-accelerated live DWM thumbnail strip. |
| `currentWorkspaceOnlyDefault` | `boolean` | `true` | Shows current workspace by default; press `Space` while holding `Alt` to toggle all workspaces. |
| `showLiveThumbnails` | `boolean` | `true` | Uses GPU-composited `DwmRegisterThumbnail` previews (`W` closes, `M` minimizes, `1–9` moves). |
| `enableSameAppCycle` | `boolean` | `true` | Enables ``Alt+` `` to cycle windows of the active application. |

### `spotlight` — Pre-Warmed Tahoe Spotlight (`Alt+Space`)
| Key | Type | Default | Notes |
| :--- | :--- | :--- | :--- |
| `maxResults` | `integer` | `8` | Maximum displayed result rows (`4`–`14`). |
| `enableEverythingIpc` | `boolean` | `true` | Direct zero-DLL `WM_COPYDATA` search against running Voidtools Everything (`<2ms`). |
| `enablePreviewPane` | `boolean` | `true` | Automatically expands right-hand preview for files, images, colors, math, and clips. |
| `enableFrecency` | `boolean` | `true` | Learns from your picks (`%APPDATA%\Verre\frecency.json`) and promotes top targets to #1. |
| `webBangs` | `object` | `!g`, `!yt`, `!gh`, … | Custom web search templates using `{q}` placeholder. |

### `clipboard`, `osd`, `capture`, `scratchpad`, `hotkeys`, `startup`
- **`clipboard`:** `Alt+V` history (`maxItems`, `captureImages`, `ignoredProcesses` password-manager guard).
- **`osd`:** Unified Living Center Notch OSD (`showVolume`, `showBrightness`, `showWorkspaceSwitch`, `showCapsLock`, `durationMs`).
- **`capture`:** `Alt+Shift+O` (WinRT offline OCR), `Alt+Shift+C` (120Hz Loupe Color Picker), `Alt+Shift+S` (Region Capture + Pin-to-Screen).
- **`hotkeys`:** `bypassInFullscreen`, `ignoredProcesses`, and customizable `bindings` map.
- **`startup`:** `launchOnWindowsLogin` (clean HKCU `Run` entry) and `multiMonitorTopBar`.

---

## Safety & Recovery
- **Emergency Taskbar Toggle:** Press **`Ctrl + Alt + Shift + T`** at any time.
- **Emergency Workspace Uncloak:** Press **`Ctrl + Alt + Shift + W`** to restore every background workspace window immediately.
- **Invalid JSON Protection:** If you save a typo in `settings.json`, Verre safely falls back to defaults instead of crashing.
- **Logs:** Diagnostic logs are written to `%APPDATA%\Verre\verre.log`.
