# Cove — Engineering & Agent Handoff (`HANDOFF.md`)

> **Date:** 2026-12-25  
> **Canonical Local Path:** `C:\Users\muhfa\OneDrive\Documents\04_Proyek_dan_Teknis\Software_dan_Web\Cove`  
> **Status:** v2.2.0 + **Full Memory & Performance Optimization Program Complete (Parts 1, 2, & 3 + Part 3 Adversarial Re-Audit)** — Release build green (`0 warnings`, `0 errors` across all 7 projects), `37/37` xUnit tests passing, committed and pushed to `main`.

---

## 1. Read These First (For Any New AI Agent Session)

Before editing code or UI, read these four short canonical documents in order:
1. [`PRODUCT.md`](PRODUCT.md) — Product purpose, target user (minimal desktop setup), and non-negotiable safety rules.
2. [`DESIGN.md`](DESIGN.md) — *Cove Indirect Glass* visual world (`pbakaus/impeccable` **Operate** mode), typography, adaptive glass palette, 1px specular rim, 4px density grid, and 120Hz damped-spring motion rules.
3. [`ARCHITECTURE.md`](ARCHITECTURE.md) — Unidirectional dependency graph and the 3-step recipe for adding a new top-bar widget.
4. [`SETTINGS_REFERENCE.md`](SETTINGS_REFERENCE.md) — Every live JSON config key + [`cove-settings.schema.json`](cove-settings.schema.json).

---

## 2. What Is Already Built & Working

Everything ships inside **one primary application (`Cove.exe`) + zero-UI detached watchdog (`Cove.Watchdog.exe`)**, backed by a strictly decoupled 6-project `.NET 8` solution:

| Project | Target | Responsibilities |
| :--- | :--- | :--- |
| `src/Cove.Core` | `net8.0` (pure C#, zero UI/Win32 refs) | Contracts (`IShellModule`, `ITopBarWidget`, service interfaces, `CapturedFrame`, `IWindowEffectsService.GetMonitorByHandle`), `ClockScheduleHelper`, atomic live-reloading `JsonSettingsStore` (`NotifyPreview`/`PersistCurrent` + corrupt backup + `$schema` copy), `DampedSpring` interruptible physics, zero-alloc span `DockPhysicsEngine`, `LrcParser` + `LrcLibProvider`, `WorkspaceEngine`, `FocusTimerEngine` (with `StateChanged`), `OsdBus`, stackalloc `FuzzyMatcher`, `FrecencyStore`, `InlineToolEvaluator`, `SnippetStore` |
| `src/Cove.Win32` | `net8.0-windows10.0.22621.0` | All P/Invoke / COM / WinRT isolated behind `Cove.Core.Contracts`: stackalloc `Win32Interop`, `ProcessMetadataCache` (PID-reuse-safe `QueryFullProcessImageName` + `FileVersionInfo` cache), off-LOH LRU `ExecutableIconExtractor`, constant-message `AppBarManager`, quadruple-safe `TaskbarGuard`, event-driven `FullscreenDetector`, lock-free unsafe `GlobalInputService`, hardened `Win32TrayIconService`, `WindowEffectsService` (`GetMonitorByHandle`), `CloakWorkspaceService` + batched atomic `WorkspaceGuard`, non-blocking `VirtualDesktopService`, `SmtcMediaService`, `WasapiAudioService`, `AudioOutputDeviceService`, async-capable `MonitorBrightnessService`, LockBits-cached `WallpaperColorSampler`, `ForegroundWindowService`, `RunningAppsService`, lazy-thread `EverythingIpcService`, `InstalledAppsService`, mtime-streaming `BrowserBookmarksService`, `ClipboardHistoryService`, `ScreenCaptureOcrService`, `PrivacyMonitorService` (`RegNotifyChangeKeyValue` + `IMMNotificationClient`), `SystemStatusService`, `PowerCreateRequest`-backed `CaffeineService` & `SystemTelemetryService`, `StartupRegistryService` |
| `src/Cove.DesignSystem` | `net8.0-windows10.0.22621.0` (WPF) | Centralized frozen `Tokens.xaml`, `AdaptiveThemeManager`, `CoveIcons` (cached frozen `Geometry` + `SetBrushKey`), shared bounded LRU `BitmapIconCache` (`IBitmapIconCache`), `GlassSurface` (shared template + frozen shadow), `GlassNoiseBrush`, `AcrylicGlassWindow` (lazy refresh + auto-disable blur when hidden/prewarming), `FluidFlyoutWindow` (close-on-dismiss), VSync-paced re-entrancy-safe `SpringHost` |
| `src/Cove.Modules` | `net8.0-windows10.0.22621.0` (WPF) | Pluggable UI modules: `SystemMenu`, `ActiveApp`, pooled 9-pill `Workspaces`, `MediaNotch` (concentric shadows + Media + Synced Lyrics + Unified OSD + File Drop Shelf + Pomodoro Focus), `ControlCenter`, `Telemetry`, `Audio`, `Battery`, `ClockCalendar`, zero-alloc 120Hz `Dock`, lazy-fallback `AltTab`, pooled-row `Spotlight`, `Clipboard`, `Scratchpad`, `Capture`, `Settings` (`SettingsWindow`) |
| `src/Cove.App` | `net8.0-windows10.0.22621.0` (WPF, zero WinForms) | Thin DI composition root (`ServiceRegistration.cs`), bounded async rotating `FileShellLogger`, parallel-startup `TopBarWindow` (`Task.WhenAll` + coalesced layout + frozen shadows), in-place updating minute-aligned `SecondaryTopBarWindow`, `App.xaml.cs` (async wallpaper sampling, deferred `ApplicationIdle` overlay prewarm, diffed theme & defensive secondary-bar updates, Named-Pipe single-instance IPC, crash-safe exit), low-footprint Workstation GC & `win-x64-singlefile.pubxml` ReadyToRun profile |
| `src/Cove.Watchdog` | `net8.0-windows10.0.22621.0` (zero WPF) | Standalone headless detached crash/kill recovery process (`Cove.Watchdog.exe`, `InvariantGlobalization`, low-footprint GC, opt-in `win-x64-aot.pubxml` NativeAOT profile) sharing `WatchdogRecovery.cs` with `Cove.App`'s `--watchdog` / `--recover` CLI fallback |
| `tests/Cove.Core.Tests` | `net8.0` (xUnit) | 37 unit tests covering `DampedSpring`, `LrcParser`, `JsonSettingsStore` (atomic round-trip, migration, `NotifyPreview`/`PersistCurrent`), `FocusTimerEngine` (including `StateChanged`), `ClockScheduleHelper`, `WorkspaceEngine`, `DockPhysicsEngine` (including span overload & reorder parity), `FuzzyMatcher` (including acronym/subsequence/multi-token/ascending-index invariants), `FrecencyStore`, `InlineToolEvaluator`, `SnippetStore`, and `RgbColor` |

### Implemented Features
- **Top Bar (32px, Multi-Monitor):** `FloatingIslands` (default floating glass pills with micro-grain & directional specular rim), `FrostedRail` (native DWM Acrylic blur + adaptive tint + 1px bottom specular line), or `BareTransparent`, optional `AppBar` space reservation, fullscreen auto-hide, `TaskbarCreated` Explorer-restart recovery, and live in-place updating `SecondaryTopBarWindow` on secondary displays.
- **Left Zone:** Cove prism menu (`Settings…`, `Edit settings.json`, Top Bar & Dock style cyclers, safe taskbar toggle, Lock/Sleep/Quit), active app label + quick actions (*Pin Always on Top*, *Mute App*, *Minimize*, *Close*), and Hyprland-style Linux Cloak Workspace pills (`Alt+1..9`, `Alt+Shift+1..9`, `Ctrl+Alt+←/→`).
- **Center Zone (Living Media, OSD, Drop Shelf & Focus Notch):** Whisper-quiet idle pill (`MinimalPill` or `HiddenUntilActive`), live Windows SMTC album art + track label, hover/click damped-spring flyout with playback controls, interactive seek slider, live LRCLIB synced lyrics, unified OSD (Volume/Brightness/Workspaces/CapsLock), drag-and-drop File Drop Shelf, and Pomodoro Focus Timer.
- **Right Zone (Status & Control Center):** Monochrome Caffeine dot, Wi-Fi, scroll-to-volume speaker, laptop battery (toggleable %), tabular clock → concentric Control Center flyout with Wi-Fi/BT/Night Light/Caffeine toggles, one-click Audio Output Device switcher, WMI + DDC/CI display brightness, master volume, **WASAPI per-app audio mixer**, and on-demand CPU/RAM/Net telemetry.
- **Bottom Dock Replacement:** GPU-composited zero-DWM-lag `FloatingCapsule` / `DockedGlass` / `MinimalIcons` styles, optional Spotlight launcher button, smart-detected pinned apps + hairline divider + workspace-filtered running apps, crisp cached icons, Gaussian-wave hover magnification, gliding hover halo & in-window glass tooltip, DPI-accurate `SmartDodge` / `AlwaysVisible` / `AlwaysAutoHide`, and quadruple-safe `TaskbarGuard` + `Cove.Watchdog.exe`.
- **Super Utility Suite:** Pre-warmed Tahoe Spotlight (`Alt+Space` + Everything IPC + Frecency + inline tools + `Ctrl+K` actions), Fluid Live-Thumbnail `Alt+Tab` / ``Alt+` `` switcher, Clipboard History & Snippets (`Alt+V`), Markdown Scratchpad (`Alt+N`), and Quick Screen Capture Suite (WinRT OCR `Alt+Shift+O`, 120Hz Color Picker `Alt+Shift+C`, Region Pin `Alt+Shift+S`).
- **In-App Settings UI + Documented Config:** Live-synced 10-section `SettingsWindow` (`Cove.exe --settings`) + atomic `%APPDATA%\Cove\settings.json` + auto-copied `cove-settings.schema.json`.

---

## 3. Performance & Memory Optimization Program — Final Review Handoff (Parts 1–3 Complete)

Every audit gap across the entire 6-project solution has been resolved across all three delivery parts.

### Part 1 Completed Summary (1A–1F — Reviewed & Approved)
- Fixed COM/WMI/HGLOBAL/process handle leaks (`ProcessMetadataCache`, `WasapiAudioService`, `MonitorBrightnessService`, `AudioOutputDeviceService`, `InstalledAppsService`, `ScreenCaptureOcrService`, `ClipboardHistoryService`, `SmtcMediaService`, `using Process.Start`); batched `WorkspaceGuard.ApplyWorkspaceSwitch` & hardened `CloakWorkspaceService`; fixed 5 singleton event leaks & `FluidFlyoutWindow` close-on-dismiss; optimized `DynamicIslandWindow`/`MediaNotchWidget` hot paths & `FocusTimerEngine.StateChanged`; cached frozen `CoveIcons` geometries & froze static brushes/shadows; debounced `SettingsWindow` sliders (`NotifyPreview`/`PersistCurrent`) & deduplicated `App.xaml.cs`/`AcrylicGlassWindow`/`TopBarWindow` refreshes.

### Part 2 Completed Summary (2A–2E — Reviewed & Approved)
- Replaced idle background polling with event-driven watches (`PrivacyMonitorService` `RegNotifyChangeKeyValue` + `IMMNotificationClient`, `FullscreenDetector` WinEvents, `RunningAppsService` 4 s fallback + PID-reuse-safe cache, minute-aligned clocks via `ClockScheduleHelper`, `DockWindow._dodgeTimer` pause/backoff, `SystemStatusService` coalesced refresh); built off-LOH `ExecutableIconExtractor` + shared bounded 192-entry LRU `IBitmapIconCache` across all 6 icon consumers; refactored `ClipboardHistoryService`/`ClipboardHistoryWindow` (zero work under OS clipboard lock, 512 KB cap, async LRU previews, debounced search); refactored `ScreenCaptureOcrService`/`QuickCaptureSuite` (raw BGRA32 `CapturedFrame`, zero `CroppedBitmap` allocations in `LoupeColorPickerWindow`); offloaded UI-thread stalls across `MonitorBrightnessService`, `SystemTelemetryService`/`TelemetryWidget`, async rotating `FileShellLogger`, `ScratchpadWindow`, `ForegroundWindowService`, and `SmtcMediaService`/`DynamicIslandWindow` Shelf.

### Part 3 Completed Summary (3A–3D — Ready for Final Review)
- **3A — 120 Hz Zero-Allocation Rendering & Motion Paths:**
  - [`DockPhysicsEngine.cs`](src/Cove.Core/Dock/DockPhysicsEngine.cs): Added `DockLayoutSummary` + zero-allocation span overloads `ComputeLayout(ReadOnlySpan<DockSlotInput>, Span<DockSlotLayout>, ...)` (`stackalloc` up to 64 slots) and `ComputeReorderIndex(double, ReadOnlySpan<double>, int)` (+ `double[]` disambiguation overload).
  - [`DockWindow.cs`](src/Cove.Modules/Dock/DockWindow.cs): Replaced animated `DropShadowEffect` and 3 dead collapsed borders with zero-shader concentric frozen shadow borders (`_shadowAmbient`, `_shadowContact`, `_capsuleFill`); animated `_hoverHalo` via GPU `ScaleTransform` + `TranslateTransform`; reused scratch slot/drag buffers (`_slotInputsBuffer`, `_slotOutputsBuffer`, `_dragPinnedScratch`, `_dragCentersScratch`); guarded width/opacity/indicator mutations and `(Label, Badge)` tooltip width caching; fixed `_activeContextMenu` close race with `ReferenceEquals`.
  - [`DynamicIslandWindow.cs`](src/Cove.Modules/MediaNotch/DynamicIslandWindow.cs): Replaced 120 Hz animated `DropShadowEffect` on `_capsuleShadow` with zero-shader concentric frozen shadow borders (`_capsuleShadowFar`, `_capsuleShadowMid`, `_capsuleShadowNear`).
  - [`AltTabSwitcherWindow.cs`](src/Cove.Modules/AltTab/AltTabSwitcherWindow.cs): Removed duplicate per-frame `UpdateScrollIndicator`/`UpdateAllDwmThumbnailRects` calls inside `_scrollXSpring`; cached last-sent DWM thumbnail rect/opacity/source-crop (`SendDwmUpdateIfChanged`); moved `_selectionHalo` & `_scrollThumb` to `TranslateTransform.X`; constructed `BuildPreviewFallback` lazily only when `!canUseLiveDwm` or DWM registration fails; cleared card trees/bitmaps in `HideSmoothly` `onCompleted`; loaded uncached icons asynchronously.
- **3B — Spotlight, `FuzzyMatcher`, & Search Services:**
  - [`FuzzyMatcher.cs`](src/Cove.Core/Spotlight/FuzzyMatcher.cs): Refactored to `ReadOnlySpan<char>` + `stackalloc` scratch buffers in `TryMatchAcronym`, `TryMatchSubsequence`, and `MatchMultiToken` for zero heap allocations on non-matching paths and zero `string.Split`/`SortedSet<int>` overhead.
  - [`BrowserBookmarksService.cs`](src/Cove.Win32/Search/BrowserBookmarksService.cs): Added true per-file `(Exists, LastWriteTimeUtc, Length)` caching, `_hasScanned` guard (fixing 0-bookmark bypass), and streaming `FileStream` `JsonDocument.Parse` (zero LOH strings).
  - [`EverythingIpcService.cs`](src/Cove.Win32/Search/EverythingIpcService.cs): Lazy-spawned message thread on first search when Everything is present; replaced `_windowReady.Wait(300)` + `CreateLinkedTokenSource` with `TaskCompletionSource` + `.WaitAsync(TimeSpan, ct)`; hardened `WM_CLOSE` shutdown + `UnregisterClass` in `finally`.
  - [`SpotlightProviders.cs`](src/Cove.Modules/Spotlight/SpotlightProviders.cs): Pre-built static system/settings catalogs once in constructor; moved `kill` process scanning off the UI thread with a 2.5 s snapshot cache and queried `MainModule` only for top `limit`; deferred `SpotlightResult`/`SpotlightPreview`/`ExpandTokens` creation until after top-`limit` ranking; fixed double frecency boost in `MergeWithEverything`; made `_liveUsdRates` `volatile` and lazy-loaded FX rates on first currency query.
  - [`SpotlightWindow.cs`](src/Cove.Modules/Spotlight/SpotlightWindow.cs): Pooled up to `MaxResults` reusable rows (`PooledResultRow`) updated in place; replaced `HashSet<int>` with ascending linear scan in `PopulateHighlightedTitle`; added 70 ms debounce + `CancellationToken` to `LoadPreview`; cleared `_previewContent.Children` in `ClearResultsToMinimalBar`; replaced 120 Hz `Window.Width`/`Left` spring resizing with single-shot centered sizing + GPU preview reveal transform.
- **3C — `GlobalInputService`, `Win32Interop`, & Remaining Win32 Polish:**
  - [`GlobalInputService.cs`](src/Cove.Win32/Input/GlobalInputService.cs): Replaced hook locks with `volatile BindingsSnapshot`; switched `WH_KEYBOARD_LL` to `unsafe *(KBDLLHOOKSTRUCT*)lParam`; reduced normal-typing `GetAsyncKeyState` syscalls from 8 to 3 with fast-exit; made `EscapeInterceptor` volatile/lock-free; added `_hookReady` synchronization + fallback `UnhookWindowsHookEx` in `Dispose()`.
  - [`Win32Interop.cs`](src/Cove.Win32/Native/Win32Interop.cs): Replaced `Marshal.AllocHGlobal` in `EnableAcrylicBlur`/`DisableBlur` with `unsafe` stack pointers (alongside stackalloc `GetWindowClassName`/`GetWindowTitle`/`WindowClassMatchesAny`).
  - [`AppBarManager.cs`](src/Cove.Win32/Shell/AppBarManager.cs), [`Win32TrayIconService.cs`](src/Cove.Win32/Shell/Win32TrayIconService.cs), [`CaffeineAndTelemetryServices.cs`](src/Cove.Win32/SystemInfo/CaffeineAndTelemetryServices.cs), [`WallpaperColorSampler.cs`](src/Cove.Win32/Display/WallpaperColorSampler.cs), [`VirtualDesktopService.cs`](src/Cove.Win32/Workspaces/VirtualDesktopService.cs), [`IWorkspaceContracts.cs`](src/Cove.Core/Contracts/IWorkspaceContracts.cs), [`WindowEffectsService.cs`](src/Cove.Win32/Shell/WindowEffectsService.cs), [`CloakWorkspaceService.cs`](src/Cove.Win32/Workspaces/CloakWorkspaceService.cs): Constant AppBar callback message name (zero atom leak); idempotent `Initialize`, `EndMenu()`, `WM_CLOSE`, & `UnregisterClass` in `Win32TrayIconService`; process-wide `PowerCreateRequest`/`PowerSetRequest`/`PowerClearRequest` in `CaffeineService` (fixes timed-expiry ThreadPool sleep-block leak); `LockBits` single-pass scan + `(path, mtime, length)` cache in `WallpaperColorSampler`; non-blocking multi-step `VirtualDesktopService.SwitchToIndex`; direct `IWindowEffectsService.GetMonitorByHandle(nint)` in `CloakWorkspaceService.GetMonitorForWindow`.
- **3D — UI Polish, Startup Parallelization, Build Tuning, & Unit Tests:**
  - [`WorkspacesWidget.cs`](src/Cove.Modules/Workspaces/WorkspacesWidget.cs): Pre-allocated fixed pool of 9 workspace pills updated in place.
  - [`App.xaml.cs`](src/Cove.App/App.xaml.cs), [`TopBarWindow.cs`](src/Cove.App/TopBarWindow.cs), [`AcrylicGlassWindow.cs`](src/Cove.DesignSystem/Controls/AcrylicGlassWindow.cs): Async wallpaper sampling after Top Bar show; `Task.WhenAll` widget startup; deferred overlay `Prewarm()` to `DispatcherPriority.ApplicationIdle` after `globalInput.Start()` (with race guards on all 4 overlay windows); disabled DWM Acrylic blur on hidden & off-screen pre-warmed `AcrylicGlassWindow`s; defensive secondary-monitor dictionary in `ReconcileSecondaryTopBars`; UI-thread `Dispatcher.BeginInvoke` for `SessionUnlock` work-area reapply.
  - [`Cove.Watchdog.csproj`](src/Cove.Watchdog/Cove.Watchdog.csproj), [`Program.cs`](src/Cove.Watchdog/Program.cs), [`win-x64-aot.pubxml`](src/Cove.Watchdog/Properties/PublishProfiles/win-x64-aot.pubxml), [`Cove.App.csproj`](src/Cove.App/Cove.App.csproj), [`win-x64-singlefile.pubxml`](src/Cove.App/Properties/PublishProfiles/win-x64-singlefile.pubxml): Removed `[STAThread]` & `ApplicationHighDpiMode` from Watchdog, enabled `InvariantGlobalization` + opt-in NativeAOT profile; configured Workstation low-footprint GC (`ServerGarbageCollection=false`, `RetainVMGarbageCollection=false`) + RID-enabled `PublishReadyToRun` & single-file profile in `Cove.App`.
  - [`CoreTests.cs`](tests/Cove.Core.Tests/CoreTests.cs): Added `Part3OptimizationTests` verifying `DockPhysicsEngine` span overload parity (including >64 slots and `ComputeReorderIndex`) and `FuzzyMatcher` acronym/subsequence/multi-token/ascending-index invariants.

### Final Verification (Parts 1 + 2 + 3)
- `dotnet build Cove.sln -p:EnableWindowsTargeting=true -c Release --no-incremental` → **0 warnings, 0 errors** (all 7 projects).
- `dotnet test tests/Cove.Core.Tests/Cove.Core.Tests.csproj -c Release --no-build` → **37/37 passed** (0 failed, 0 skipped).

---

## 4. Essential Commands

```powershell
# Build & test (requires .NET 8 SDK)
dotnet build Cove.sln -c Release
dotnet test Cove.sln -c Release

# Run Cove (or open straight into Settings UI)
dotnet run --project src/Cove.App/Cove.App.csproj -c Release
dotnet run --project src/Cove.App/Cove.App.csproj -c Release -- --settings

# Re-index Cove in Windows Start Menu Search & App Paths (Win+R -> cove)
.\scripts\index-app.ps1

# Publish single-file ReadyToRun Cove + optional NativeAOT Cove.Watchdog
dotnet publish src/Cove.App/Cove.App.csproj -p:PublishProfile=win-x64-singlefile -o publish
dotnet publish src/Cove.Watchdog/Cove.Watchdog.csproj -p:PublishProfile=win-x64-aot -o publish
```

---

## 5. Non-Negotiable Safety & Engineering Invariants

1. **Never break the dependency graph:** `Cove.Core` must stay 100% pure `net8.0` (zero WPF/Win32). All P/Invoke/COM/WinRT stays inside `Cove.Win32`. Modules never reference each other directly.
2. **Never patch `explorer.exe` or destructive registry keys:** Taskbar hiding must stay strictly inside `TaskbarGuard` (`ShowWindow(Shell_TrayWnd, SW_HIDE/SW_SHOW)`) with guaranteed restore on `OnExit`, `ProcessExit`, `UnhandledException`, tray icon, and `Ctrl+Alt+Shift+T`.
3. **Never introduce hover neighbor-jitter or idle animation polling:** Keep hitboxes fixed (animate child visuals only) and keep `SpringHost` detached from `CompositionTarget.Rendering` when settled.
4. **Visually verify UI edits:** Always run `Cove.exe` and inspect live screenshots for contrast (`>= 4.5:1`), alignment, specular rim clarity, and icon sharpness after any UI change.
5. **Respect `impeccable` craft rules:** No nested cards inside cards, no emoji as UI icons (use `Segoe Fluent Icons` or vector `Path`), tabular numerals on all live numbers, exit animations faster than entrance animations.

---

## 6. Known Polish Opportunities & Next-Session Backlog

Good high-impact follow-ups for future sessions:
1. **Secondary-Monitor Work Area Expansion:** Extend `TaskbarGuard` + `WatchdogRecovery` so secondary monitors also expand/restore their bottom work area when `Shell_SecondaryTrayWnd` is hidden.
2. **Multi-Monitor Dock Option:** Optional setting to follow the active monitor or mirror `DockWindow` across secondary displays.
3. **Additional Unit & Integration Tests:** Extract `HotkeyChord` into `Cove.Core` for full chord-parsing coverage, and add headless tests for `SpringHost` re-entrancy and `WatchdogRecovery` argument parsing.
4. **Single-File Release Packaging & Installer:** Automate GitHub Releases workflow with self-contained single-file `Cove.exe` + `Cove.Watchdog.exe` + `LICENSE`.
