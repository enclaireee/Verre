# Cove — Engineering & Agent Handoff (`HANDOFF.md`)

> **Date:** 2026-12-27  
> **Canonical Local Path:** `C:\Users\muhfa\OneDrive\Documents\04_Proyek_dan_Teknis\Software_dan_Web\Cove`  
> **Status:** **v3.0 Composition Core + On-Demand WPF Helper Migration COMPLETE** — Release build green (`0 warnings`, `0 errors` across all 9 projects), `60/60` xUnit tests passing, `Cove.exe` runs with **ZERO WPF, ZERO D3D9, and ZERO GPU driver DLLs** at **31.1–32.0 MB Private WS** (**-85.2% RAM** vs WPF baseline) and **0.00–0.026% idle CPU**.

---

## 1. Read These First (For Any New AI Agent Session)

Before editing code or UI, read these four short canonical documents in order:
1. [`PRODUCT.md`](PRODUCT.md) — Product purpose, target user (minimal desktop setup), and non-negotiable safety rules.
2. [`DESIGN.md`](DESIGN.md) — *Cove Indirect Glass* visual world (`pbakaus/impeccable` **Operate** mode), typography, adaptive glass palette, 1px specular rim, 4px density grid, and 120Hz damped-spring motion rules.
3. [`ARCHITECTURE.md`](ARCHITECTURE.md) — "Composition Core + On-Demand WPF Helper" 9-project layout and strict dependency rules.
4. [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) — Every live JSON config key + [`cove-settings.schema.json`](cove-settings.schema.json).

---

## 2. Current Architecture & Verified Metrics (v3.0)

| Binary | UI Stack | Idle Private WS | Commit | Idle CPU (10s) | GPU / WPF Modules |
| :--- | :--- | :---: | :---: | :---: | :---: |
| **`Cove.exe`** (always-on shell) | `Windows.UI.Composition` + D2D1 **WARP** + DirectWrite (`Microsoft.NETCore.App` only) | **31.12 MB** cold / **31.98 MB** post-all-overlays | **41.7–42.0 MB** | **0.00%–0.026%** | **NONE** (zero `wpfgfx`, `d3d9`, `igc64`, `igd*`, `Presentation*`) |
| **`Cove.UI.exe`** (on-demand helper) | WPF (`SettingsWindow`, `ScratchpadWindow`, `ScreenshotMarkupWindow`, `QuickCaptureSuite`) | **0 MB** when closed (~228 MB only while open) | **0 MB** when closed | **0%** | Unloaded on last window close |
| **`Cove.Watchdog.exe`** (detached guard) | Headless Win32 (`Microsoft.NETCore.App`, zero WPF) | **1.9–3.4 MB** (trims to ~0.5 MB) | **2.5–5.7 MB** | **0.0000%** | **NONE** |

Compared to the v2.2 WPF baseline (`215.75 MB` Private WS, `354.28 MB` Commit, `2,066 ms` startup, `0.58%` idle CPU, 14 loaded Intel D3D9/WPF modules), v3.0 cuts Private Working Set by **85.2%**, Commit by **88.1%**, and idle CPU by **95–100%**.

### Key Engineering Gotchas Already Solved & Preserved
1. **DWM `SpringScalarNaturalMotionAnimation.Period` is `1 / omegaN`** (not `2*pi / omegaN`). `SpringHandoff.ToNaturalMotionTuning` enforces this exact formula so DWM springs match `Cove.Core.Physics.DampedSpring` timing 1:1.
2. **Never bind `ExpressionAnimation` to `_root.Opacity` on `HostBackdropBrush` visuals**: DWM holds an intermediate composition layer and drops live blur. `GlassSurfaceNode` drives `x, y, width, height, radius` on `CompositionPropertySet` while driving `_root.Opacity` with direct `KeyFrameAnimation` and `_root.Scale` with direct `SpringVector3Animation`.
3. **Zero-Win2D `IGraphicsEffectD2D1Interop` via `ComWrappers`**: `CompositionEffectGraph.cs` calls `ICompositor` vtable slots 11/12 directly so `HostAcrylic` + micro-grain and `NestedAcrylic` compile cleanly inside `dwm.exe` with zero Win2D/WinAppSDK packages.
4. **Per-Monitor V2 DPI Manifest**: Both `src/Cove.App/app.manifest` and `src/Cove.UI/app.manifest` declare `PerMonitorV2` (plus `SetProcessDpiAwarenessContext(-4)` in `Program.Main`).
5. **`SHAppBarMessage` + `SystemTrayHostService` Z-Order Guard**: `SystemTrayHostService.RunWithExplorerTrayOnTop` temporarily lowers the `Shell_TrayWnd` notification proxy to `HWND_BOTTOM` during `SHAppBarMessage` calls so `shell32`'s `SHAllocShared` always targets Explorer's real PID (preserving exact `WorkArea.Top` clearance on startup, live Bar Height slider drags, and Explorer restarts).
6. **Hidden Overlay Surface Reclaim**: Closing flyouts, Alt+Tab, Spotlight, or Clipboard calls `PaintedSurface.ShrinkToMinimal(trimDevice: true)` (`4×4` px + `IDXGIDevice3::Trim()`), holding post-interaction Private WS within ~1 MB of cold idle.
7. **`CoveVisualHost` Cross-Process Click-Through & Topmost Z-Order**: `MonitorHost` MUST create `_visualHwnd` with `WS_EX_NOREDIRECTIONBITMAP | WS_EX_LAYERED | WS_EX_TRANSPARENT` (`WS_EX_TRANSPARENT` alone does not pass clicks through to other processes in Win32 without `WS_EX_LAYERED`) and keep `_inputHwnd` above `_visualHwnd` via `SetWindowPos(_inputHwnd, HWND_TOP)` + `SetWindowPos(_visualHwnd, _inputHwnd)` (since `HWND_TOPMOST` is a Z-order no-op among already-topmost siblings).

---

## 3. Essential Commands

```powershell
# Full Release build & unit tests (0 warnings, 0 errors, 60/60 tests)
dotnet build Cove.sln -c Release --no-incremental
dotnet test tests/Cove.Core.Tests/Cove.Core.Tests.csproj -c Release --no-build

# Publish single-file ReadyToRun Cove.exe + Cove.UI.exe + Cove.Watchdog.exe
dotnet publish src/Cove.App/Cove.App.csproj -p:PublishProfile=win-x64-singlefile -o publish
dotnet publish src/Cove.UI/Cove.UI.csproj -p:PublishProfile=win-x64-singlefile -o publish

# Optional Watchdog NativeAOT (requires Visual Studio C++ Build Tools / link.exe)
dotnet publish src/Cove.Watchdog/Cove.Watchdog.csproj -p:PublishProfile=win-x64-aot -o publish
```

---

## 4. Non-Negotiable Safety & Engineering Invariants

1. **Zero hardware D3D9/D3D11 in `Cove.exe`**: `Cove.Compose` must strictly use `D3D_DRIVER_TYPE_WARP`; never add `<UseWPF>true</UseWPF>` or hardware D3D devices to `Cove.App` or `Cove.Compose`.
2. **Dependency boundaries**: `Cove.Core` stays 100% pure `net8.0`; all P/Invoke/COM/WinRT stays in `Cove.Win32` or `Cove.Compose`.
3. **Never patch `explorer.exe` or destructive registry keys**: Preserve quadruple-safe `TaskbarGuard` + detached `Cove.Watchdog.exe` (`Ctrl+Alt+Shift+T` / `Ctrl+Alt+Shift+W` / `--restore-taskbar`).
4. **Visually verify UI edits**: Always inspect fresh live Dark + Light screenshots via `read_file` after changing `Cove.Compose` surfaces.
