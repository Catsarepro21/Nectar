//! Permission-based local Windows notification capture using the documented
//! WinRT `Windows.UI.Notifications.Management.UserNotificationListener` API.
//!
//! Security & privacy guarantees:
//! - Requires explicit OS user permission (`RequestAccessAsync`) and explicit app opt-in.
//! - Never scrapes undocumented Windows notification databases (e.g. wpndatabase.db).
//! - Never persists or logs notification bodies or verification codes to disk.
//! - Demand-driven fetch + native dismissal (`RemoveNotification`), plus safe window activation.

use serde::Serialize;

#[derive(Debug, Clone, Serialize)]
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

#[derive(Debug, Clone, Serialize, PartialEq, Eq)]
pub struct DndState {
    pub active: bool,
    pub os_synced: bool,
    pub hint: Option<String>,
}

const DND_SETTING_KEY: &str = "nectar-dnd-active";
const DND_FALLBACK_HINT: &str = "Windows restricted Focus Assist changes. Nectar alerts are muted — open Focus Assist settings to adjust Windows alerts.";

fn resolve_dnd_state(persisted: bool, os_silenced: Option<bool>, os_restricted: bool) -> DndState {
    match os_silenced {
        Some(true) => DndState {
            active: true,
            os_synced: true,
            hint: None,
        },
        Some(false) if !os_restricted => DndState {
            active: persisted,
            os_synced: !persisted,
            hint: if persisted { Some(DND_FALLBACK_HINT.to_string()) } else { None },
        },
        _ => DndState {
            active: persisted,
            os_synced: !os_restricted && !persisted,
            hint: if persisted && os_restricted {
                Some(DND_FALLBACK_HINT.to_string())
            } else {
                None
            },
        },
    }
}

fn read_persisted_dnd(app: &tauri::AppHandle) -> bool {
    use tauri::Manager;
    let Ok(dir) = app.path().app_config_dir() else {
        return false;
    };
    let path = dir.join("settings.json");
    let Ok(content) = std::fs::read_to_string(path) else {
        return false;
    };
    let Ok(map) = serde_json::from_str::<std::collections::HashMap<String, serde_json::Value>>(&content) else {
        return false;
    };
    match map.get(DND_SETTING_KEY) {
        Some(serde_json::Value::Bool(b)) => *b,
        Some(serde_json::Value::String(s)) => s == "true",
        _ => false,
    }
}

fn persist_dnd(app: &tauri::AppHandle, enabled: bool) {
    use tauri::Manager;
    let Ok(dir) = app.path().app_config_dir() else {
        return;
    };
    let _ = std::fs::create_dir_all(&dir);
    let path = dir.join("settings.json");
    let mut map = std::fs::read_to_string(&path)
        .ok()
        .and_then(|c| serde_json::from_str::<std::collections::HashMap<String, serde_json::Value>>(&c).ok())
        .unwrap_or_default();
    map.insert(DND_SETTING_KEY.to_string(), serde_json::Value::Bool(enabled));
    if let Ok(serialized) = serde_json::to_string(&map) {
        let _ = std::fs::write(&path, serialized);
    }
    #[cfg(windows)]
    crate::utils::replace_settings_cache(map);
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
    /// when Windows notification permission is granted and the user explicitly enabled it.
    pub fn set_enabled(app: AppHandle, enabled: bool) -> Result<bool, String> {
        let mut slot = LISTENER
            .lock()
            .map_err(|_| "Notification listener lock poisoned".to_string())?;

        if !enabled {
            if let Some(handle) = slot.take() {
                handle.stop.store(true, Ordering::SeqCst);
                let _ = handle.thread.join();
            }
            return Ok(false);
        }

        if slot.is_some() {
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

        *slot = Some(ListenerHandle { stop, thread });
        Ok(true)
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

    const NOTIF_SETTINGS_KEY: &str = r"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    const TOASTS_ENABLED_VALUE: &str = "NOC_GLOBAL_SETTING_TOASTS_ENABLED";

    static OS_SYNC_RESTRICTED: AtomicBool = AtomicBool::new(false);

    fn wide(s: &str) -> Vec<u16> {
        s.encode_utf16().chain(std::iter::once(0)).collect()
    }

    fn read_os_dnd() -> Option<bool> {
        use windows::core::PCWSTR;
        use windows::Win32::System::Registry::{
            RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_READ, REG_DWORD,
        };
        use windows::Win32::UI::Shell::{SHQueryUserNotificationState, QUNS_PRESENTATION_MODE, QUNS_QUIET_TIME};

        if let Ok(state) = unsafe { SHQueryUserNotificationState() } {
            if state == QUNS_QUIET_TIME || state == QUNS_PRESENTATION_MODE {
                return Some(true);
            }
        }

        unsafe {
            let key_w = wide(NOTIF_SETTINGS_KEY);
            let val_w = wide(TOASTS_ENABLED_VALUE);
            let mut hkey = HKEY::default();
            if RegOpenKeyExW(HKEY_CURRENT_USER, PCWSTR(key_w.as_ptr()), Some(0), KEY_READ, &mut hkey).is_err() {
                return None;
            }
            let mut buf = [0u8; 4];
            let mut size = buf.len() as u32;
            let mut kind = REG_DWORD;
            let ok = RegQueryValueExW(
                hkey,
                PCWSTR(val_w.as_ptr()),
                None,
                Some(&mut kind),
                Some(buf.as_mut_ptr()),
                Some(&mut size),
            )
            .is_ok();
            let _ = RegCloseKey(hkey);
            if ok && size >= 4 {
                let toasts_enabled = u32::from_le_bytes(buf);
                Some(toasts_enabled == 0)
            } else {
                None
            }
        }
    }

    fn write_os_dnd(enabled: bool) -> bool {
        use windows::core::PCWSTR;
        use windows::Win32::Foundation::{LPARAM, WPARAM};
        use windows::Win32::System::Registry::{
            RegCloseKey, RegCreateKeyExW, RegSetValueExW, HKEY, HKEY_CURRENT_USER, KEY_SET_VALUE, REG_DWORD,
            REG_OPTION_NON_VOLATILE,
        };
        use windows::Win32::UI::WindowsAndMessaging::{
            SendMessageTimeoutW, HWND_BROADCAST, SMTO_ABORTIFHUNG, WM_SETTINGCHANGE,
        };

        let ok = unsafe {
            let key_w = wide(NOTIF_SETTINGS_KEY);
            let val_w = wide(TOASTS_ENABLED_VALUE);
            let mut hkey = HKEY::default();
            if RegCreateKeyExW(
                HKEY_CURRENT_USER,
                PCWSTR(key_w.as_ptr()),
                Some(0),
                PCWSTR::null(),
                REG_OPTION_NON_VOLATILE,
                KEY_SET_VALUE,
                None,
                &mut hkey,
                None,
            )
            .is_err()
            {
                return false;
            }
            let toasts_enabled: u32 = if enabled { 0 } else { 1 };
            let wrote = RegSetValueExW(
                hkey,
                PCWSTR(val_w.as_ptr()),
                Some(0),
                REG_DWORD,
                Some(&toasts_enabled.to_le_bytes()),
            )
            .is_ok();
            let _ = RegCloseKey(hkey);
            wrote
        };

        if ok {
            let param = wide("Notifications");
            unsafe {
                let mut result = 0usize;
                let _ = SendMessageTimeoutW(
                    HWND_BROADCAST,
                    WM_SETTINGCHANGE,
                    WPARAM(0),
                    LPARAM(param.as_ptr() as isize),
                    SMTO_ABORTIFHUNG,
                    200,
                    Some(&mut result),
                );
            }
        }
        ok
    }

    pub fn get_dnd(app: &AppHandle) -> super::DndState {
        let persisted = super::read_persisted_dnd(app);
        let os_silenced = read_os_dnd();
        let restricted = OS_SYNC_RESTRICTED.load(Ordering::Relaxed);
        super::resolve_dnd_state(persisted, os_silenced, restricted)
    }

    pub fn set_dnd(app: &AppHandle, enabled: bool) -> Result<super::DndState, String> {
        super::persist_dnd(app, enabled);
        let synced = write_os_dnd(enabled);
        OS_SYNC_RESTRICTED.store(!synced, Ordering::Relaxed);
        Ok(super::DndState {
            active: enabled,
            os_synced: synced,
            hint: if enabled && !synced {
                Some(super::DND_FALLBACK_HINT.to_string())
            } else {
                None
            },
        })
    }
}

#[cfg(not(windows))]
mod imp {
    use super::{DndState, NativeNotification, NotificationAccessState};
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
    pub fn set_enabled(_app: AppHandle, _enabled: bool) -> Result<bool, String> {
        Ok(false)
    }
    pub fn activate(_hwnd_raw: isize) -> Result<bool, String> {
        Ok(false)
    }
    pub fn get_dnd(app: &AppHandle) -> DndState {
        let persisted = super::read_persisted_dnd(app);
        DndState {
            active: persisted,
            os_synced: false,
            hint: None,
        }
    }
    pub fn set_dnd(app: &AppHandle, enabled: bool) -> Result<DndState, String> {
        super::persist_dnd(app, enabled);
        Ok(DndState {
            active: enabled,
            os_synced: false,
            hint: None,
        })
    }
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
pub fn set_native_notifications_enabled(app: tauri::AppHandle, enabled: bool) -> Result<bool, String> {
    imp::set_enabled(app, enabled)
}

#[tauri::command]
pub fn activate_notification_source(hwnd: isize) -> Result<bool, String> {
    imp::activate(hwnd)
}

#[tauri::command]
pub fn get_dnd_state(app: tauri::AppHandle) -> DndState {
    imp::get_dnd(&app)
}

#[tauri::command]
pub fn set_dnd_state(app: tauri::AppHandle, enabled: bool) -> Result<DndState, String> {
    imp::set_dnd(&app, enabled)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resolve_dnd_state_reflects_live_os_and_fallback() {
        assert_eq!(
            resolve_dnd_state(false, Some(true), false),
            DndState { active: true, os_synced: true, hint: None }
        );
        assert_eq!(
            resolve_dnd_state(false, Some(false), false),
            DndState { active: false, os_synced: true, hint: None }
        );
        let fallback = resolve_dnd_state(true, Some(false), true);
        assert!(fallback.active);
        assert!(!fallback.os_synced);
        assert!(fallback.hint.is_some());
    }
}
