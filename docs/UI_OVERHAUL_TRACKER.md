# Nectar — Dynamic Fluid Ribbon UI Overhaul Tracker

- **Repository**: `Catsarepro21/Nectar`
- **Branch**: `nectar-premium-ui` (base: `gemini-final-audit`)
- **Design System**: Dynamic Fluid Ribbon (`Deep Abyssal Glass` default dark + `Daylight Sea Glass` light)
- **Google Stitch Project**: `projects/3579106503039443883` (*Abyssal Fluid Shell* `assets/fe871e3595474c4ea0bcb1af414d4914`)

## Completed Work & Checkpoints

### 1. Design System & Google Stitch Integration
- Translated all 7 Nano Banana Round 6/7 reference sheets into `DESIGN.md` and `src/tahoe.css`:
  - **Deep Abyssal Glass (Dark)**: `#05151d` / `rgba(10, 26, 34, 0.78)` sculpted glass, `#18b8c0` / `#2dd4bf` / `#50d9e1` aqua-teal accents, `#eaf4f8` ink, static 1px specular rim highlights.
  - **Daylight Sea Glass (Light)**: `rgba(232, 246, 248, 0.78)` sea-glass surfaces, `#0e9aa3` / `#14b8a6` / `#0d9488` accents, `#0f242c` ink.
- Generated Stitch component layouts (`b5a371751a75417aae051daba282d8ad` for Dynamic Island & Control Center; `1e4c046e9b3146d7b0ea472c445c1971` for Floating Dock & Kinetic Orbit).

### 2. Surface Implementations
- **Dynamic Island (`src/App.tsx`, `src/tahoe.css`)**:
  - Contextual priority header strip (`.dfr-island-header`) above clickable pill-shaped segmented navigation (`Status`, `Controls`, `Alerts`, `Music`, `Calendar`, plus `... More` overflow popover for `Hardware`, `Search`, `Shelf`, `Clipboard`, `Integrations`, `Drop`).
  - Eliminated truncated tab labels and horizontal crowding.
- **Control Center (`src/App.tsx`, `src/tahoe.css`)**:
  - Continuous Sculpted Fluid Ribbon pockets: Connectivity & Sharing, Audio & Display sliders, embedded Media Playback controls, `Eco` / `Balanced` / `Turbo` Performance Profiles, Telemetry / NekoDrop / Settings footer.
- **Floating Dock (`src/Dock.tsx`, `src/Dock.css`, `src/tahoe.css`)**:
  - Continuous sculpted glass ribbon with colorful, evenly sized app icons, smooth hover magnification, running indicators, multi-window preview popovers, transfer progress, and light/dark parity.
- **Circular Alt+Tab (`src/orbit-main.tsx`, `src/orbit.css`)**:
  - Kinetic Orbit layout with transparent desktop background, thin sculpted aqua-teal orbital ring, adaptive radius (`36%`–`41.5%`) for up to 12 apps, highlighted active node, and centered live window preview card.
- **Search & Productivity (`src/components/NotchSearch.tsx`)**:
  - Spotlight-style search bar expanding into 2-column productivity layout: Applications, Clipboard History (with one-click Copy), Today's Agenda, Focus Timer (circular SVG progress ring), and File Shelf (`NekoDrop All`).
- **Native Settings (`src/settings/AppearanceTab.tsx`, `src/theme.ts`, `src/locales/en.json`)**:
  - Added 3 visual Theme Preview Cards (`Daylight Sea Glass`, `Deep Abyssal Glass`, `Adaptive Auto`) and the `Lightweight Material` performance toggle.

### 3. Performance Audit (Investigating 9.42% Unidentified WebView2 CPU)
- Audited `requestAnimationFrame` loops, `setInterval` timers, CSS `infinite` animations, `backdrop-filter` layers (59 rules), and multi-window WebView2 instances (`webview_lifecycle.rs`, `orbit.rs`, `services.rs`).
- **Fixes Applied**:
  1. Gated `Visualizer` `audio-visualization` updates in `src/App.tsx` on `!document.hidden && !isSurfacePaused()` so hidden/background windows perform zero canvas/rAF work.
  2. Flattened `backdrop-filter` to outer shell containers only (`tahoe.css`), eliminating nested compositor blur passes on child pockets and cards.
  3. Added **Lightweight Material** (`lightweight-material` class + `nectar-lightweight-material` setting) and Eco profile (`data-perf-profile="eco"`) to disable `backdrop-filter` cleanly on demand.
  4. Kept all glass specular highlights and fluid contours static (zero continuous background animations).
- *Note*: Actual Windows Task Manager / ETW CPU% measurement on native `WebView2` requires running `Nectar-Dev.exe` on Windows (see checklist below).

### 4. Three-Pass Visual Verification (Playwright Preview Harness)
- **Pass 1**: Initial Dynamic Fluid Ribbon implementation across 18 scenarios (dark/light, `abyssal`/`seaday`/`busy` wallpapers, Orbit, Search & Productivity, Settings, Calendar, Dock).
- **Pass 2**: Fixed settings gear alignment, active Control Center tile contrast, slider fills, and dock preview tooltip background; identified Music height/glow clipping, Search File Shelf clipping, Clipboard seeding race, and Calendar toolbar truncation.
- **Pass 3**: Increased Music (`176px`/`156px`) & Search (`458px`) heights, masked `.notch-ambient-glow img` to `100%` width, widened Calendar preview frame (`820px`), added `is_splash_finished` + `clipboard-updated` + `native-notifications-sync` mock events, and verified `1920x1080` (`scale=1`) and `1280x800` (`scale=2`).
- **Pass 4 & Pass 5 (Final Human-Designed Visual Polish)**:
  - Shifted dark glass from overly teal-tinted surfaces to neutral obsidian glass (`rgba(18, 21, 27, 0.78)`) with restrained sea-glass aqua accents (`#2f9ea6`).
  - Replaced white-plastic light mode with translucent **Daylight Sea Glass** (`rgba(196, 228, 234, 0.52)`) across Notch, Dock, Control Center, Orbit, and Settings.
  - Removed glowing status dots (`.dfr-context-dot`), cyan neon outlines (Orbit selection, Search bar, Control Center tiles, Theme/Style cards), and decorative header pill borders.
  - Added tactile glass sliders (recessed groove + frosted circular thumb knob), restrained Music atmospheric tint (`opacity: 0.12`), and understated Dock running indicators.
  - Updated `scripts/test-features.mjs` (`tabHeaderHeight = 76`, `PAGE_SIZE = 12`) and `.github/workflows/ui-screenshots.yml` (`18` screenshots).

## Manual Windows Runtime Testing Checklist
*(Browser Playwright previews verify layout, typography, colors, and component states; verify these native Windows behaviors on `Nectar-Dev.exe`)*:
1. **DWM / Transparency & Acrylic/Mica**: Confirm Dynamic Island, Dock, Control Center, and Settings render cleanly over bright, dark, and busy Windows 11 wallpapers without black corner artifacts or rectangular clipping.
2. **Idle CPU & Memory (`WebView2`)**: Open Task Manager -> expand `Nectar-Dev.exe` and inspect all child `Microsoft Edge WebView2` processes after 30s idle; verify total idle CPU stays `<1%` with `Lightweight Material` off and on.
3. **Kinetic Orbit Alt+Tab**: Hold `Alt`, tap `Tab` and `Shift+Tab` across 3, 6, 9, and 12 open windows; verify transparent background (zero full-screen dimming), smooth selection ring, and reliable window activation + hook cleanup on `Alt` release.
4. **Windows Key Search Activation**: Press `Win` / configured hotkey to open Spotlight Search, verify focus, app launch, clipboard history capture (`WM_CLIPBOARDUPDATE`), and `NekoDrop All` handoff.
5. **Integrations & Regression**: Verify NekoDrop device discovery/transfers, BlueBubbles/Gmail notifications, SignalRGB preset sync, Sleep/Wake recovery, and Auto-Updater check.
