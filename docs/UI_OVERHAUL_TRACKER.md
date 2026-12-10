# Nectar Visual Overhaul Progress Tracker

- **Repository**: `Catsarepro21/Nectar`
- **Base Branch**: `gemini-final-audit` (`b7a67a0fa0f05e686707b42f31734bd625a49da0`)
- **Feature Branch**: `nectar-premium-ui`
- **Design System**: **Tahoe Optical Glass** (selected from 3 Google Stitch directions in project `8378310616674240770`)

## Phase Checklist
- [x] **Phase 1**: Full repository audit & branch setup (`nectar-premium-ui`)
- [x] **Phase 2**: Browser preview harness (`preview.html`, `src/preview/mockTauri.ts`) & 12 BEFORE baseline screenshots
- [x] **Phase 3**: Google Stitch design exploration (3 distinct directions) & `DESIGN.md` specification
- [x] **Phase 4**: Iteration 1 — Full Tahoe Optical Glass design system (`src/tahoe.css`), single-row Notch segmented pill navigation + `More` popover, floating Dock restoration, Settings & Calendar overhaul
- [x] **Phase 5**: Iteration 2 — Visual screenshot audit & fixes (Command Center active tile subtitle contrast, 2-column compact `More` popover, full integration previews, Dock specular lip & running dot centering, Calendar toolbar non-truncation)
- [x] **Phase 6**: Iteration 3 — Final polish (glacier-blue Hardware Monitor progress bars, Notification Center access status mock, Calendar `.cw-primary` glass buttons & ms task timestamps, updated `scripts/test-features.mjs` geometry test)
- [x] **Phase 7**: GitHub Actions Playwright screenshot workflow (`.github/workflows/ui-screenshots.yml`) & Windows CI branch enablement (`.github/workflows/windows-dev.yml`)
- [ ] **Phase 8**: Push commits to GitHub, verify passing Windows CI + Playwright CI, confirm downloadable `Nectar-Dev.exe` artifact

## Iteration Audit Summary
1. **Iteration 1 (Architectural Overhaul)**:
   - Replaced the cramped 2-row × 6-column truncated Notch header (`tabHeaderHeight: 64`) with a single-row segmented pill bar (`tabHeaderHeight: 44`) showing 5 crisp primary tabs (`Status`, `Controls`, `Alerts`, `Music`, `Calendar`) plus a `More` overflow popover and Settings button.
   - Removed the clipped purple ambient seam in Music, replaced blinding white Command Center tiles with luminous glacier-blue glass tiles, restored a floating rounded-pill Dock with 4.5px circular running dots, replaced the AI-purple Settings Live Preview wallpaper with alpine twilight glass, and removed unnecessary continuous idle animations.
2. **Iteration 2 (Contrast, Spacing & Overflow Refinement)**:
   - Fixed Command Center active tile subtitle/chevron contrast on glacier-blue glass.
   - Converted `.tahoe-more-menu` to a 2-column compact grid (`264px` wide) so all 6 secondary panels fit without clipping inside compact notch heights.
   - Refined Dock padding (`8px 15px 12px`) and top specular rim highlight.
   - Enabled Calendar toolbar wrapping so `December 2026` never truncates.
3. **Iteration 3 (Final Micro-Polish & Test Alignment)**:
   - Replaced legacy purple gradient in `.hw-bar span` with Tahoe glacier-blue (`#0ea5e9` → `#60a5fa`).
   - Styled Calendar `.cw-primary` (`+ New event`, `Open day ›`) as glacier-blue glass pills and fixed mock task due timestamps to milliseconds (`Dec 11`, `Dec 12`).
   - Updated `get_notification_access_status` mock shape (`{ status: "allowed" }`) so Notification Center renders cleanly without the permission gate.
   - Updated `scripts/test-features.mjs` to assert the new 44px single-row tab header and `src/tahoe.css` invariants.
