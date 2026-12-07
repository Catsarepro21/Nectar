//! Event-driven native Windows notification listener with clickable app activation.
//!
//! Uses `SetWinEventHook(EVENT_OBJECT_SHOW)` on a dedicated message-loop thread
//! (0% idle CPU, zero polling) to detect native Windows toast notification windows
//! (`Windows.UI.Core.CoreWindow` titled "New notification") and emit structured
//! `"native-notification"` events to the Notch UI.
//!
//! Strictly opt-in via `set_native_notifications_enabled(true)`.

use serde::Serialize;

#[derive(Debug, Clone, Serialize)]
pub struct NativeNotification {
    pub id: String,
    pub app_name: String,
    pub title: String,
    pub hwnd: isize,
    pub timestamp_ms: u64,
}

#[cfg(windows)]
mod imp {
    use super::NativeNotification;
    use std::ffi::c_void;
    use std::sync::{mpsc, Mutex};
    use std::thread::JoinHandle;
    use std::time::{SystemTime, UNIX_EPOCH};
    use tauri::{AppHandle, Emitter};
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::Accessibility::{SetWinEventHook, UnhookWinEvent, HWINEVENTHOOK};
    use windows::Win32::UI::WindowsAndMessaging::{
        DispatchMessageW, GetClassNameW, GetMessageW, GetWindowTextW, IsWindow, PostThreadMessageW,
        SetForegroundWindow, ShowWindow, TranslateMessage, EVENT_OBJECT_SHOW, MSG, SW_RESTORE,
        WINEVENT_OUTOFCONTEXT, WINEVENT_SKIPOWNPROCESS, WM_QUIT,
    };

    struct ListenerState {
        thread_id: u32,
        thread: JoinHandle<()>,
    }

    static LISTENER: Mutex<Option<ListenerState>> = Mutex::new(None);
    static APP_HANDLE: Mutex<Option<AppHandle>> = Mutex::new(None);

    #[link(name = "kernel32")]
    extern "system" {
        fn GetCurrentThreadId() -> u32;
    }

    fn now_ms() -> u64 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_millis() as u64)
            .unwrap_or(0)
    }

    unsafe fn read_window_class(hwnd: HWND) -> String {
        let mut buf = [0u16; 128];
        let len = GetClassNameW(hwnd, &mut buf);
        if len <= 0 {
            return String::new();
        }
        String::from_utf16_lossy(&buf[..len as usize])
    }

    unsafe fn read_window_title(hwnd: HWND) -> String {
        let mut buf = [0u16; 256];
        let len = GetWindowTextW(hwnd, &mut buf);
        if len <= 0 {
            return String::new();
        }
        String::from_utf16_lossy(&buf[..len as usize]).trim().to_string()
    }

    unsafe extern "system" fn win_event_proc(
        _hook: HWINEVENTHOOK,
        _event: u32,
        hwnd: HWND,
        id_object: i32,
        _id_child: i32,
        _id_event_thread: u32,
        _time: u32,
    ) {
        // OBJID_WINDOW == 0
        if id_object != 0 || hwnd.0.is_null() {
            return;
        }
        let class = read_window_class(hwnd);
        if class != "Windows.UI.Core.CoreWindow" {
            return;
        }
        let title = read_window_title(hwnd);
        if title.is_empty() || !title.to_ascii_lowercase().contains("notification") {
            return;
        }
        let ts = now_ms();
        let notif = NativeNotification {
            id: format!("win-{ts}-{}", hwnd.0 as usize),
            app_name: "Windows".to_string(),
            title,
            hwnd: hwnd.0 as isize,
            timestamp_ms: ts,
        };
        if let Ok(guard) = APP_HANDLE.lock() {
            if let Some(app) = guard.as_ref() {
                let _ = app.emit("native-notification", notif);
            }
        }
    }

    pub fn set_enabled(app: AppHandle, enabled: bool) -> Result<bool, String> {
        let mut slot = LISTENER.lock().map_err(|_| "Notification listener lock poisoned".to_string())?;

        if !enabled {
            if let Some(state) = slot.take() {
                unsafe {
                    let _ = PostThreadMessageW(
                        state.thread_id,
                        WM_QUIT,
                        windows::Win32::Foundation::WPARAM(0),
                        windows::Win32::Foundation::LPARAM(0),
                    );
                }
                let _ = state.thread.join();
            }
            if let Ok(mut app_slot) = APP_HANDLE.lock() {
                *app_slot = None;
            }
            return Ok(false);
        }

        if let Ok(mut app_slot) = APP_HANDLE.lock() {
            *app_slot = Some(app);
        }

        if slot.is_some() {
            return Ok(true);
        }

        let (tx, rx) = mpsc::sync_channel::<Result<u32, String>>(1);
        let thread = std::thread::Builder::new()
            .name("nectar-win-notif".to_string())
            .spawn(move || unsafe {
                let tid = GetCurrentThreadId();
                let hook = SetWinEventHook(
                    EVENT_OBJECT_SHOW,
                    EVENT_OBJECT_SHOW,
                    None,
                    Some(win_event_proc),
                    0,
                    0,
                    WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS,
                );
                if hook.is_invalid() {
                    let _ = tx.send(Err("SetWinEventHook failed".to_string()));
                    return;
                }
                let _ = tx.send(Ok(tid));
                let mut msg = MSG::default();
                while GetMessageW(&mut msg, None, 0, 0).as_bool() {
                    let _ = TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }
                let _ = UnhookWinEvent(hook);
            })
            .map_err(|e| e.to_string())?;

        match rx.recv() {
            Ok(Ok(thread_id)) => {
                *slot = Some(ListenerState { thread_id, thread });
                Ok(true)
            }
            Ok(Err(e)) => {
                let _ = thread.join();
                Err(e)
            }
            Err(_) => {
                let _ = thread.join();
                Err("Notification listener exited unexpectedly".to_string())
            }
        }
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
    use tauri::AppHandle;
    pub fn set_enabled(_app: AppHandle, _enabled: bool) -> Result<bool, String> {
        Ok(false)
    }
    pub fn activate(_hwnd_raw: isize) -> Result<bool, String> {
        Ok(false)
    }
}

#[tauri::command]
pub fn set_native_notifications_enabled(app: tauri::AppHandle, enabled: bool) -> Result<bool, String> {
    imp::set_enabled(app, enabled)
}

#[tauri::command]
pub fn activate_notification_source(hwnd: isize) -> Result<bool, String> {
    imp::activate(hwnd)
}
