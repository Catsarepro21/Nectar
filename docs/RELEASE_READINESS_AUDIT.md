# Nectar — Final Release Readiness Audit (`nectar-premium-ui`)

**Branch:** `nectar-premium-ui`
**Base:** `gemini-final-audit`
**Status:** Completed (static audit, behavioral/IPC regression tests, `tsc --noEmit`, `vite build`, and Windows CI verification)

## 1. Audit Scope & Completion Status

- [x] **IPC & Event Mapping Audit**: Cross-checked all 196 frontend `invoke()` calls against 225 `generate_handler![]` entries in `src-tauri/src/main_windows.rs` and `src-tauri/src/linux/app.rs`, plus Rust-to-frontend event emissions.
- [x] **Functional & Regression Audit (`nectar-premium-ui` vs `gemini-final-audit`)**:
  - Kinetic Orbit circular Alt+Tab (`src-tauri/src/orbit/hold.rs`, `src-tauri/src/orbit/input.rs`, `src/orbit-main.tsx`): verified Alt-hold, forward/reverse cycling, Alt-release commit, Escape/modifier cancel, and `shutdown_keyboard_hook()` cleanup.
  - Dock (`src/Dock.tsx`, `src/Dock.css`): verified magnification, auto-hide/visibility state machine, window previews, folder rename debouncing, and right-side utility cluster (`open_tray_from_button`, `open-notification-center`, clock/date).
  - Dynamic Island (`src/App.tsx`): verified expansion, navigation, quick media controls, and performance profile controls.
  - Windows-key search (`src-tauri/src/win_search.rs`, `src-tauri/src/hotkeys.rs`, `src/components/NotchSearch.tsx`): verified opt-in hook gating, solo tap vs `Win+<key>` shortcut preservation, and bounded local file search.
  - NekoDrop (`src-tauri/src/nekodrop_companion.rs`, `src/nectar-drop/CompanionPanel.tsx`): verified named-pipe one-shot IPC, Win32 Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), `stop_managed()` on exit/restart/ctrl-handler, and drag-and-drop handoff validation.
  - BlueBubbles & Gmail & SignalRGB (`src-tauri/src/integrations.rs`): verified cancelable Socket.IO stream with generation guard, Gmail OAuth PKCE + keyring + epoch guard, and SignalRGB `?-silentlaunch-` with `CREATE_NO_WINDOW`.
  - Clipboard & File Shelf (`src-tauri/src/clipboard_listener.rs`, `src-tauri/src/shelf.rs`, `src/components/NotchShelf.tsx`): verified privacy exclusion formats, bounded UTF-16 decode, `IDropTarget` registration, and `lastSavedJsonRef` write guard.
  - Calendar, Agenda, Timers & Hardware Monitor (`src-tauri/src/calendar_sync.rs`, `src-tauri/src/hardware_monitor.rs`): verified in-memory `LAST_SYNCED_MS` schedule check and demand-driven NVML/ACPI telemetry without idle polling.
  - Automatic Updater & Sleep/Wake/Shutdown Recovery (`src-tauri/src/updater.rs`, `src-tauri/src/display_wake_guard.rs`, `src-tauri/src/main_windows.rs`, `src-tauri/src/commands.rs`): verified fork update isolation, `RegisterPowerSettingNotification`/`WTSRegisterSessionNotification`, appbar unregistration, taskbar restoration, and exit cleanup.
- [x] **Production Bundle Isolation**: Verified `src/preview/*` and `mockTauri.ts` are isolated to `preview.html` and never imported by production entrypoints.
- [x] **Performance & Stitch PR Audit**: Verified PRs #17, #19, #31, #40, #41, #62, #64 are integrated; selectively ported remaining brightness write debouncing and settings self-write suppression from PR #59.

## 2. Verified Fixes Applied

1. **Fixed Broken Previous Track Button (`src/App.tsx`)**:
   - Replaced `invoke("media_prev")` (unregistered command) with `invoke("media_previous")` in the Dynamic Island quick media pocket so Previous Track works properly.
2. **Fixed Non-Reactive Performance Profile Selector (`src/App.tsx`)**:
   - Replaced `localStorage.getItem("nectar-perf-profile")` + no-op `setNectarMode((m) => m)` with reactive `perfProfile` state synced via `useSettingsSync("nectar-perf-profile")` so clicking Eco / Balanced / Turbo updates the active button immediately and stays in sync with Settings.
3. **Eliminated Continuous Synchronous Disk Writes on Brightness Changes (`src-tauri/src/commands.rs`, `src-tauri/src/main_windows.rs`)**:
   - Replaced per-tick `std::fs::write("last_brightness.txt", ...)` in `set_brightness` with 500ms trailing-edge debounced `schedule_brightness_save(app)` via `spawn_blocking`, plus `flush_pending_brightness_save(app_handle)` on `RunEvent::Exit`.
4. **Added `SETTINGS_CACHE` Fast-Path & Self-Write Watcher Guard (`src-tauri/src/commands.rs`, `src-tauri/src/state.rs`)**:
   - Added an early-return `SETTINGS_CACHE` equality check in `save_setting` before acquiring disk I/O, and tracked `LAST_SELF_SETTINGS_WRITE_MS` in `save_setting` and `reset_settings` so `run_settings_watcher_loop` skips redundant `settings.json` reads immediately after Nectar's own writes.
5. **Added Behavioral & IPC Regression Tests (`src/__tests__/releaseAuditRegressions.test.mjs`)**:
   - Automated check verifying every production `invoke()` target exists in `generate_handler![]`, no production file imports `src/preview/*`, `companionState` backoff/conflict invariants hold, and Dynamic Island regressions stay fixed.

## 3. Manual Windows Runtime Testing Checklist

Because this audit ran in a Linux container + Windows GitHub Actions build environment (without an interactive Windows desktop session), the following runtime behaviors should be spot-checked on a Windows machine:

- **Kinetic Orbit (`Alt+Tab`)**: Hold `Alt`, tap `Tab` forward and `Shift+Tab` backward, release `Alt` to commit focus; verify `Esc` cancels without switching and no stuck modifier keys remain after quitting.
- **Dock & Right-Side Utility Cluster**: Verify hover magnification, smart auto-hide/overlap hiding, window preview thumbnails, overflow/up-arrow menu, tray flyout button, notification center trigger, and clock/date pill.
- **Dynamic Island**: Verify Previous Track (`media_previous`), Play/Pause, Next Track, Eco/Balanced/Turbo profile switching, and brightness slider smoothness without disk stutter.
- **Win-Key Search**: Enable Win-key search in Settings, verify solo `Win` tap toggles search while `Win+E`, `Win+R`, `Win+L`, `Win+Shift+S`, and `Win+1..9` pass through normally.
- **NekoDrop**: Verify peer discovery, drag-and-drop handoff, accept/decline, and that `nekodrop.exe` terminates cleanly when Nectar exits or restarts.
- **Integrations**: Verify BlueBubbles notifications, Gmail OAuth connect/disconnect, and SignalRGB effect apply without stealing foreground focus.
- **Sleep / Wake / Shutdown**: Sleep and wake the PC with Nectar running and confirm Dock/Notch reposition cleanly; quit Nectar and verify the native Windows taskbar is restored.
