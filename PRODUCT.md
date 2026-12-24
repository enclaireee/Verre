# Verre — Product Truth (`PRODUCT.md`)

> Maintained per `pbakaus/impeccable` conventions. Any contributor or AI agent modifying this project must honor these boundaries.

## 1. Purpose
**Verre** is a free, local, modular Windows 11 desktop shell companion built on C# / WPF (.NET 8). It replaces visual clutter with a cohesive, whisper-quiet **macOS-inspired minimal top bar** and **floating bottom dock** (safely replacing the native Windows taskbar), paired with genuine Windows-native utilities:
- Living center notch for universal media controls (Windows SMTC) and synced lyrics (LRCLIB).
- On-demand Control Center flyout with master volume, **per-app WASAPI audio mixing**, monitor brightness (WMI + DDC/CI), and system quick toggles.
- Quiet left-zone context: active app quick actions (*Always on Top*, *Mute App*, *Close*) and Windows 11 Virtual Desktop switching.
- Minimal floating bottom dock with Smart Dodge, Always Visible, or Always Auto-Hide modes and a triple-safe native taskbar guard.

## 2. Audience & Usage Scene
- **Surface Mode:** `Operate` (daily-driver desktop chrome visible for 8+ hours per day).
- **User:** A Windows 11 power user with a **very minimal desktop setup** who wants calm visual clarity, fast (<200ms) access to media/audio/apps, and a modular codebase they (or another agent) can tweak and extend without fragility.

## 3. Non-Negotiable Safety & Product Boundaries
1. **Never patch OS binaries or destructive registry keys** (`explorer.exe` stays untouched).
2. **Triple-safe taskbar restoration:** Whenever the native Windows taskbar is hidden, it must be unconditionally restored on graceful exit, `ProcessExit`, unhandled exceptions, tray menu action, and emergency hotkey (`Ctrl+Alt+Shift+T`).
3. **Zero fullscreen interference:** Automatically hide bar and dock and pause animations (`~0%` CPU) when a fullscreen game or video runs on that monitor.
4. **Resting minimalism:** Keep the idle desktop uncluttered. Never add search bars, news feeds, permanent multi-line widgets, or redundant system trays to the resting bars. Dense controls belong in on-demand flyouts.
5. **Module isolation:** One failing Win32 feature (e.g., DDC/CI on an unsupported display) must degrade gracefully inside its own module and never crash the shell.
