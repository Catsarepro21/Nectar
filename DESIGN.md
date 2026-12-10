# Nectar Design System — Tahoe Optical Glass

## Design Exploration (Google Stitch — Project `8378310616674240770`)

Three distinct visual directions were generated and evaluated in Google Stitch before implementation:

1. **Tahoe Optical Glass (Selected)** — Restrained alpine dark translucent glass (`rgba(12, 16, 26, 0.76)`) with directional 1px specular rim highlights, glacier-blue (`#60A5FA` / `#38BDF8`) accents, single-row floating notch pill navigation with overflow popover, floating pill dock with circular 4.5px running indicators, and frosted Settings/Calendar windows.
2. **Obsidian Precision Instrument** — Deeper smoked obsidian graphite (`#0B0D10`) with hairline chrome borders, warm amber (`#F59E0B`) precision accents, and monospace telemetry readouts. *Borrowed:* crisp `tabular-nums` telemetry discipline.
3. **Frost Mist Luminous** — High-luminance frosted translucent mist glass with daylight cobalt (`#007AFF`) accents and soft ambient shadows. *Borrowed:* full light-mode token parity.

### Why Tahoe Optical Glass Won
- Directly captures Apple's Liquid Glass and macOS Tahoe aesthetic while remaining legible over any Windows wallpaper.
- Eliminates all generic AI-purple gradients (`#a78bfa` / `#7c3aed`) and harsh solid-white active pills on dark surfaces.
- Scales naturally across every Nectar window: Notch, Dock, Settings, Calendar, and HUD Overlays.

## Color Roles

| Token | Dark Mode | Light Mode | Role |
|---|---|---|---|
| `--tahoe-glass` | `rgba(12, 16, 26, 0.78)` | `rgba(246, 249, 255, 0.80)` | Primary floating shell surface (Notch, Dock, Overlays) |
| `--tahoe-window` | `rgba(14, 18, 28, 0.90)` | `rgba(244, 247, 252, 0.92)` | Application windows (Settings, Calendar) |
| `--tahoe-sidebar` | `rgba(9, 13, 22, 0.62)` | `rgba(232, 238, 248, 0.66)` | Frosted recessed sidebar |
| `--tahoe-card` | `rgba(255, 255, 255, 0.055)` | `rgba(255, 255, 255, 0.72)` | Elevated glass cards & grouped controls |
| `--tahoe-card-hover` | `rgba(255, 255, 255, 0.095)` | `rgba(15, 23, 42, 0.06)` | Interactive hover state |
| `--tahoe-rim-top` | `rgba(255, 255, 255, 0.28)` | `rgba(255, 255, 255, 0.92)` | Directional 1px top specular highlight |
| `--tahoe-rim-edge` | `rgba(255, 255, 255, 0.11)` | `rgba(15, 23, 42, 0.11)` | Hairline structural glass border |
| `--tahoe-accent` | `#60A5FA` | `#007AFF` | Primary interactive & active focus accent |
| `--tahoe-accent-soft` | `rgba(96, 165, 250, 0.20)` | `rgba(0, 122, 255, 0.14)` | Active glass tile tint (replaces harsh white pills) |
| `--tahoe-ink` | `#F8FAFC` | `#0F172A` | Primary text |
| `--tahoe-muted` | `rgba(226, 232, 240, 0.64)` | `rgba(15, 23, 42, 0.60)` | Secondary labels & metadata |

## Typography & Spacing
- **Font Stack**: `"SF Pro Text", "Segoe UI Variable Text", "Inter", system-ui, sans-serif`
- **Telemetry & Clocks**: `font-variant-numeric: tabular-nums` on all clocks, slider readouts, CPU/GPU/RAM metrics, and badges.
- **Spacing Rhythm**: 4px base unit (`4 / 8 / 12 / 16 / 20 / 24px`).
- **Radii**: Dock shell `22px`, Notch expanded `24px`, Windows `16px`, Cards `14px`, Pills/Segmented controls `10px / 999px`.

## Performance & Motion Discipline
- Zero continuous/infinite CSS animations at idle (`shelf-drop-pulse`, `popup-pulse`, idle radar loops, and infinite marquee loops removed).
- Static multi-layer CSS specular gradients instead of per-frame refraction shaders.
- GPU-composited transitions (`transform`, `opacity`, `background-color`) with `cubic-bezier(0.22, 1, 0.36, 1)`.
- Full `prefers-reduced-motion: reduce` and `.gaming-mode` support.
