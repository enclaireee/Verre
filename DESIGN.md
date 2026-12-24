# Verre — Design System (`DESIGN.md`)

> Visual world: **Tahoe Liquid Rim** | Mode: **Operate** | Grid: **4px base**

## 1. Visual World (Four Permitted Contributions)
Per Impeccable's Operate discipline, the visual world supplies only these four pillars:

1. **Typography**
   - Primary UI: `Segoe UI Variable Text` (12px bar items, 13px flyout controls, 11px captions/metadata).
   - Display/Headings: `Segoe UI Variable Display` (14–16px track titles, flyout headers, SemiBold).
   - Numerals: `Typography.NumeralAlignment="Tabular"` enforced on clock, volume %, brightness %, track timestamps.
   - Icons: `Segoe Fluent Icons` (13–15px) and single-weight vector `Path` geometry. Never use emoji as UI icons.

2. **Adaptive Palette & Liquid Rim Material**
   - **Adaptive Glass Ground:** Sampled from desktop wallpaper luminance and dominant hue (muted saturation, high legibility). Dark wallpapers → smoked obsidian tint (`#C8111318`); light wallpapers → frosted pearl tint (`#CCECEEF2`) with automatic foreground ink inversion (≥4.5:1 contrast).
   - **1px Directional Specular Rim:** Every glass surface (`GlassSurface`) carries a 1px `LinearGradientBrush` border (`#48FFFFFF` top-left → `#18FFFFFF` mid → `#10FFFFFF` bottom-right on dark; `#88FFFFFF` → `#24000000` on light) to catch light like bevelled glass without heavy drop shadows.
   - **Semantic State Colors Only:**
     - Playing / Active Accent: Adaptive wallpaper accent (fallback `#5BA4FF` on dark, `#0A66D6` on light)
     - Muted / Destructive: `#FF5C5C`
     - Charging / Healthy: `#34D399`
     - Do Not Disturb / Focus: `#8B7BFF`
   - **No nested cards:** Flyouts use flat hairline dividers (`1px`, 8–10% foreground ink) and clean spacing rather than cards inside cards.

3. **Density & Concentric Geometry**
   - Base unit: **4px**.
   - Top bar height: **32px** (`FloatingIslands`, `FrostedRail`, or `BareTransparent`, with subtle frozen `GlassNoiseBrush` optical micro-grain on floating pills).
   - Bottom dock: **38px** default icon row inside a concentric floating capsule (`FloatingCapsule`, `DockedGlass`, or `MinimalIcons`; default `CornerRadius = 18`, inner tile `CornerRadius = 12`).
   - Flyouts: `CornerRadius = 16`, inner row `CornerRadius = 10`, `Padding = 6`.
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
