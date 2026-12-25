# Cove — Product Truth (`PRODUCT.md`)

> Maintained per `pbakaus/impeccable` conventions. Any contributor or AI agent modifying this project must honor these boundaries.

## 1. Purpose
**Cove** is a free, local, modular Windows 11 desktop shell and super-utility suite built natively on C# / WPF (.NET 8) and Direct Win32/DWM. Inspired by architectural *cove lighting*, it replaces desktop clutter with calm, indirect-glass framing—a minimal **top bar**, recessed **Center Cove**, instant **cloaked workspaces**, **Cove Command** launcher, and **floating bottom dock** (safely replacing the native Windows taskbar):
- **Center Cove** for universal media controls (Windows SMTC), synced lyrics (LRCLIB), live mic/camera privacy indicators, unified OSD, file drop shelf, and focus timer.
- **Control Center** flyout with master volume, **per-app WASAPI audio mixing**, audio output switching, monitor brightness (WMI + DDC/CI), and system quick toggles.
- **Quiet left-zone context:** Cove System Menu, active app quick actions (*Always on Top*, *Mute App*, *Close*), and instant `<5ms` DWM-cloaked workspaces.
- **Minimal floating bottom dock** with Smart Dodge, Always Visible, or Always Auto-Hide modes and a quadruple-safe native taskbar guard.

## 2. Audience & Usage Scene
- **Surface Mode:** `Operate` (daily-driver desktop chrome visible for 8+ hours per day).
- **User:** A Windows 11 power user with a **minimal desktop setup** who wants calm visual clarity, native `<15ms` utility access with zero WebView bloat, and a modular codebase they (or an agent) can extend without fragility.

## 3. Non-Negotiable Safety & Product Boundaries
1. **Never patch OS binaries or destructive registry keys** (`explorer.exe` stays untouched).
2. **Quadruple-safe taskbar & workspace restoration:** Whenever the native Windows taskbar is hidden or workspace windows are cloaked, they must be unconditionally restored on graceful exit, `ProcessExit`, unhandled exceptions, tray menu action, emergency hotkeys (`Ctrl+Alt+Shift+T` / `Ctrl+Alt+Shift+W`), and detached `Cove.Watchdog.exe` on force-kill.
3. **Zero fullscreen interference:** Automatically hide bar, Center Cove, and dock and pause animations (`0%` CPU) when a fullscreen game or video runs on that monitor.
4. **Resting minimalism:** Keep the idle desktop uncluttered. Never add search bars, news feeds, permanent multi-line widgets, or redundant system trays to the resting bars. Dense controls belong in on-demand flyouts.
5. **Module isolation:** One failing Win32 feature (e.g., DDC/CI on an unsupported display) must degrade gracefully inside its own module and never crash the shell.
