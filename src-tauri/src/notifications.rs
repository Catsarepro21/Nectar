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
    static TOAST_SUPPRESSION_ACTIVE: AtomicBool = AtomicBool::new(false);
    static NECTAR_SUPPRESSED_TOASTS: AtomicBool = AtomicBool::new(false);
    static CLOAKED_TOAST_HWNDS: Mutex<Vec<isize>> = Mutex::new(Vec::new());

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

        if get_toast_suppression() {
            TOAST_SUPPRESSION_ACTIVE.store(true, Ordering::Relaxed);
            cloak_existing_native_toasts();
        }

        let thread = std::thread::Builder::new()
            .name("nectar-win-notif".to_string())
            .spawn(move || {
                let mut seen_ids: std::collections::HashSet<u32> = std::collections::HashSet::new();
                while !stop_flag.load(Ordering::SeqCst) {
                    if TOAST_SUPPRESSION_ACTIVE.load(Ordering::Relaxed) {
                        cloak_existing_native_toasts();
                    }
                    if let Ok(items) = fetch_notifications() {
                        let current_ids: std::collections::HashSet<u32> =
                            items.iter().map(|n| n.native_id).collect();
                        if current_ids != seen_ids {
                            seen_ids = current_ids;
                            let _ = app.emit("native-notifications-sync", &items);
                        }
                    }
                    // Interruptible 1.25-second cadence when enabled for responsive Dynamic Island banners.
                    for _ in 0..5 {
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

    pub fn activate_app(app_name: &str, app_id: &str) -> Result<bool, String> {
        use windows::core::BOOL;
        use windows::Win32::Foundation::{CloseHandle, LPARAM};
        use windows::Win32::System::Threading::{
            OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
            PROCESS_QUERY_LIMITED_INFORMATION,
        };
        use windows::Win32::UI::WindowsAndMessaging::{
            EnumWindows, GetWindowLongW, GetWindowTextW, GetWindowThreadProcessId, IsIconic,
            IsWindowVisible, GWL_EXSTYLE, SW_SHOW, WS_EX_TOOLWINDOW,
        };

        let mut tokens: Vec<String> = Vec::new();
        let norm_name = app_name.trim().to_lowercase();
        if !norm_name.is_empty() && norm_name != "windows" {
            tokens.push(norm_name.clone());
            let compact: String = norm_name.chars().filter(|c| c.is_ascii_alphanumeric()).collect();
            if compact.len() >= 3 && compact != norm_name {
                tokens.push(compact);
            }
        }
        let norm_id = app_id.trim().to_lowercase();
        if !norm_id.is_empty() {
            for seg in norm_id.split(['!', '\\', '/', '_', '.']) {
                let s = seg.trim_end_matches(".exe").trim();
                if s.len() >= 3 && !matches!(s, "com" | "org" | "net" | "app" | "microsoft" | "windows" | "exe") {
                    tokens.push(s.to_string());
                }
            }
        }
        if tokens.is_empty() {
            return Ok(false);
        }

        struct SearchCtx {
            tokens: Vec<String>,
            self_pid: u32,
            matched: Option<HWND>,
        }

        unsafe extern "system" fn enum_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
            let ctx = &mut *(lparam.0 as *mut SearchCtx);
            if ctx.matched.is_some() {
                return BOOL(0);
            }
            if !IsWindowVisible(hwnd).as_bool() && !IsIconic(hwnd).as_bool() {
                return BOOL(1);
            }
            let ex = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
            if (ex & WS_EX_TOOLWINDOW.0) != 0 {
                return BOOL(1);
            }
            let mut pid = 0u32;
            GetWindowThreadProcessId(hwnd, Some(&mut pid));
            if pid == 0 || pid == ctx.self_pid {
                return BOOL(1);
            }

            let mut exe_stem = String::new();
            if let Ok(proc_h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
                let mut buf = [0u16; 520];
                let mut len = buf.len() as u32;
                if QueryFullProcessImageNameW(
                    proc_h,
                    PROCESS_NAME_WIN32,
                    windows::core::PWSTR(buf.as_mut_ptr()),
                    &mut len,
                )
                .is_ok()
                {
                    let full = String::from_utf16_lossy(&buf[..len as usize]).to_lowercase();
                    let file = full.rsplit(['\\', '/']).next().unwrap_or("");
                    exe_stem = file.trim_end_matches(".exe").to_string();
                }
                let _ = CloseHandle(proc_h);
            }

            let mut title_buf = [0u16; 256];
            let tlen = GetWindowTextW(hwnd, &mut title_buf) as usize;
            let title = String::from_utf16_lossy(&title_buf[..tlen]).to_lowercase();

            if exe_stem.is_empty() && title.is_empty() {
                return BOOL(1);
            }
            let matched = ctx.tokens.iter().any(|tok| {
                (!exe_stem.is_empty() && (exe_stem == *tok || exe_stem.contains(tok.as_str())))
                    || (!title.is_empty() && title.contains(tok.as_str()))
            });
            if matched {
                ctx.matched = Some(hwnd);
                return BOOL(0);
            }
            BOOL(1)
        }

        let mut ctx = SearchCtx {
            tokens,
            self_pid: std::process::id(),
            matched: None,
        };
        unsafe {
            let _ = EnumWindows(Some(enum_proc), LPARAM(&mut ctx as *mut SearchCtx as isize));
            if let Some(hwnd) = ctx.matched {
                if IsIconic(hwnd).as_bool() {
                    let _ = ShowWindow(hwnd, SW_RESTORE);
                } else {
                    let _ = ShowWindow(hwnd, SW_SHOW);
                }
                let _ = SetForegroundWindow(hwnd);
                return Ok(true);
            }
        }
        Ok(false)
    }

    unsafe fn is_native_toast_window(hwnd: HWND) -> bool {
        use windows::Win32::Foundation::{CloseHandle, RECT};
        use windows::Win32::System::Threading::{
            OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_WIN32,
            PROCESS_QUERY_LIMITED_INFORMATION,
        };
        use windows::Win32::UI::WindowsAndMessaging::{
            GetClassNameW, GetWindowRect, GetWindowTextW, GetWindowThreadProcessId,
        };

        if hwnd.0.is_null() {
            return false;
        }
        let mut class_buf = [0u16; 128];
        let clen = GetClassNameW(hwnd, &mut class_buf) as usize;
        if clen == 0 {
            return false;
        }
        let class_name = String::from_utf16_lossy(&class_buf[..clen]);
        if class_name != "Windows.UI.Core.CoreWindow" {
            return false;
        }

        let mut pid = 0u32;
        GetWindowThreadProcessId(hwnd, Some(&mut pid));
        if pid == 0 || pid == std::process::id() {
            return false;
        }
        let is_shell_exp = if let Ok(proc_h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
            let mut buf = [0u16; 520];
            let mut len = buf.len() as u32;
            let ok = QueryFullProcessImageNameW(
                proc_h,
                PROCESS_NAME_WIN32,
                windows::core::PWSTR(buf.as_mut_ptr()),
                &mut len,
            )
            .is_ok();
            let _ = CloseHandle(proc_h);
            if ok {
                let full = String::from_utf16_lossy(&buf[..len as usize]).to_lowercase();
                let exe = full.rsplit(['\\', '/']).next().unwrap_or("");
                exe == "shellexperiencehost.exe"
            } else {
                false
            }
        } else {
            false
        };
        if !is_shell_exp {
            return false;
        }

        let mut title_buf = [0u16; 128];
        let tlen = GetWindowTextW(hwnd, &mut title_buf) as usize;
        let title = String::from_utf16_lossy(&title_buf[..tlen]);
        if title.eq_ignore_ascii_case("New notification") {
            return true;
        }

        // Fallback for non-English Windows locales: match small toast popups (not full Action Center).
        let mut rect = RECT::default();
        if GetWindowRect(hwnd, &mut rect).is_ok() {
            let w = rect.right - rect.left;
            let h = rect.bottom - rect.top;
            if (260..=480).contains(&w) && (60..=340).contains(&h) && !title.is_empty() {
                return true;
            }
        }
        false
    }

    pub fn cloak_native_toast_window(hwnd: HWND) {
        if !TOAST_SUPPRESSION_ACTIVE.load(Ordering::Relaxed) {
            return;
        }
        use windows::Win32::Graphics::Dwm::{DwmSetWindowAttribute, DWMWA_CLOAK};
        unsafe {
            if !is_native_toast_window(hwnd) {
                return;
            }
            let cloak: u32 = 1;
            if DwmSetWindowAttribute(
                hwnd,
                DWMWA_CLOAK,
                &cloak as *const u32 as *const c_void,
                std::mem::size_of::<u32>() as u32,
            )
            .is_ok()
            {
                let raw = hwnd.0 as isize;
                if let Ok(mut list) = CLOAKED_TOAST_HWNDS.lock() {
                    if !list.contains(&raw) {
                        if list.len() >= 32 {
                            list.remove(0);
                        }
                        list.push(raw);
                    }
                }
            }
        }
    }

    pub fn cloak_existing_native_toasts() {
        if !TOAST_SUPPRESSION_ACTIVE.load(Ordering::Relaxed) {
            return;
        }
        use windows::core::BOOL;
        use windows::Win32::Foundation::LPARAM;
        use windows::Win32::UI::WindowsAndMessaging::{EnumWindows, IsWindowVisible};

        unsafe extern "system" fn enum_toasts(hwnd: HWND, _lparam: LPARAM) -> BOOL {
            if IsWindowVisible(hwnd).as_bool() {
                cloak_native_toast_window(hwnd);
            }
            BOOL(1)
        }
        unsafe {
            let _ = EnumWindows(Some(enum_toasts), LPARAM(0));
        }
    }

    pub fn uncloak_native_toasts() {
        use windows::Win32::Graphics::Dwm::{DwmSetWindowAttribute, DWMWA_CLOAK};
        let hwnds: Vec<isize> = CLOAKED_TOAST_HWNDS
            .lock()
            .map(|mut g| std::mem::take(&mut *g))
            .unwrap_or_default();
        let uncloak: u32 = 0;
        for raw in hwnds {
            if raw == 0 {
                continue;
            }
            let hwnd = HWND(raw as *mut c_void);
            unsafe {
                if IsWindow(Some(hwnd)).as_bool() {
                    let _ = DwmSetWindowAttribute(
                        hwnd,
                        DWMWA_CLOAK,
                        &uncloak as *const u32 as *const c_void,
                        std::mem::size_of::<u32>() as u32,
                    );
                }
            }
        }
    }

    pub fn restore_on_exit() {
        TOAST_SUPPRESSION_ACTIVE.store(false, Ordering::Relaxed);
        uncloak_native_toasts();
        if NECTAR_SUPPRESSED_TOASTS.swap(false, Ordering::Relaxed) {
            let _ = set_toast_suppression(false);
        }
    }

    const PUSH_NOTIF_SUBKEY: &str =
        "Software\\Microsoft\\Windows\\CurrentVersion\\PushNotifications\0";
    const PUSH_TOAST_VALUE_NAME: &str = "ToastEnabled\0";
    const TOAST_SETTINGS_SUBKEY: &str =
        "Software\\Microsoft\\Windows\\CurrentVersion\\Notifications\\Settings\0";
    const TOAST_VALUE_NAME: &str = "NOC_GLOBAL_SETTING_TOASTS_ENABLED\0";

    fn read_reg_dword(subkey: &str, name: &str) -> Option<u32> {
        use windows::core::PCSTR;
        use windows::Win32::System::Registry::{
            RegCloseKey, RegOpenKeyExA, RegQueryValueExA, HKEY, HKEY_CURRENT_USER, KEY_READ,
            REG_VALUE_TYPE,
        };
        unsafe {
            let mut hkey = HKEY::default();
            if RegOpenKeyExA(
                HKEY_CURRENT_USER,
                PCSTR(subkey.as_ptr()),
                Some(0),
                KEY_READ,
                &mut hkey,
            )
            .is_err()
            {
                return None;
            }
            let mut val: u32 = 1;
            let mut len = std::mem::size_of::<u32>() as u32;
            let mut kind = REG_VALUE_TYPE::default();
            let ok = RegQueryValueExA(
                hkey,
                PCSTR(name.as_ptr()),
                None,
                Some(&mut kind),
                Some(&mut val as *mut u32 as *mut u8),
                Some(&mut len),
            )
            .is_ok();
            let _ = RegCloseKey(hkey);
            ok.then_some(val)
        }
    }

    fn write_reg_dword(subkey: &str, name: &str, val: u32) -> Result<(), String> {
        use windows::core::PCSTR;
        use windows::Win32::System::Registry::{
            RegCloseKey, RegCreateKeyExA, RegSetValueExA, HKEY, HKEY_CURRENT_USER, KEY_WRITE,
            REG_DWORD, REG_OPTION_NON_VOLATILE,
        };
        unsafe {
            let mut hkey = HKEY::default();
            RegCreateKeyExA(
                HKEY_CURRENT_USER,
                PCSTR(subkey.as_ptr()),
                Some(0),
                PCSTR::null(),
                REG_OPTION_NON_VOLATILE,
                KEY_WRITE,
                None,
                &mut hkey,
                None,
            )
            .ok()
            .map_err(|e| format!("Could not open Windows notification settings: {e}"))?;
            let bytes = val.to_le_bytes();
            let res = RegSetValueExA(
                hkey,
                PCSTR(name.as_ptr()),
                Some(0),
                REG_DWORD,
                Some(&bytes),
            );
            let _ = RegCloseKey(hkey);
            res.ok()
                .map_err(|e| format!("Could not update Windows toast setting: {e}"))
        }
    }

    pub fn get_toast_suppression() -> bool {
        TOAST_SUPPRESSION_ACTIVE.load(Ordering::Relaxed)
            || read_reg_dword(PUSH_NOTIF_SUBKEY, PUSH_TOAST_VALUE_NAME) == Some(0)
            || read_reg_dword(TOAST_SETTINGS_SUBKEY, TOAST_VALUE_NAME) == Some(0)
    }

    pub fn set_toast_suppression(suppress: bool) -> Result<bool, String> {
        use windows::Win32::Foundation::{LPARAM, WPARAM};
        use windows::Win32::UI::WindowsAndMessaging::{
            SendMessageTimeoutA, HWND_BROADCAST, SMTO_ABORTIFHUNG, WM_SETTINGCHANGE,
        };
        TOAST_SUPPRESSION_ACTIVE.store(suppress, Ordering::Relaxed);
        if suppress {
            NECTAR_SUPPRESSED_TOASTS.store(true, Ordering::Relaxed);
            cloak_existing_native_toasts();
        } else {
            NECTAR_SUPPRESSED_TOASTS.store(false, Ordering::Relaxed);
            uncloak_native_toasts();
        }
        // Suppress desktop toast popups via PushNotifications\ToastEnabled while keeping
        // NOC_GLOBAL_SETTING_TOASTS_ENABLED enabled so UserNotificationListener keeps receiving them.
        write_reg_dword(PUSH_NOTIF_SUBKEY, PUSH_TOAST_VALUE_NAME, if suppress { 0 } else { 1 })?;
        let _ = write_reg_dword(TOAST_SETTINGS_SUBKEY, TOAST_VALUE_NAME, 1);
        unsafe {
            let param = b"Policy\0";
            let _ = SendMessageTimeoutA(
                HWND_BROADCAST,
                WM_SETTINGCHANGE,
                WPARAM(0),
                LPARAM(param.as_ptr() as isize),
                SMTO_ABORTIFHUNG,
                500,
                None,
            );
        }
        Ok(suppress)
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
    pub fn set_enabled(_app: AppHandle, _enabled: bool) -> Result<bool, String> {
        Ok(false)
    }
    pub fn activate(_hwnd_raw: isize) -> Result<bool, String> {
        Ok(false)
    }
    pub fn activate_app(_app_name: &str, _app_id: &str) -> Result<bool, String> {
        Ok(false)
    }
    pub fn restore_on_exit() {}
    pub fn get_toast_suppression() -> bool {
        false
    }
    pub fn set_toast_suppression(_suppress: bool) -> Result<bool, String> {
        Ok(false)
    }
}

#[cfg(windows)]
pub fn cloak_native_toast_window(hwnd: windows::Win32::Foundation::HWND) {
    imp::cloak_native_toast_window(hwnd);
}

pub fn restore_on_exit() {
    imp::restore_on_exit();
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
pub fn activate_notification_app(app_name: String, app_id: String) -> Result<bool, String> {
    imp::activate_app(&app_name, &app_id)
}

#[tauri::command]
pub fn get_windows_toast_suppression() -> bool {
    imp::get_toast_suppression()
}

#[tauri::command]
pub fn set_windows_toast_suppression(suppress: bool) -> Result<bool, String> {
    imp::set_toast_suppression(suppress)
}
