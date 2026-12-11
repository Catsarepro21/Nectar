# Nectar — Dynamic Fluid Ribbon Design System

**Project:** Nectar (Windows Desktop Shell Enhancement — Tauri 2 + React + WebView2)  
**Design System:** Dynamic Fluid Ribbon  
**Stitch Project:** `Nectar — Dynamic Fluid Ribbon` (`projects/3579106503039443883`, Design Asset `assets/fe871e3595474c4ea0bcb1af414d4914` — *Abyssal Fluid Shell*)  
**Primary Theme (Default Dark):** Deep Abyssal Glass  
**Secondary Theme (Light):** Daylight Sea Glass  

---

## 1. Visual Philosophy

**Dynamic Fluid Ribbon** unifies every Nectar desktop surface—the Dynamic Island, Control Center, Floating Dock, Kinetic Orbit Alt+Tab Switcher, Spotlight Search & Productivity Overlay, Native Settings Window, and System Integrations—around **sculpted translucent aqua-teal glass**:

- **Sculpted Translucent Glass:** Continuous rounded shells with subtle 1px top/bottom specular rim highlights and soft optical depth shadows—never flat opaque rectangles, heavy neon glow, or permanently animated shader backgrounds.
- **Static Liquid Refraction:** Highlights and caustic rim gradients are **static** (`0` continuous idle animation loops) to preserve <1% idle CPU and minimal GPU compositing overhead.
- **Signature Nectar Aqua/Teal Material:** `#18B8C0` / `#2DD4BF` / `#50D9E1` in Deep Abyssal Glass and `#0E9AA3` / `#14B8A6` in Daylight Sea Glass, customizable without losing visual identity.
- **Flattened Glass Compositing:** Only the outer shell of a surface applies `backdrop-filter` blur; internal section pockets and cards use calm translucent fills (`rgba(...)`) and 1px hairline borders, avoiding nested `backdrop-filter` stacking.
- **Lightweight Material Mode:** Optional `nectar-lightweight-material` / `eco` mode cleanly disables `backdrop-filter` while preserving the exact Deep Abyssal / Daylight Sea Glass color palette and contrast.

---

## 2. Color & Material Tokens

### Deep Abyssal Glass (Default Dark)
| Token | Value | Usage |
| :--- | :--- | :--- |
| `--dfr-bg` | `rgba(10, 26, 34, 0.78)` | Primary shell surface |
| `--dfr-bg-elevated` | `rgba(15, 36, 46, 0.86)` | Expanded panels & popovers |
| `--dfr-pocket-bg` | `rgba(255, 255, 255, 0.06)` | Inset section pockets & cards |
| `--dfr-pocket-hover` | `rgba(255, 255, 255, 0.105)` | Interactive pocket hover |
| `--nectar-accent` | `#18b8c0` | Primary aqua-teal accent |
| `--dfr-aqua` | `#2dd4bf` | Secondary sea-glass highlight |
| `--dfr-aqua-bright` | `#50d9e1` | Active ring / slider fill / sparkline |
| `--nectar-text` | `#eaf4f8` | Primary high-contrast ink |
| `--nectar-text-muted` | `rgba(203, 224, 232, 0.76)` | Secondary labels & metadata |
| `--dfr-rim-top` | `rgba(200, 245, 250, 0.24)` | Top 1px specular edge |
| `--dfr-border` | `rgba(150, 220, 230, 0.16)` | Subtle sculpted outline |

### Daylight Sea Glass (Light)
| Token | Value | Usage |
| :--- | :--- | :--- |
| `--dfr-bg` | `rgba(232, 246, 248, 0.76)` | Primary light frosted sea-glass surface |
| `--dfr-bg-elevated` | `rgba(242, 251, 252, 0.88)` | Expanded panels & popovers |
| `--dfr-pocket-bg` | `rgba(255, 255, 255, 0.56)` | Inset section pockets & cards |
| `--dfr-pocket-hover` | `rgba(255, 255, 255, 0.76)` | Interactive pocket hover |
| `--nectar-accent` | `#0e9aa3` | Primary deep aqua accent |
| `--dfr-aqua` | `#14b8a6` | Secondary highlight |
| `--dfr-aqua-bright` | `#0d9488` | Active ring / slider fill / sparkline |
| `--nectar-text` | `#0f242c` | Primary crisp dark slate ink |
| `--nectar-text-muted` | `rgba(22, 54, 66, 0.72)` | Secondary labels & metadata |
| `--dfr-rim-top` | `rgba(255, 255, 255, 0.92)` | Top 1px white specular edge |
| `--dfr-border` | `rgba(14, 74, 88, 0.14)` | Subtle sculpted outline |

---

## 3. Typography & Layout Rules
- **Display / Headings:** `"Geist", "Segoe UI Variable Display", "Segoe UI", system-ui, sans-serif` (`font-weight: 600`, tight `-0.02em` tracking).
- **Body / Controls:** `"Inter", "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif` (`tabular-nums` for clocks, percentages, telemetry, and timers).
- **Radii:** Pill capsules `999px`; Shell frames `24px–28px`; Section pockets `16px–18px`; Action tiles `12px–14px`.

---

## 4. Surface Specifications

1. **Dynamic Island (`src/App.tsx`, `src/tahoe.css`)**
   - **Collapsed Idle:** Compact capsule (`10:42 AM`, Nectar droplet, `94%`, Wi-Fi).
   - **Now-Playing:** Album art, track · artist, waveform (only animated while visible + playing), play/pause.
   - **Expanded Hybrid Contextual Shell:** Single continuous glass capsule containing a **Contextual Priority Header Badge** (e.g., `Active Media • Golden Hour`, `Priority Alert`, `Upcoming Event`, `System Telemetry`) + **Pill-Shaped Segmented Navigation** (`Music`, `Alerts`, `Agenda`, `Hardware`, `Controls`, `Files`, plus `More` overflow). Zero truncated labels, zero detached panels.
2. **Control Center (`src/App.tsx`, `src/tahoe.css`)**
   - **Continuous Sculpted Fluid Ribbon:** Unified shell with flowing section pockets: Connectivity & Sharing (`Wi-Fi`, `Bluetooth`, `Focus Mode`, `NekoDrop`), Audio & Display (`Volume` + `Audio Output`, `Brightness`), Media Playback, Performance & Telemetry (`CPU`, `GPU`, `RAM`, `Temp` with SVG sparklines), Performance Profiles (`Eco`, `Balanced`, `Turbo`) + SignalRGB bar, and Settings launcher.
3. **Floating Dock (`src/Dock.tsx`, `src/Dock.css`)**
   - Continuous floating glass ribbon, colorful evenly-sized icons, smooth hover magnification, aqua-teal running indicator pills, multi-window count badges, window preview thumbnails popover, inline download/transfer progress pill, and minimized window thumbnails to the right of a vertical divider.
4. **Kinetic Orbit Circular Alt+Tab (`src/orbit-main.tsx`, `src/orbit.css`)**
   - Transparent desktop background (zero full-screen dimming, zero rectangular backdrop).
   - Thin sculpted glass orbital ring with adaptive radius/spacing (`3` to `12` apps), highlighted selected icon, and live window preview centered inside the ring.
5. **Spotlight Search & Productivity (`src/components/NotchSearch.tsx`, `src/components/panels.css`)**
   - Compact Spotlight-style bar expanding contextually into a 2-column productivity layout: Applications + Files & Documents + Clipboard History (`Copy`) on left; Today's Agenda + Focus Timer circular progress ring on right; File Shelf (`NekoDrop All`) along the bottom.
6. **Native Settings Window (`src/Settings.tsx`, `src/settings/AppearanceTab.tsx`, `src/Settings.css`)**
   - Categorized sidebar, visual theme preview cards (`Daylight Sea Glass`, `Deep Abyssal Glass`, `Adaptive Auto`), refraction/opacity/blur sliders, Lightweight Material toggle, integration status cards, and Update Management.
7. **Performance & Telemetry (`src/components/HardwareMonitor.tsx`, `src/components/PerformanceChart.tsx`)**
   - 4-up CPU/GPU/RAM/Temp sparklines, process inspector, fan/performance profiles (`Eco`, `Balanced`, `Turbo`), and bounded history.
