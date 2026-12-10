# Gemini Final Audit Progress Tracker

Branch: `gemini-final-audit` (base: `nectar-rc-lock-refresh` @ `1a8ef09e`, `main` preserved untouched).

## Checkpoints

| # | Scope | Commit | Status |
| --- | --- | --- | --- |
| 1 | Guard 18 unregistered `nectar_drop_*` invokes in `dropBridge.ts`, preserve NekoDrop companion + LocalSend fallback, enable Windows CI on `gemini-final-audit` | `9b684569` | Completed |
| 2 | Remove `GMAIL_OPERATION_LOCK` stall, make `gmail_status` passive, rollback partial keyring writes, lock-free `emit_bluebubbles_event`, `useGmailInbox` generation fencing (#31) | `3e1727ca` | Completed |
| 3 | Replace `SETTINGS_CACHE.try_lock()` in `orbit/hold.rs` with `AtomicBool`, port PR #40 wake/hook/appbar hardening while preserving `SystemCommand::PowerResumed` | `d163f5fa` | Completed |
| 4 | Port `notifications.rs` `StopSignal` Condvar + async `spawn_blocking` commands (#41), port `com_guard.rs` RAII COM/PropVariant guards across `audio_devices.rs`, `connections.rs`, `tray_icons.rs`, `wallpaper.rs` (#32) | `b8c79888` | Completed |
| 5 | Port isolated `ShellErrorBoundary` / `WidgetErrorBoundary` across Notch, Dock, Orbit, and NekoDrop (#50) without risky live-shell taskbar mutations | `667e8b41` | Completed |
| 6 | Fix `performance_inspector.rs:503` sync caller after async `get_notification_access_status`, remove unnecessary `unsafe` warnings, document second-pass audit & Stitch triage | current | Completed |
| 7 | Wait for green Windows CI build + full test suite on `gemini-final-audit` | pending | In progress |

## Second-Pass Resource, Security & Reliability Audit

- **NekoDrop & Companion (`nekodrop_companion.rs`, `CompanionPanel.tsx`, `App.NectarBridge.cs`)**: Verified intact. On-demand launch from `current_exe()/companion/nekodrop.exe`, Windows Job Object (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`), `CREATE_SUSPENDED` + `AssignProcessToJobObject` + `ResumeThread`, `SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION`, `validate_handoff_paths` + `symlink_metadata` / `ReparsePoint` checks, and `MessageBox.Show` explicit confirmation all preserved and covered by `nectarDrop.test.mjs`.
- **Disk Writes**: `adaptive_controller.rs` writes atomically via temp file on explicit state changes only; `diagnostics.rs` batches log flushes every 10s (zero writes when queue empty); `commands.rs` `save_setting` skips writes when value is unchanged (`if settings.get(&key) == Some(&value) { return Ok(()); }`). No continuous idle disk-write loops found.
- **CPU / Polling**: `notifications.rs` 250ms sleep loop replaced with `StopSignal` Condvar wait; `orbit/hold.rs` keyboard hook fast-path now lock-free (`AtomicBool`); `hardware_monitor.rs` and `performance_inspector.rs` are demand-driven with no background threads; `performance_inspector.rs` already uses `sample_gpu_telemetry()` fast path.
- **COM / Memory**: `audio_devices.rs`, `connections.rs`, `tray_icons.rs`, `wallpaper.rs` now use RAII `ComGuard` / `CoTaskMemGuard` / `prop_variant_to_string`, closing leaked `PropVariantToStringAlloc` `PWSTR` and unpaired `CoInitializeEx` calls.
- **Remaining Pending/Partial Stitch Proposals Triage**:
  - **Incorporated / Rewritten on `gemini-final-audit`**: #15, #17, #19, #20, #31 (lock stall + passive status + hook fencing), #32 (core COM sites), #33, #40 (wake/hook/appbar), #41 (async commands + StopSignal), #50 (safe React error boundaries), #58, #59, #62, #63, #64, #66.
  - **Deferred pending physical Windows hardware testing**: #24/#46 (Liquid Glass compositor contrast), #25/#37 (multi-monitor DPI/preview sync), #28 (native toast source focus/batch dismiss), #29 (Orbit search/reusable WebView2), #34 (broad Notch/Dock animation rewrite), #35 (fuzzy search), #42 (dock shell bridge), #44 (Control Center subviews), #45 (multi-monitor window leases), #47/#49/#51/#53/#54/#56/#57/#60/#61 (UI/settings/a11y/WebView2 suspension).
  - **Deferred pending release infrastructure / Linux**: #6, #8, #9, #11, #12, #13 (signed release channel), #23 (Linux NetworkManager).
