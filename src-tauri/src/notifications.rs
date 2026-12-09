//! Permission-based local Windows notification capture using the documented
//! WinRT `Windows.UI.Notifications.Management.UserNotificationListener` API.
//!
//! Security & privacy guarantees:
//! - Requires explicit OS user permission (`RequestAccessAsync`) and explicit app opt-in.
//! - Never scrapes undocumented Windows notification databases (e.g. wpndatabase.db).
//! - Never persists or logs notification bodies or verification codes to disk.
//! - Demand-driven fetch + native dismissal (`RemoveNotification`), plus safe window activation.

use serde::Serialize;

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct NativeNotification {
    pub id: String,
    pub native_id: u32,
    pub app_name: String,
    pub app_id: String,
    pub title: String,
    pub body: String,
    pub timestamp_ms: u64,
}

#[derive(Debug, Clone, Serialize)]
pub struct NotificationAccessState {
    pub status: String, // "allowed" | "denied" | "unspecified" | "unsupported"
    pub message: Option<String>,
}

#[derive(Debug, Default)]
pub(crate) struct NotificationLeaseState {
    leases: std::collections::HashSet<String>,
    last_snapshot: Option<Vec<NativeNotification>>,
}

impl NotificationLeaseState {
    fn acquire(&mut self, label: &str) -> (crate::types::LeaseTransition, Option<Vec<NativeNotification>>) {
        let was_empty = self.leases.is_empty();
        self.leases.insert(label.to_string());
        if was_empty {
            (crate::types::LeaseTransition::Started, None)
        } else {
            (crate::types::LeaseTransition::Retained, self.last_snapshot.clone())
        }
    }

    fn release(&mut self, label: &str) -> crate::types::LeaseTransition {
        let was_empty = self.leases.is_empty();
        self.leases.remove(label);
        if !was_empty && self.leases.is_empty() {
            self.last_snapshot = None;
            crate::types::LeaseTransition::Stopped
        } else if self.leases.is_empty() {
            crate::types::LeaseTransition::Idle
        } else {
            crate::types::LeaseTransition::Retained
        }
    }

    fn set_snapshot(&mut self, items: Vec<NativeNotification>) {
        if !self.leases.is_empty() {
            self.last_snapshot = Some(items);
        }
    }
}

static NOTIF_LEASE_STATE: std::sync::OnceLock<std::sync::Mutex<NotificationLeaseState>> =
    std::sync::OnceLock::new();

fn lease_state() -> &'static std::sync::Mutex<NotificationLeaseState> {
    NOTIF_LEASE_STATE.get_or_init(|| std::sync::Mutex::new(NotificationLeaseState::default()))
}

#[cfg(windows)]
mod imp {
    use super::{NativeNotification, NotificationAccessState};
    use std::ffi::c_void;
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Mutex};
    use std::thread::JoinHandle;
    use tauri::{AppHandle, Emitter};
    use windows::UI::Notifications::Management::{
        UserNotificationListener, UserNotificationListenerAccessStatus,
    };
    use windows::UI::Notifications::{KnownNotificationBindings, NotificationKinds};
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::WindowsAndMessaging::{
        IsWindow, SetForegroundWindow, ShowWindow, SW_RESTORE,
    };

    struct ListenerHandle {
        stop: Arc<AtomicBool>,
        thread: JoinHandle<()>,
    }

    static LISTENER: Mutex<Option<ListenerHandle>> = Mutex::new(None);

    fn map_access(status: UserNotificationListenerAccessStatus) -> NotificationAccessState {
        match status {
            UserNotificationListenerAccessStatus::Allowed => NotificationAccessState {
                status: "allowed".to_string(),
                message: None,
            },
            UserNotificationListenerAccessStatus::Denied => NotificationAccessState {
                status: "denied".to_string(),
                message: Some(
                    "Notification access denied in Windows Settings > Privacy & security > Notifications"
                        .to_string(),
                ),
            },
            _ => NotificationAccessState {
                status: "unspecified".to_string(),
                message: Some("Notification access has not been granted yet".to_string()),
            },
        }
    }

    pub fn get_access_status() -> NotificationAccessState {
        match UserNotificationListener::Current() {
            Ok(listener) => match listener.GetAccessStatus() {
                Ok(status) => map_access(status),
                Err(_) => NotificationAccessState { status: "unsupported".into(), message: Some("Could not query Windows notification access".into()) },
            },
            Err(_) => NotificationAccessState {
                status: "unsupported".to_string(),
                message: Some("UserNotificationListener is unavailable on this system".to_string()),
            },
        }
    }

    pub fn request_access() -> Result<NotificationAccessState, String> {
        let listener = UserNotificationListener::Current()
            .map_err(|_| "UserNotificationListener is unavailable".to_string())?;
        let op = listener
            .RequestAccessAsync()
            .map_err(|_| "Could not request Windows notification permission".to_string())?;
        let status = op
            .get()
            .map_err(|_| "Windows notification permission request failed".to_string())?;
        Ok(map_access(status))
    }

    pub fn fetch_notifications() -> Result<Vec<NativeNotification>, String> {
        let listener = UserNotificationListener::Current()
            .map_err(|_| "UserNotificationListener is unavailable".to_string())?;
        if !matches!(listener.GetAccessStatus(), Ok(UserNotificationListenerAccessStatus::Allowed)) {
            return Err("Notification permission not granted".to_string());
        }

        let op = listener
            .GetNotificationsAsync(NotificationKinds::Toast)
            .map_err(|_| "Could not query Windows notifications".to_string())?;
        let list = op
            .get()
            .map_err(|_| "Failed to read Windows notifications".to_string())?;

        let binding_name = KnownNotificationBindings::ToastGeneric()
            .map_err(|_| "ToastGeneric binding unavailable".to_string())?;

        let mut results = Vec::new();
        let count = list.Size().unwrap_or(0).min(40);
        for idx in 0..count {
            let Ok(un) = list.GetAt(idx) else { continue };
            let native_id = un.Id().unwrap_or(0);
            let app_info = un.AppInfo().ok();
            let app_name = app_info
                .as_ref()
                .and_then(|ai| ai.DisplayInfo().ok())
                .and_then(|di| di.DisplayName().ok())
                .map(|s| s.to_string_lossy())
                .filter(|s| !s.trim().is_empty())
                .unwrap_or_else(|| "Windows".to_string());
            let app_id = app_info
                .as_ref()
                .and_then(|ai| ai.AppUserModelId().ok())
                .map(|s| s.to_string_lossy())
                .unwrap_or_default();

            let mut texts: Vec<String> = Vec::new();
            if let Ok(notif) = un.Notification() {
                if let Ok(visual) = notif.Visual() {
                    if let Ok(binding) = visual.GetBinding(&binding_name) {
                        if let Ok(elems) = binding.GetTextElements() {
                            let tcount = elems.Size().unwrap_or(0).min(6);
                            for t_idx in 0..tcount {
                                if let Ok(el) = elems.GetAt(t_idx) {
                                    if let Ok(txt) = el.Text() {
                                        let s = txt.to_string_lossy().trim().to_string();
                                        if !s.is_empty() {
                                            texts.push(s);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }

            let title = texts.first().cloned().unwrap_or_else(|| app_name.clone());
            let body = if texts.len() > 1 {
                texts[1..].join(" — ")
            } else {
                String::new()
            };

            // Windows DateTime is 100ns ticks since 1601-01-01; convert to Unix ms safely.
            let timestamp_ms = un
                .CreationTime()
                .ok()
                .map(|dt| {
                    let unix_100ns = dt.UniversalTime.saturating_sub(116_444_736_000_000_000);
                    (unix_100ns.max(0) / 10_000) as u64
                })
                .unwrap_or(0);

            results.push(NativeNotification {
                id: format!("win-{native_id}"),
                native_id,
                app_name,
                app_id,
                title,
                body,
                timestamp_ms,
            });
        }
        results.sort_by(|a, b| b.timestamp_ms.cmp(&a.timestamp_ms));
        Ok(results)
    }

    pub fn dismiss_notification(native_id: u32) -> Result<(), String> {
        let listener = UserNotificationListener::Current()
            .map_err(|_| "UserNotificationListener is unavailable".to_string())?;
        if !matches!(listener.GetAccessStatus(), Ok(UserNotificationListenerAccessStatus::Allowed)) {
            return Ok(());
        }
        listener
            .RemoveNotification(native_id)
            .map_err(|_| "Could not dismiss Windows notification".to_string())
    }

    /// Starts or stops an opt-in, low-overhead event-aware sync loop that only runs
    /// when Windows notification permission is granted and at least one window holds a lease.
    pub fn set_enabled(app: AppHandle, window_label: &str, enabled: bool) -> Result<bool, String> {
        if !enabled {
            return Ok(release_lease(window_label));
        }

        let mut slot = LISTENER
            .lock()
            .map_err(|_| "Notification listener lock poisoned".to_string())?;

        if slot.is_some() {
            let snapshot = {
                let mut state = super::lease_state()
                    .lock()
                    .map_err(|_| "Notification lease lock poisoned".to_string())?;
                let (_, snap) = state.acquire(window_label);
                snap
            };
            drop(slot);
            if let Some(items) = snapshot {
                let _ = app.emit_to(window_label, "native-notifications-sync", &items);
            }
            return Ok(true);
        }

        let listener = UserNotificationListener::Current()
            .map_err(|_| "UserNotificationListener is unavailable".to_string())?;
        if !matches!(listener.GetAccessStatus(), Ok(UserNotificationListenerAccessStatus::Allowed)) {
            return Ok(false);
        }

        let stop = Arc::new(AtomicBool::new(false));
        let stop_flag = Arc::clone(&stop);

        let thread = std::thread::Builder::new()
            .name("nectar-win-notif".to_string())
            .spawn(move || {
                let mut seen_ids: std::collections::HashSet<u32> = std::collections::HashSet::new();
                while !stop_flag.load(Ordering::SeqCst) {
                    if let Ok(items) = fetch_notifications() {
                        let current_ids: std::collections::HashSet<u32> =
                            items.iter().map(|n| n.native_id).collect();
                        if current_ids != seen_ids {
                            seen_ids = current_ids;
                            if let Ok(mut state) = super::lease_state().lock() {
                                state.set_snapshot(items.clone());
                            }
                            let _ = app.emit("native-notifications-sync", &items);
                        }
                    }
                    // Interruptible 4-second cadence when enabled (zero work when disabled or fullscreen).
                    for _ in 0..16 {
                        if stop_flag.load(Ordering::SeqCst) {
                            break;
                        }
                        std::thread::sleep(std::time::Duration::from_millis(250));
                    }
                }
            })
            .map_err(|e| e.to_string())?;

        if let Ok(mut state) = super::lease_state().lock() {
            let _ = state.acquire(window_label);
        }
        *slot = Some(ListenerHandle { stop, thread });
        Ok(true)
    }

    pub fn release_lease(window_label: &str) -> bool {
        let mut slot = match LISTENER.lock() {
            Ok(g) => g,
            Err(e) => e.into_inner(),
        };
        let transition = {
            let mut state = super::lease_state().lock().unwrap_or_else(|e| e.into_inner());
            state.release(window_label)
        };
        let handle_to_stop = if transition == crate::types::LeaseTransition::Stopped {
            slot.take()
        } else {
            None
        };
        let still_active = slot.is_some();
        drop(slot);
        if let Some(handle) = handle_to_stop {
            handle.stop.store(true, Ordering::SeqCst);
            let _ = handle.thread.join();
        }
        still_active
    }

    pub fn activate(hwnd_raw: isize) -> Result<bool, String> {
        if hwnd_raw != 0 {
            let hwnd = HWND(hwnd_raw as *mut c_void);
            unsafe {
                if IsWindow(Some(hwnd)).as_bool() {
                    let _ = ShowWindow(hwnd, SW_RESTORE);
                    let _ = SetForegroundWindow(hwnd);
                    return Ok(true);
                }
            }
        }
        Ok(false)
    }
}

#[cfg(not(windows))]
mod imp {
    use super::{NativeNotification, NotificationAccessState};
    use tauri::AppHandle;

    pub fn get_access_status() -> NotificationAccessState {
        NotificationAccessState {
            status: "unsupported".to_string(),
            message: Some("Native Windows UserNotificationListener is only available on Windows".to_string()),
        }
    }
    pub fn request_access() -> Result<NotificationAccessState, String> {
        Ok(get_access_status())
    }
    pub fn fetch_notifications() -> Result<Vec<NativeNotification>, String> {
        Ok(Vec::new())
    }
    pub fn dismiss_notification(_native_id: u32) -> Result<(), String> {
        Ok(())
    }
    pub fn set_enabled(_app: AppHandle, window_label: &str, enabled: bool) -> Result<bool, String> {
        if !enabled {
            release_lease(window_label);
        }
        Ok(false)
    }
    pub fn release_lease(window_label: &str) -> bool {
        let mut state = super::lease_state().lock().unwrap_or_else(|e| e.into_inner());
        state.release(window_label);
        !state.leases.is_empty()
    }
    pub fn activate(_hwnd_raw: isize) -> Result<bool, String> {
        Ok(false)
    }
}

pub fn release_window_lease(label: &str) {
    let _ = imp::release_lease(label);
}

#[tauri::command]
pub fn get_notification_access_status() -> NotificationAccessState {
    imp::get_access_status()
}

#[tauri::command]
pub fn request_notification_access() -> Result<NotificationAccessState, String> {
    imp::request_access()
}

#[tauri::command]
pub fn get_native_notifications() -> Result<Vec<NativeNotification>, String> {
    imp::fetch_notifications()
}

#[tauri::command]
pub fn dismiss_native_notification(native_id: u32) -> Result<(), String> {
    imp::dismiss_notification(native_id)
}

#[tauri::command]
pub fn set_native_notifications_enabled(
    app: tauri::AppHandle,
    window: tauri::WebviewWindow,
    enabled: bool,
) -> Result<bool, String> {
    imp::set_enabled(app, window.label(), enabled)
}

#[tauri::command]
pub fn activate_notification_source(hwnd: isize) -> Result<bool, String> {
    imp::activate(hwnd)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::types::LeaseTransition;

    fn sample_notif(id: u32) -> NativeNotification {
        NativeNotification {
            id: format!("win-{id}"),
            native_id: id,
            app_name: "Outlook".to_string(),
            app_id: "outlook".to_string(),
            title: "Code".to_string(),
            body: "123456".to_string(),
            timestamp_ms: 1700000000000,
        }
    }

    #[test]
    fn notification_lease_state_tracks_windows_and_replays_snapshot() {
        let mut state = NotificationLeaseState::default();
        assert_eq!(state.acquire("main"), (LeaseTransition::Started, None));
        let snap = vec![sample_notif(42)];
        state.set_snapshot(snap.clone());

        // Idempotent re-acquire by primary keeps 1 lease and replays snapshot.
        assert_eq!(state.acquire("main"), (LeaseTransition::Retained, Some(snap.clone())));
        assert_eq!(state.leases.len(), 1);

        // Secondary acquires: 1 -> 2 and receives snapshot replay.
        assert_eq!(state.acquire("main-monitor2"), (LeaseTransition::Retained, Some(snap)));
        assert_eq!(state.leases.len(), 2);

        // Secondary releases: 2 -> 1, snapshot stays cached.
        assert_eq!(state.release("main-monitor2"), LeaseTransition::Retained);
        assert!(state.last_snapshot.is_some());

        // Primary releases: 1 -> 0, snapshot cleared.
        assert_eq!(state.release("main"), LeaseTransition::Stopped);
        assert!(state.leases.is_empty());
        assert!(state.last_snapshot.is_none());
    }

    #[test]
    fn release_window_lease_handles_abrupt_destroy() {
        {
            let mut state = lease_state().lock().unwrap_or_else(|e| e.into_inner());
            state.leases.clear();
            let _ = state.acquire("main");
            let _ = state.acquire("main-monitor2");
            state.set_snapshot(vec![sample_notif(7)]);
        }

        release_window_lease("main-monitor2");
        {
            let state = lease_state().lock().unwrap_or_else(|e| e.into_inner());
            assert_eq!(state.leases.len(), 1);
            assert!(state.leases.contains("main"));
            assert!(state.last_snapshot.is_some());
        }

        release_window_lease("main");
        {
            let state = lease_state().lock().unwrap_or_else(|e| e.into_inner());
            assert!(state.leases.is_empty());
            assert!(state.last_snapshot.is_none());
        }
    }
}
