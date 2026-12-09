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

fn strip_apps_folder_prefix(raw: &str) -> &str {
    const PREFIX: &str = "shell:AppsFolder\\";
    raw.get(..PREFIX.len())
        .filter(|p| p.eq_ignore_ascii_case(PREFIX))
        .map(|_| &raw[PREFIX.len()..])
        .unwrap_or(raw)
}

fn strip_exe_suffix(s: &str) -> &str {
    let len = s.len();
    if len > 4 && s.get(len - 4..).is_some_and(|ext| ext.eq_ignore_ascii_case(".exe")) {
        &s[..len - 4]
    } else {
        s
    }
}

/// Validates and normalizes an AppUserModelID before passing it to `shell:AppsFolder\`.
/// Rejects empty strings, control characters, quotes, whitespace, and path traversal.
fn sanitize_aumid(raw: &str) -> Option<String> {
    if raw.is_empty() || raw.len() > 512 {
        return None;
    }
    if raw
        .chars()
        .any(|c| c.is_control() || c.is_whitespace() || c == '"' || c == '\'')
    {
        return None;
    }
    let stripped = strip_apps_folder_prefix(raw);
    if stripped.is_empty()
        || stripped.contains("..")
        || stripped.starts_with('\\')
        || stripped.starts_with('/')
    {
        return None;
    }
    Some(stripped.to_string())
}

/// Extracts a lowercase executable stem candidate from a Windows AUMID string.
fn extract_process_name_from_aumid(aumid: &str) -> Option<String> {
    let trimmed = strip_apps_folder_prefix(aumid.trim()).trim();
    if trimmed.is_empty() {
        return None;
    }

    if trimmed.contains('\\') || trimmed.contains('/') {
        let base = trimmed.rsplit(['\\', '/']).next().unwrap_or("");
        let stem = strip_exe_suffix(base).trim();
        return (!stem.is_empty()).then(|| stem.to_lowercase());
    }

    if let Some((pkg_part, app_part)) = trimmed.split_once('!') {
        let app_seg = strip_exe_suffix(app_part.rsplit('.').next().unwrap_or(app_part)).trim();
        if !app_seg.is_empty()
            && !app_seg.eq_ignore_ascii_case("app")
            && !app_seg.eq_ignore_ascii_case("application")
        {
            return Some(app_seg.to_lowercase());
        }
        let pkg_base = pkg_part.split('_').next().unwrap_or(pkg_part);
        let pkg_seg = strip_exe_suffix(pkg_base.rsplit('.').next().unwrap_or(pkg_base)).trim();
        return (!pkg_seg.is_empty()).then(|| pkg_seg.to_lowercase());
    }

    let without_exe = strip_exe_suffix(trimmed);
    let seg = without_exe.rsplit('.').next().unwrap_or(without_exe).trim();
    (!seg.is_empty()).then(|| seg.to_lowercase())
}

fn build_process_candidates(app_id: Option<&str>, app_name: Option<&str>) -> Vec<String> {
    let mut candidates = Vec::new();
    let mut push_unique = |cand: String| {
        if cand.len() >= 2 && !candidates.contains(&cand) {
            candidates.push(cand);
        }
    };

    if let Some(id) = app_id {
        if let Some(extracted) = extract_process_name_from_aumid(id) {
            push_unique(extracted);
        }
    }

    if let Some(name) = app_name {
        let trimmed = strip_exe_suffix(name.trim()).trim().to_lowercase();
        if !trimmed.is_empty() && !trimmed.chars().any(char::is_whitespace) {
            push_unique(trimmed);
        } else if !trimmed.is_empty() {
            let compact: String = trimmed
                .chars()
                .filter(|c| c.is_ascii_alphanumeric())
                .collect();
            if compact.len() >= 3 {
                push_unique(compact);
            }
        }
    }

    candidates
}

#[cfg(windows)]
mod imp {
    use super::{
        build_process_candidates, sanitize_aumid, strip_apps_folder_prefix, strip_exe_suffix,
        NativeNotification, NotificationAccessState,
    };
    use std::sync::atomic::{AtomicBool, Ordering};
    use std::sync::{Arc, Mutex};
    use std::thread::JoinHandle;
    use tauri::{AppHandle, Emitter};
    use windows::UI::Notifications::Management::{
        UserNotificationListener, UserNotificationListenerAccessStatus,
    };
    use windows::UI::Notifications::{KnownNotificationBindings, NotificationKinds};
    use windows::Win32::Foundation::{CloseHandle, HWND, LPARAM};
    use windows::Win32::System::Threading::{
        OpenProcess, QueryFullProcessImageNameW, PROCESS_NAME_FORMAT,
        PROCESS_QUERY_LIMITED_INFORMATION,
    };
    use windows::Win32::UI::Shell::ShellExecuteW;
    use windows::Win32::UI::WindowsAndMessaging::{
        EnumWindows, GetWindowThreadProcessId, IsIconic, IsWindowVisible, SetForegroundWindow,
        ShowWindow, SW_RESTORE, SW_SHOWNORMAL,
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

    pub fn dismiss_notifications(native_ids: Vec<u32>) -> Result<(), String> {
        if native_ids.is_empty() {
            return Ok(());
        }
        let listener = UserNotificationListener::Current()
            .map_err(|_| "UserNotificationListener is unavailable".to_string())?;
        if !matches!(listener.GetAccessStatus(), Ok(UserNotificationListenerAccessStatus::Allowed)) {
            return Ok(());
        }
        for native_id in native_ids {
            let _ = listener.RemoveNotification(native_id);
        }
        Ok(())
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

    fn launch_aumid(aumid: &str) -> bool {
        let target = format!("shell:AppsFolder\\{aumid}");
        let wide_open: Vec<u16> = "open".encode_utf16().chain(std::iter::once(0)).collect();
        let wide_target: Vec<u16> = target.encode_utf16().chain(std::iter::once(0)).collect();
        let res = unsafe {
            ShellExecuteW(
                None,
                windows::core::PCWSTR(wide_open.as_ptr()),
                windows::core::PCWSTR(wide_target.as_ptr()),
                None,
                None,
                SW_SHOWNORMAL,
            )
        };
        if res.0 as usize > 32 {
            return true;
        }
        use std::os::windows::process::CommandExt;
        std::process::Command::new("explorer.exe")
            .arg(&target)
            .creation_flags(0x0800_0000)
            .spawn()
            .is_ok()
    }

    pub fn activate(app_id: Option<String>, app_name: Option<String>) -> Result<bool, String> {
        let raw_app_id = app_id.as_deref().map(str::trim).filter(|s| !s.is_empty());
        let raw_app_name = app_name.as_deref().map(str::trim).filter(|s| !s.is_empty());

        let aumid_lower = raw_app_id
            .map(strip_apps_folder_prefix)
            .filter(|s| !s.is_empty())
            .map(|s| s.to_lowercase());
        let process_candidates = build_process_candidates(raw_app_id, raw_app_name);

        if aumid_lower.is_some() || !process_candidates.is_empty() {
            struct EnumData {
                aumid_lower: Option<String>,
                process_candidates: Vec<String>,
                aumid_match: Option<HWND>,
                process_match: Option<HWND>,
            }

            unsafe extern "system" fn enum_callback(
                hwnd: HWND,
                lparam: LPARAM,
            ) -> windows::core::BOOL {
                let data = &mut *(lparam.0 as *mut EnumData);
                if !IsWindowVisible(hwnd).as_bool() {
                    return windows::core::BOOL(1);
                }

                if let Some(ref target_aumid) = data.aumid_lower {
                    if let Some(win_aumid) = crate::utils::get_window_app_user_model_id(hwnd) {
                        if win_aumid.to_lowercase() == *target_aumid {
                            data.aumid_match = Some(hwnd);
                            return windows::core::BOOL(0);
                        }
                    }
                }

                if data.process_match.is_none() && !data.process_candidates.is_empty() {
                    let mut pid = 0u32;
                    GetWindowThreadProcessId(hwnd, Some(&mut pid));
                    if pid != 0 {
                        if let Ok(proc) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid)
                        {
                            let mut buf = [0u16; 1024];
                            let mut size = buf.len() as u32;
                            let ok = QueryFullProcessImageNameW(
                                proc,
                                PROCESS_NAME_FORMAT(0),
                                windows::core::PWSTR(buf.as_mut_ptr()),
                                &mut size,
                            );
                            let _ = CloseHandle(proc);
                            if ok.is_ok() {
                                let path = String::from_utf16_lossy(&buf[..size as usize]);
                                let file_name = path.rsplit('\\').next().unwrap_or("");
                                let stem = strip_exe_suffix(file_name).to_lowercase();
                                if data.process_candidates.iter().any(|c| c == &stem) {
                                    data.process_match = Some(hwnd);
                                    if data.aumid_lower.is_none() {
                                        return windows::core::BOOL(0);
                                    }
                                }
                            }
                        }
                    }
                }

                windows::core::BOOL(1)
            }

            let mut data = EnumData {
                aumid_lower,
                process_candidates,
                aumid_match: None,
                process_match: None,
            };
            let callback: unsafe extern "system" fn(HWND, LPARAM) -> windows::core::BOOL =
                enum_callback;
            unsafe {
                let _ = EnumWindows(Some(callback), LPARAM(&mut data as *mut EnumData as isize));
            }

            if let Some(hwnd) = data.aumid_match.or(data.process_match) {
                unsafe {
                    if IsIconic(hwnd).as_bool() || !IsWindowVisible(hwnd).as_bool() {
                        let _ = ShowWindow(hwnd, SW_RESTORE);
                    }
                    let _ = SetForegroundWindow(hwnd);
                }
                return Ok(true);
            }
        }

        if let Some(valid_aumid) = raw_app_id.and_then(sanitize_aumid) {
            if launch_aumid(&valid_aumid) {
                return Ok(true);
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
    pub fn dismiss_notifications(_native_ids: Vec<u32>) -> Result<(), String> {
        Ok(())
    }
    pub fn set_enabled(_app: AppHandle, _enabled: bool) -> Result<bool, String> {
        Ok(false)
    }
    pub fn activate(_app_id: Option<String>, _app_name: Option<String>) -> Result<bool, String> {
        Ok(false)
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
pub fn dismiss_native_notifications(native_ids: Vec<u32>) -> Result<(), String> {
    imp::dismiss_notifications(native_ids)
}

#[tauri::command]
pub fn set_native_notifications_enabled(app: tauri::AppHandle, enabled: bool) -> Result<bool, String> {
    imp::set_enabled(app, enabled)
}

#[tauri::command]
pub fn activate_notification_source(
    app_id: Option<String>,
    app_name: Option<String>,
) -> Result<bool, String> {
    imp::activate(app_id, app_name)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sanitize_aumid_accepts_valid_store_and_desktop_ids() {
        assert_eq!(
            sanitize_aumid("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows"),
            Some("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows".to_string())
        );
        assert_eq!(
            sanitize_aumid("com.squirrel.Discord.Discord"),
            Some("com.squirrel.Discord.Discord".to_string())
        );
        assert_eq!(
            sanitize_aumid("shell:AppsFolder\\SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"),
            Some("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify".to_string())
        );
        assert_eq!(
            sanitize_aumid("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\WindowsPowerShell\\v1.0\\powershell.exe"),
            Some("{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\WindowsPowerShell\\v1.0\\powershell.exe".to_string())
        );
    }

    #[test]
    fn sanitize_aumid_rejects_invalid_or_unsafe_inputs() {
        assert_eq!(sanitize_aumid(""), None);
        assert_eq!(sanitize_aumid("   "), None);
        assert_eq!(sanitize_aumid("shell:AppsFolder\\"), None);
        assert_eq!(sanitize_aumid("App With Spaces"), None);
        assert_eq!(sanitize_aumid("App\tTab"), None);
        assert_eq!(sanitize_aumid("App\nNewline"), None);
        assert_eq!(sanitize_aumid("App\x07Bell"), None);
        assert_eq!(sanitize_aumid("App\"Quote"), None);
        assert_eq!(sanitize_aumid("App'SingleQuote"), None);
        assert_eq!(sanitize_aumid("..\\..\\Windows\\System32\\cmd.exe"), None);
        assert_eq!(sanitize_aumid("\\\\server\\share\\app.exe"), None);
    }

    #[test]
    fn extract_process_name_handles_common_aumid_formats() {
        assert_eq!(extract_process_name_from_aumid("Spotify.exe"), Some("spotify".to_string()));
        assert_eq!(
            extract_process_name_from_aumid("com.squirrel.Discord.Discord"),
            Some("discord".to_string())
        );
        assert_eq!(
            extract_process_name_from_aumid("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify"),
            Some("spotify".to_string())
        );
        assert_eq!(
            extract_process_name_from_aumid("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App"),
            Some("whatsappdesktop".to_string())
        );
        assert_eq!(
            extract_process_name_from_aumid(
                "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\\WindowsPowerShell\\v1.0\\powershell.exe"
            ),
            Some("powershell".to_string())
        );
        assert_eq!(extract_process_name_from_aumid("Chrome"), Some("chrome".to_string()));
        assert_eq!(extract_process_name_from_aumid("   "), None);
    }

    #[test]
    fn build_process_candidates_combines_aumid_and_app_name() {
        assert_eq!(
            build_process_candidates(
                Some("com.squirrel.Discord.Discord"),
                Some("Discord")
            ),
            vec!["discord".to_string()]
        );
        assert_eq!(
            build_process_candidates(
                Some("Microsoft.OutlookForWindows_8wekyb3d8bbwe!Microsoft.OutlookforWindows"),
                Some("Microsoft Outlook")
            ),
            vec!["outlookforwindows".to_string(), "microsoftoutlook".to_string()]
        );
    }

    #[test]
    fn dismiss_native_notifications_handles_empty_batch() {
        assert_eq!(dismiss_native_notifications(Vec::new()), Ok(()));
    }
}
