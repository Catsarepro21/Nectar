//! Memory-safe, privacy-aware, event-driven Windows clipboard listener.
//!
//! Uses a dedicated hidden message-only window (`HWND_MESSAGE`) registered via
//! `AddClipboardFormatListener` (`WM_CLIPBOARDUPDATE`, 0x031D). Sleeps at 0% CPU
//! inside `GetMessageW` until Windows delivers a clipboard change event.
//!
//! Safety & privacy guarantees:
//! - Strictly opt-in: thread is only spawned when `set_clipboard_listener_enabled(true)` is called,
//!   and cleanly stopped + joined on `false`.
//! - Bounded memory access: reads `GlobalSize(hmem)` before creating a UTF-16 slice and caps
//!   to `MAX_CLIP_CHARS` code units.
//! - Honors Windows privacy clipboard formats (`ExcludeClipboardContentFromMonitorProcessing`,
//!   `CanIncludeInClipboardHistory == 0`, and `Clipboard Viewer Ignore`).
//! - RAII guards ensure `GlobalUnlock` and `CloseClipboard` always run.

pub const MAX_CLIP_CHARS: usize = 4096;

/// Decodes a bounded UTF-16 slice up to the first NUL terminator or `MAX_CLIP_CHARS`.
pub fn decode_bounded_utf16(units: &[u16]) -> Option<String> {
    let capped = &units[..units.len().min(MAX_CLIP_CHARS)];
    let end = capped.iter().position(|&c| c == 0).unwrap_or(capped.len());
    if end == 0 {
        return None;
    }
    let decoded = String::from_utf16_lossy(&capped[..end]);
    let trimmed = decoded.trim();
    if trimmed.is_empty() || trimmed.len() > MAX_CLIP_CHARS {
        return None;
    }
    Some(trimmed.to_string())
}

#[cfg(windows)]
mod imp {
    use super::{decode_bounded_utf16, MAX_CLIP_CHARS};
    use std::ffi::c_void;
    use std::sync::{mpsc, Mutex};
    use std::thread::JoinHandle;
    use tauri::{AppHandle, Emitter};
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetMessageW,
        PostMessageW, RegisterClassW, TranslateMessage, HWND_MESSAGE, MSG, WINDOW_EX_STYLE,
        WINDOW_STYLE, WM_DESTROY, WM_QUIT, WNDCLASSW,
    };

    const WM_CLIPBOARDUPDATE: u32 = 0x031D;
    const CF_UNICODETEXT: u32 = 13;

    #[link(name = "user32")]
    extern "system" {
        fn AddClipboardFormatListener(hwnd: *mut c_void) -> i32;
        fn RemoveClipboardFormatListener(hwnd: *mut c_void) -> i32;
        fn IsClipboardFormatAvailable(format: u32) -> i32;
        fn RegisterClipboardFormatW(lpsz_format: *const u16) -> u32;
        fn OpenClipboard(hwnd_new_owner: *mut c_void) -> i32;
        fn CloseClipboard() -> i32;
        fn GetClipboardData(format: u32) -> *mut c_void;
    }

    #[link(name = "kernel32")]
    extern "system" {
        fn GlobalLock(hmem: *mut c_void) -> *const c_void;
        fn GlobalUnlock(hmem: *mut c_void) -> i32;
        fn GlobalSize(hmem: *mut c_void) -> usize;
    }

    struct ClipboardGuard;
    impl Drop for ClipboardGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseClipboard();
            }
        }
    }

    struct GlobalLockGuard(*mut c_void);
    impl Drop for GlobalLockGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = GlobalUnlock(self.0);
            }
        }
    }

    struct ListenerHandle {
        hwnd: isize,
        thread: JoinHandle<()>,
    }

    static LISTENER: Mutex<Option<ListenerHandle>> = Mutex::new(None);
    static APP_HANDLE: Mutex<Option<AppHandle>> = Mutex::new(None);

    fn register_format(name: &str) -> u32 {
        let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
        unsafe { RegisterClipboardFormatW(wide.as_ptr()) }
    }

    /// Returns true if the current clipboard payload carries Windows privacy exclusion markers
    /// (set by password managers such as 1Password, Bitwarden, KeePass, or Windows Hello).
    unsafe fn is_privacy_excluded() -> bool {
        let fmt_exclude = register_format("ExcludeClipboardContentFromMonitorProcessing");
        if fmt_exclude != 0 && IsClipboardFormatAvailable(fmt_exclude) != 0 {
            return true;
        }
        let fmt_ignore = register_format("Clipboard Viewer Ignore");
        if fmt_ignore != 0 && IsClipboardFormatAvailable(fmt_ignore) != 0 {
            return true;
        }
        let fmt_can_history = register_format("CanIncludeInClipboardHistory");
        if fmt_can_history != 0 && IsClipboardFormatAvailable(fmt_can_history) != 0 {
            let handle = GetClipboardData(fmt_can_history);
            if !handle.is_null() {
                let bytes = GlobalSize(handle);
                if bytes >= std::mem::size_of::<u32>() {
                    let ptr = GlobalLock(handle);
                    if !ptr.is_null() {
                        let _lock_guard = GlobalLockGuard(handle);
                        let allow = *(ptr as *const u32);
                        if allow == 0 {
                            return true;
                        }
                    }
                }
            }
        }
        false
    }

    unsafe fn read_clipboard_unicode_text() -> Option<String> {
        if IsClipboardFormatAvailable(CF_UNICODETEXT) == 0 {
            return None;
        }
        if OpenClipboard(std::ptr::null_mut()) == 0 {
            return None;
        }
        let _clip_guard = ClipboardGuard;

        if is_privacy_excluded() {
            return None;
        }

        let handle = GetClipboardData(CF_UNICODETEXT);
        if handle.is_null() {
            return None;
        }
        let byte_size = GlobalSize(handle);
        if byte_size < std::mem::size_of::<u16>() {
            return None;
        }
        let ptr = GlobalLock(handle);
        if ptr.is_null() {
            return None;
        }
        let _lock_guard = GlobalLockGuard(handle);

        // Strictly bound read length to the actual HGLOBAL allocation and MAX_CLIP_CHARS.
        let max_units = (byte_size / std::mem::size_of::<u16>()).min(MAX_CLIP_CHARS + 1);
        let slice = std::slice::from_raw_parts(ptr as *const u16, max_units);
        decode_bounded_utf16(slice)
    }

    unsafe extern "system" fn wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        if msg == WM_CLIPBOARDUPDATE {
            if let Some(text) = read_clipboard_unicode_text() {
                if let Ok(guard) = APP_HANDLE.lock() {
                    if let Some(app) = guard.as_ref() {
                        let _ = app.emit("clipboard-updated", text);
                    }
                }
            }
            return LRESULT(0);
        }
        if msg == WM_DESTROY {
            let _ = RemoveClipboardFormatListener(hwnd.0);
        }
        DefWindowProcW(hwnd, msg, wparam, lparam)
    }

    pub fn set_enabled(app: AppHandle, enabled: bool) -> Result<bool, String> {
        let mut slot = LISTENER
            .lock()
            .map_err(|_| "Clipboard listener lock poisoned".to_string())?;

        if !enabled {
            if let Some(handle) = slot.take() {
                unsafe {
                    let _ = PostMessageW(
                        Some(HWND(handle.hwnd as *mut c_void)),
                        WM_QUIT,
                        WPARAM(0),
                        LPARAM(0),
                    );
                }
                let _ = handle.thread.join();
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

        let (tx, rx) = mpsc::sync_channel::<Result<isize, String>>(1);
        let thread = std::thread::Builder::new()
            .name("nectar-clipboard".to_string())
            .spawn(move || unsafe {
                let class_name = windows::core::w!("NectarClipboardListenerV2");
                let instance = GetModuleHandleW(None).unwrap_or_default().into();
                let wc = WNDCLASSW {
                    lpfnWndProc: Some(wnd_proc),
                    hInstance: instance,
                    lpszClassName: class_name,
                    ..Default::default()
                };
                let _ = RegisterClassW(&wc);

                let hwnd = match CreateWindowExW(
                    WINDOW_EX_STYLE(0),
                    class_name,
                    PCWSTR::null(),
                    WINDOW_STYLE(0),
                    0,
                    0,
                    0,
                    0,
                    Some(HWND_MESSAGE),
                    None,
                    Some(instance),
                    None,
                ) {
                    Ok(h) => h,
                    Err(e) => {
                        let _ = tx.send(Err(format!("CreateWindowExW failed: {e}")));
                        return;
                    }
                };

                if AddClipboardFormatListener(hwnd.0) == 0 {
                    let _ = DestroyWindow(hwnd);
                    let _ = tx.send(Err("AddClipboardFormatListener failed".to_string()));
                    return;
                }

                let _ = tx.send(Ok(hwnd.0 as isize));

                let mut msg = MSG::default();
                while GetMessageW(&mut msg, None, 0, 0).as_bool() {
                    let _ = TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }

                let _ = RemoveClipboardFormatListener(hwnd.0);
                let _ = DestroyWindow(hwnd);
            })
            .map_err(|e| e.to_string())?;

        match rx.recv() {
            Ok(Ok(hwnd)) => {
                *slot = Some(ListenerHandle { hwnd, thread });
                Ok(true)
            }
            Ok(Err(err)) => {
                let _ = thread.join();
                Err(err)
            }
            Err(_) => {
                let _ = thread.join();
                Err("Clipboard listener thread exited unexpectedly".to_string())
            }
        }
    }
}

#[cfg(not(windows))]
mod imp {
    use tauri::AppHandle;
    pub fn set_enabled(_app: AppHandle, _enabled: bool) -> Result<bool, String> {
        Ok(false)
    }
}

#[tauri::command]
pub fn set_clipboard_listener_enabled(
    app: tauri::AppHandle,
    enabled: bool,
) -> Result<bool, String> {
    imp::set_enabled(app, enabled)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decodes_nul_terminated_utf16() {
        let data: Vec<u16> = "Hello Nectar\0ignored".encode_utf16().collect();
        assert_eq!(decode_bounded_utf16(&data).as_deref(), Some("Hello Nectar"));
    }

    #[test]
    fn handles_unterminated_slice_without_overread() {
        let data: Vec<u16> = "Bounded".encode_utf16().collect();
        assert_eq!(decode_bounded_utf16(&data).as_deref(), Some("Bounded"));
    }

    #[test]
    fn rejects_empty_or_whitespace_only() {
        let data: Vec<u16> = "   \r\n\t \0".encode_utf16().collect();
        assert_eq!(decode_bounded_utf16(&data), None);
    }
}
