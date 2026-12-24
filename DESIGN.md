# Verre — Design System (`DESIGN.md`)

> Visual world: **Tahoe Liquid Rim** | Mode: **Operate** | Grid: **4px base**

## 1. Visual World (Four Permitted Contributions)
Per Impeccable's Operate discipline, the visual world supplies only these four pillars:

1. **Typography**
   - Primary UI: `Segoe UI Variable Text` (5-step hierarchy: `11px` captions/keycaps, `12px` bar/row items, `13px` setting titles & body with `17–20px` line height, `16–18px` headings, `24–32px` live clock/timer display).
   - Display/Headings: `Segoe UI Variable Display` (SemiBold).
   - Monospace: `FontMono` (`Cascadia Code, Cascadia Mono, Consolas`) for shortcuts, paths, code previews, and color hex readouts.
   - Numerals: `Typography.NumeralAlignment="Tabular"` enforced on clock, volume %, brightness %, telemetry, and timestamps.
   - Icons: Unified `VerreIcons` 24×24 rounded-stroke (`1.65px`) vector `Path` geometry across EVERY window. Never mix legacy font glyphs or emoji as UI icons.

2. **Adaptive Palette, Native Control Eradication & Liquid Rim Material**
   - **Adaptive Glass Ground:** Sampled from desktop wallpaper luminance and dominant hue (muted saturation, high legibility). Dark wallpapers → smoked obsidian tint; light wallpapers → frosted pearl tint with live `ThemeApplied` DWM Acrylic refresh and WCAG-computed `AccentForegroundBrush` ink (`>= 4.5:1` contrast on every accent preset, including Monochrome).
   - **Always-Dark Hardware Notch Tokens:** Dedicated `NotchAccentBrush`, `NotchAccentSoftFill`, and `NotchSliderStyle` guarantee crisp legibility inside the obsidian Dynamic Island regardless of Light/Dark desktop polarity.
   - **Zero Native Win32/WPF Chrome Leaks:** Implicit global styles in `Tokens.xaml` theme every `ToolTip`, `ContextMenu`, `MenuItem`, `ScrollBar` (including inside `TextBox`), and `TextBox` selection brush into frosted Tahoe glass.
   - **True Rounded & Circular Clipping:** `VerreUiChrome.AttachRoundedClip` / `AttachCircularClip` apply live `RectangleGeometry` / `EllipseGeometry` clips so rounded images and the circular Color Picker loupe never bleed square corners.
   - **1px Directional Specular Rim & Top Catch-light:** Every glass surface carries a `1px` `SpecularRimBrush` and subtle `1px` `SpecularTopCatchBrush` without artificial vertical glare bands or double-stacked fills.
   - **Semantic State Colors Only:** Accent, Danger (`StateDangerBrush`), Success (`StateSuccessBrush`), Focus (`StateFocusBrush`).
   - **No nested cards:** Flyouts and Scratchpad use flat hairline dividers (`1px`) and clean spacing; Settings groups related rows into calm single-level containers with internal hairlines strictly between rows.

3. **Density & Concentric Geometry**
   - Base unit: **4px** (`4, 8, 12, 16, 20, 24`).
   - Top bar height: **30px** default (`24px` uniform bar pill buttons; `FrostedRail`, `FloatingIslands`, or `BareTransparent` with subtle optical `GlassNoiseBrush` micro-grain on floating pills).
   - Bottom dock: **36–38px** icon row inside a concentric floating capsule (`CornerRadius = 18`, hover halo `OuterRadius - 6`, feathered ambient shadow).
   - DWM Acrylic Flyouts & Overlays: Hardware `DWMWCP_ROUND` `8px` outer corners paired strictly with concentric `6px` inner rows/selection pills (`OuterRadius > InnerRadius`).
   - Formula: `OuterRadius = InnerRadius + Padding`.

4. **One Signature Move**
   - **The Living Center Notch:** Whisper-quiet when idle (minimal subtle pill or hidden until hovered/playing). When media plays or the user hovers/clicks, it expands downward via an **interruptible 120Hz damped spring** into a single cohesive media + synced-lyrics surface, retracting faster than it opens.

## 2. Motion Specification
| Interaction | Behavior | Timing / Physics |
| :--- | :--- | :--- |
| Hover highlight on bar/dock pills | Opacity & subtle background tint only (never shifts neighbors) | `120ms` ease-out |
| Dock icon lift | Child visual translates `-Y` and scales via Gaussian wave (hitbox stays fixed) | Damped spring (`stiffness: 340, damping: 31`) |
| Dock hover halo / tooltip glide | In-window liquid pill & label glide (`Precision: 0.05px`) | Damped spring (`stiffness: 440, damping: 36`) |
| Center Notch / Flyout Open | Interruptible damped spring from trigger anchor | `stiffness: 320, damping: 26` (~280–320ms) |
| Center Notch / Flyout Close | Faster retraction than entrance | `stiffness: 460, damping: 34` (~180ms) |
| Dock Smart Dodge | Smooth vertical slide below bottom edge | `stiffness: 360, damping: 32` |
| Reduce Motion | Instant subtle opacity fade (`120ms`), zero travel/overshoot | `SystemParameters.ClientAreaAnimation == false` |
| Idle / Fullscreen Budget | `SpringHost` detaches `CompositionTarget.Rendering` when settled | `0%` animation CPU at rest |

## 3. Token Architecture
All visual constants live in `src/Verre.DesignSystem/Tokens/Tokens.xaml` and are dynamically updated by `AdaptiveThemeManager` when wallpaper or `settings.json` changes. No feature module may hardcode hex colors, corner radii, or font families.
