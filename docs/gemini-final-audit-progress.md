# Gemini Final Audit Progress Tracker

Branch: `gemini-final-audit` (base: `nectar-rc-lock-refresh` @ `1a8ef09e`, `main` preserved untouched).

## Checkpoints

| # | Scope | Commit | Status |
| --- | --- | --- | --- |
| 1 | Guard 18 unregistered `nectar_drop_*` invokes in `dropBridge.ts`, preserve NekoDrop companion + LocalSend fallback, enable Windows CI on `gemini-final-audit` | `9b684569` | Completed |
| 2 | Remove `GMAIL_OPERATION_LOCK` stall, make `gmail_status` passive, rollback partial keyring writes, lock-free `emit_bluebubbles_event`, `useGmailInbox` generation fencing (#31) | `3e1727ca` | Completed |
| 3 | Replace `SETTINGS_CACHE.try_lock()` in `orbit/hold.rs` with `AtomicBool`, port PR #40 wake/hook/appbar hardening while preserving `SystemCommand::PowerResumed` | `d163f5fa` | Completed |
| 4 | Port `notifications.rs` `StopSignal` Condvar + async `spawn_blocking` commands (#41), port `com_guard.rs` RAII COM/PropVariant guards across `audio_devices.rs`, `connections.rs`, `tray_icons.rs`, `wallpaper.rs` (#32) | `b8c79888` | Completed |
| 5 | Selectively port React error boundaries (`WidgetErrorBoundary` / `ShellErrorBoundary`) from #50 without risky automatic live-shell taskbar mutations | committed | Completed |
| 6 | Second audit pass (CPU/RAM/GPU/disk/security/reliability) + triage remaining pending/partial Stitch proposals | pending | Queued |
| 7 | Verify green Windows CI build + full test suite on `gemini-final-audit` and fix any failures | pending | Queued |
