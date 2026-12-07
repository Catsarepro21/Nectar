//! Event-driven Windows clipboard listener using `AddClipboardFormatListener`
//! and `WM_CLIPBOARDUPDATE` (0x031D) on a hidden message-only window.
//!
//! Zero background polling: blocks in `GetMessageW` at 0% CPU until the OS
//! delivers a clipboard change event, and only runs when explicitly opted in.

#[cfg(windows)]
mod imp {
    use std::ffi::c_void;
    use std::sync::atomic::{AtomicIsize, Ordering};
    use std::sync::Mutex;
    use tauri::{AppHandle, Emitter};
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetMessageW,
        PostMessageW, RegisterClassW, TranslateMessage, HWND_MESSAGE, MSG, WM_DESTROY, WM_QUIT,
        WNDCLASSW, WINDOW_EX_STYLE, WINDOW_STYLE,
    };

    const WM_CLIPBOARDUPDATE: u32 = 0x031D;
    const CF_UNICODETEXT: u32 = 13;
    const MAX_CLIP_CHARS: usize = 4096;

    #[link(name = "user32")]
    extern "system" {
        fn AddClipboardFormatListener(hwnd: *mut c_void) -> i32;
        fn RemoveClipboardFormatListener(hwnd: *mut c_void) -> i32;
        fn IsClipboardFormatAvailable(format: u32) -> i32;
        fn OpenClipboard(hwnd_new_owner: *mut c_void) -> i32;
        fn CloseClipboard() -> i32;
        fn GetClipboardData(format: u32) -> *mut c_void;
    }

    #[link(name = "kernel32")]
    extern "system" {
        fn GlobalLock(hmem: *mut c_void) -> *const u16;
        fn GlobalUnlock(hmem: *mut c_void) -> i32;
    }

    static LISTENER_HWND: AtomicIsize = AtomicIsize::new(0);
    static APP_HANDLE: Mutex<Option<AppHandle>> = Mutex::new(None);

    unsafe fn read_clipboard_unicode_text() -> Option<String> {
        if IsClipboardFormatAvailable(CF_UNICODETEXT) == 0 {
            return None;
        }
        if OpenClipboard(std::ptr::null_mut()) == 0 {
            return None;
        }
        let result = (|| {
            let handle = GetClipboardData(CF_UNICODETEXT);
            if handle.is_null() {
                return None;
            }
            let ptr = GlobalLock(handle);
            if ptr.is_null() {
                return None;
            }
            let mut len = 0usize;
            while len < MAX_CLIP_CHARS && *ptr.add(len) != 0 {
                len += 1;
            }
            let slice = std::slice::from_raw_parts(ptr, len);
            let text = String::from_utf16_lossy(slice);
            let _ = GlobalUnlock(handle);
            Some(text)
        })();
        let _ = CloseClipboard();
        result
    }

    unsafe extern "system" fn wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        if msg == WM_CLIPBOARDUPDATE {
            if let Some(text) = read_clipboard_unicode_text() {
                let trimmed = text.trim();
                if !trimmed.is_empty() {
                    if let Ok(guard) = APP_HANDLE.lock() {
                        if let Some(app) = guard.as_ref() {
                            let _ = app.emit("clipboard-updated", trimmed.to_string());
                        }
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
        if !enabled {
            let raw = LISTENER_HWND.swap(0, Ordering::SeqCst);
            if raw != 0 {
                unsafe {
                    let _ = PostMessageW(Some(HWND(raw as *mut c_void)), WM_QUIT, WPARAM(0), LPARAM(0));
                }
            }
            if let Ok(mut guard) = APP_HANDLE.lock() {
                *guard = None;
            }
            return Ok(false);
        }

        if let Ok(mut guard) = APP_HANDLE.lock() {
            *guard = Some(app);
        }

        if LISTENER_HWND.load(Ordering::SeqCst) != 0 {
            return Ok(true);
        }

        std::thread::Builder::new()
            .name("nectar-clipboard".to_string())
            .spawn(|| unsafe {
                let class_name: Vec<u16> = "NectarClipboardListener\0".encode_utf16().collect();
                let wc = WNDCLASSW {
                    lpfnWndProc: Some(wnd_proc),
                    lpszClassName: PCWSTR(class_name.as_ptr()),
                    ..Default::default()
                };
                let _ = RegisterClassW(&wc);

                let hwnd = match CreateWindowExW(
                    WINDOW_EX_STYLE(0),
                    PCWSTR(class_name.as_ptr()),
                    PCWSTR::null(),
                    WINDOW_STYLE(0),
                    0,
                    0,
                    0,
                    0,
                    Some(HWND_MESSAGE),
                    None,
                    None,
                    None,
                ) {
                    Ok(h) => h,
                    Err(_) => return,
                };

                LISTENER_HWND.store(hwnd.0 as isize, Ordering::SeqCst);
                let _ = AddClipboardFormatListener(hwnd.0);

                let mut msg = MSG::default();
                while GetMessageW(&mut msg, None, 0, 0).as_bool() {
                    let _ = TranslateMessage(&msg);
                    DispatchMessageW(&msg);
                }

                let _ = RemoveClipboardFormatListener(hwnd.0);
                let _ = DestroyWindow(hwnd);
                LISTENER_HWND.store(0, Ordering::SeqCst);
            })
            .map_err(|e| e.to_string())?;

        Ok(true)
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
pub fn set_clipboard_listener_enabled(app: tauri::AppHandle, enabled: bool) -> Result<bool, String> {
    imp::set_enabled(app, enabled)
}
