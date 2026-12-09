//! Memory-safe, privacy-aware, event-driven Windows clipboard listener & direct paste helper.
//!
//! Uses a dedicated hidden message-only window (`HWND_MESSAGE`) registered via
//! `AddClipboardFormatListener` (`WM_CLIPBOARDUPDATE`, 0x031D). Sleeps at 0% CPU
//! inside `GetMessageW` until Windows delivers a clipboard change event.
//!
//! Safety & privacy guarantees:
//! - Strictly opt-in: thread is only spawned when `set_clipboard_listener_enabled(true)` is called,
//!   and cleanly stopped + joined on `false`.
//! - Bounded memory access: reads `GlobalSize(hmem)` before creating any slice and caps
//!   text to `MAX_CLIP_CHARS`, DIB images to `MAX_DIB_BYTES`, and file drops to `MAX_DROP_FILES`.
//! - Honors Windows privacy clipboard formats (`ExcludeClipboardContentFromMonitorProcessing`,
//!   `CanIncludeInClipboardHistory == 0`, and `Clipboard Viewer Ignore`) before reading any format.
//! - RAII guards ensure `GlobalUnlock` and `CloseClipboard` always run.

use serde::Serialize;

pub const MAX_CLIP_CHARS: usize = 4096;
pub const MAX_DIB_BYTES: usize = 16 * 1024 * 1024;
pub const MAX_IMAGE_DIM: u32 = 8192;
pub const MAX_DROP_FILES: usize = 20;

#[derive(Serialize, Clone, Debug, PartialEq, Eq)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum ClipboardPayload {
    Text {
        text: String,
    },
    #[serde(rename_all = "camelCase")]
    Image {
        label: String,
        thumbnail_data_url: String,
        width: u32,
        height: u32,
        native_image_id: String,
    },
    Files {
        label: String,
        paths: Vec<String>,
    },
}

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

/// Decodes an uncompressed 24-bit or 32-bit Windows CF_DIB buffer into RGBA bytes (width, height, rgba).
/// Strictly bounds-checked so malformed or truncated clipboard payloads can never panic or overread.
pub fn parse_dib_to_rgba(dib: &[u8]) -> Option<(u32, u32, Vec<u8>)> {
    if dib.len() < 40 || dib.len() > MAX_DIB_BYTES {
        return None;
    }
    let header_size = u32::from_le_bytes(dib[0..4].try_into().ok()?) as usize;
    if header_size < 40 || header_size > dib.len() {
        return None;
    }
    let raw_width = i32::from_le_bytes(dib[4..8].try_into().ok()?);
    let raw_height = i32::from_le_bytes(dib[8..12].try_into().ok()?);
    let bit_count = u16::from_le_bytes(dib[14..16].try_into().ok()?);
    let compression = u32::from_le_bytes(dib[16..20].try_into().ok()?);
    let clr_used = u32::from_le_bytes(dib[32..36].try_into().ok()?) as usize;

    if raw_width <= 0 || raw_height == 0 {
        return None;
    }
    let width = raw_width as u32;
    let top_down = raw_height < 0;
    let height = raw_height.unsigned_abs();
    if width > MAX_IMAGE_DIM || height > MAX_IMAGE_DIM {
        return None;
    }
    // Support BI_RGB (0) and BI_BITFIELDS (3) for 24-bit and 32-bit DIBs.
    if (bit_count != 24 && bit_count != 32) || (compression != 0 && compression != 3) {
        return None;
    }

    let mask_bytes = if compression == 3 && header_size == 40 { 12usize } else { 0usize };
    let palette_bytes = clr_used.checked_mul(4)?;
    let pixel_offset = header_size.checked_add(mask_bytes)?.checked_add(palette_bytes)?;
    let bpp = (bit_count / 8) as usize;
    let row_stride = ((width as usize).checked_mul(bpp)?.checked_add(3)?) & !3;
    let needed = pixel_offset.checked_add(row_stride.checked_mul(height as usize)?)?;
    if needed > dib.len() {
        return None;
    }

    let mut rgba = vec![0u8; (width as usize).checked_mul(height as usize)?.checked_mul(4)?];
    for y in 0..(height as usize) {
        let src_y = if top_down { y } else { (height as usize) - 1 - y };
        let src_row = pixel_offset + src_y * row_stride;
        let dst_row = y * (width as usize) * 4;
        for x in 0..(width as usize) {
            let s = src_row + x * bpp;
            let d = dst_row + x * 4;
            rgba[d] = dib[s + 2];     // R
            rgba[d + 1] = dib[s + 1]; // G
            rgba[d + 2] = dib[s];     // B
            rgba[d + 3] = if bpp == 4 {
                let a = dib[s + 3];
                if a == 0 { 255 } else { a }
            } else {
                255
            };
        }
    }
    Some((width, height, rgba))
}

/// Formats a concise display label for a copied file path list.
pub fn format_files_label(paths: &[String]) -> String {
    fn base_name(p: &str) -> &str {
        p.rsplit(['\\', '/'])
            .find(|seg| !seg.is_empty())
            .unwrap_or(p)
    }
    match paths.len() {
        0 => String::new(),
        1 => base_name(&paths[0]).to_string(),
        n => format!("{} (+{} more)", base_name(&paths[0]), n - 1),
    }
}

#[cfg(windows)]
mod imp {
    use super::{
        decode_bounded_utf16, format_files_label, parse_dib_to_rgba, ClipboardPayload,
        MAX_CLIP_CHARS, MAX_DIB_BYTES, MAX_DROP_FILES,
    };
    use base64::Engine;
    use std::collections::VecDeque;
    use std::ffi::c_void;
    use std::io::Cursor;
    use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
    use std::sync::{mpsc, Mutex, OnceLock};
    use std::thread::JoinHandle;
    use std::time::Duration;
    use tauri::{AppHandle, Emitter, Window};
    use windows::core::PCWSTR;
    use windows::Win32::Foundation::{HWND, LPARAM, LRESULT, WPARAM};
    use windows::Win32::System::LibraryLoader::GetModuleHandleW;
    use windows::Win32::System::Threading::{AttachThreadInput, GetCurrentThreadId};
    use windows::Win32::UI::Input::KeyboardAndMouse::{
        SendInput, INPUT, INPUT_0, INPUT_KEYBOARD, KEYBDINPUT, KEYEVENTF_KEYUP, VIRTUAL_KEY,
        VK_CONTROL, VK_V,
    };
    use windows::Win32::UI::WindowsAndMessaging::{
        CreateWindowExW, DefWindowProcW, DestroyWindow, DispatchMessageW, GetForegroundWindow,
        GetMessageW, GetWindowLongPtrW, GetWindowThreadProcessId, IsIconic, IsWindow,
        PostMessageW, RegisterClassW, SetForegroundWindow, SetWindowLongPtrW, ShowWindow,
        TranslateMessage, GWL_EXSTYLE, HWND_MESSAGE, MSG, SW_RESTORE, WM_DESTROY, WM_QUIT,
        WNDCLASSW, WINDOW_EX_STYLE, WINDOW_STYLE, WS_EX_NOACTIVATE,
    };

    const WM_CLIPBOARDUPDATE: u32 = 0x031D;
    const CF_DIB: u32 = 8;
    const CF_UNICODETEXT: u32 = 13;
    const CF_HDROP: u32 = 15;
    const GMEM_MOVEABLE: u32 = 0x0002;
    const MAX_CACHED_IMAGES: usize = 8;
    const THUMB_MAX_DIM: u32 = 96;

    #[link(name = "user32")]
    extern "system" {
        fn AddClipboardFormatListener(hwnd: *mut c_void) -> i32;
        fn RemoveClipboardFormatListener(hwnd: *mut c_void) -> i32;
        fn IsClipboardFormatAvailable(format: u32) -> i32;
        fn RegisterClipboardFormatW(lpsz_format: *const u16) -> u32;
        fn OpenClipboard(hwnd_new_owner: *mut c_void) -> i32;
        fn CloseClipboard() -> i32;
        fn EmptyClipboard() -> i32;
        fn GetClipboardData(format: u32) -> *mut c_void;
        fn SetClipboardData(format: u32, hmem: *mut c_void) -> *mut c_void;
    }

    #[link(name = "kernel32")]
    extern "system" {
        fn GlobalAlloc(uflags: u32, dwbytes: usize) -> *mut c_void;
        fn GlobalFree(hmem: *mut c_void) -> *mut c_void;
        fn GlobalLock(hmem: *mut c_void) -> *mut c_void;
        fn GlobalUnlock(hmem: *mut c_void) -> i32;
        fn GlobalSize(hmem: *mut c_void) -> usize;
    }

    #[link(name = "shell32")]
    extern "system" {
        fn DragQueryFileW(hdrop: *mut c_void, ifile: u32, lpszfile: *mut u16, cch: u32) -> u32;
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
    static IMAGE_SEQ: AtomicU64 = AtomicU64::new(1);
    static SUPPRESS_NEXT_CAPTURE: AtomicBool = AtomicBool::new(false);

    static IMAGE_CACHE: OnceLock<Mutex<VecDeque<(String, Vec<u8>)>>> = OnceLock::new();

    fn image_cache() -> &'static Mutex<VecDeque<(String, Vec<u8>)>> {
        IMAGE_CACHE.get_or_init(|| Mutex::new(VecDeque::with_capacity(MAX_CACHED_IMAGES)))
    }

    fn store_cached_dib(dib_bytes: Vec<u8>) -> String {
        let id = format!("img-{}", IMAGE_SEQ.fetch_add(1, Ordering::Relaxed));
        if let Ok(mut cache) = image_cache().lock() {
            if cache.len() >= MAX_CACHED_IMAGES {
                cache.pop_front();
            }
            cache.push_back((id.clone(), dib_bytes));
        }
        id
    }

    fn get_cached_dib(id: &str) -> Option<Vec<u8>> {
        image_cache()
            .lock()
            .ok()?
            .iter()
            .find(|(k, _)| k == id)
            .map(|(_, bytes)| bytes.clone())
    }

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

    unsafe fn read_clipboard_files() -> Option<ClipboardPayload> {
        if IsClipboardFormatAvailable(CF_HDROP) == 0 {
            return None;
        }
        let handle = GetClipboardData(CF_HDROP);
        if handle.is_null() {
            return None;
        }
        let count = DragQueryFileW(handle, u32::MAX, std::ptr::null_mut(), 0) as usize;
        if count == 0 {
            return None;
        }
        let capped = count.min(MAX_DROP_FILES);
        let mut paths = Vec::with_capacity(capped);
        for i in 0..capped {
            let len = DragQueryFileW(handle, i as u32, std::ptr::null_mut(), 0) as usize;
            if len == 0 || len > 1024 {
                continue;
            }
            let mut buf = vec![0u16; len + 1];
            let written = DragQueryFileW(handle, i as u32, buf.as_mut_ptr(), buf.len() as u32) as usize;
            if written > 0 {
                let path = String::from_utf16_lossy(&buf[..written]);
                if !path.trim().is_empty() {
                    paths.push(path);
                }
            }
        }
        if paths.is_empty() {
            return None;
        }
        let label = format_files_label(&paths);
        Some(ClipboardPayload::Files { label, paths })
    }

    unsafe fn read_clipboard_image() -> Option<ClipboardPayload> {
        if IsClipboardFormatAvailable(CF_DIB) == 0 {
            return None;
        }
        let handle = GetClipboardData(CF_DIB);
        if handle.is_null() {
            return None;
        }
        let byte_size = GlobalSize(handle);
        if byte_size < 40 || byte_size > MAX_DIB_BYTES {
            return None;
        }
        let ptr = GlobalLock(handle);
        if ptr.is_null() {
            return None;
        }
        let _lock_guard = GlobalLockGuard(handle);
        let dib_bytes = std::slice::from_raw_parts(ptr as *const u8, byte_size).to_vec();
        let (width, height, rgba) = parse_dib_to_rgba(&dib_bytes)?;
        let img = image::RgbaImage::from_raw(width, height, rgba)?;
        let thumb = image::DynamicImage::ImageRgba8(img).thumbnail(THUMB_MAX_DIM, THUMB_MAX_DIM);
        let mut png_bytes = Vec::new();
        thumb
            .write_to(&mut Cursor::new(&mut png_bytes), image::ImageFormat::Png)
            .ok()?;
        let encoded = base64::engine::general_purpose::STANDARD.encode(&png_bytes);
        let thumbnail_data_url = format!("data:image/png;base64,{encoded}");
        let native_image_id = store_cached_dib(dib_bytes);
        let label = format!("Screenshot ({width}×{height})");
        Some(ClipboardPayload::Image {
            label,
            thumbnail_data_url,
            width,
            height,
            native_image_id,
        })
    }

    unsafe fn read_clipboard_unicode_text() -> Option<String> {
        if IsClipboardFormatAvailable(CF_UNICODETEXT) == 0 {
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

    pub unsafe fn read_clipboard_payload() -> Option<ClipboardPayload> {
        if OpenClipboard(std::ptr::null_mut()) == 0 {
            return None;
        }
        let _clip_guard = ClipboardGuard;

        if is_privacy_excluded() {
            return None;
        }

        if let Some(files) = read_clipboard_files() {
            return Some(files);
        }
        if let Some(image) = read_clipboard_image() {
            return Some(image);
        }
        if let Some(text) = read_clipboard_unicode_text() {
            return Some(ClipboardPayload::Text { text });
        }
        None
    }

    unsafe fn write_hglobal_to_clipboard(format: u32, bytes: &[u8]) -> Result<(), String> {
        if OpenClipboard(std::ptr::null_mut()) == 0 {
            return Err("Could not open clipboard".to_string());
        }
        let _clip_guard = ClipboardGuard;
        if EmptyClipboard() == 0 {
            return Err("Could not empty clipboard".to_string());
        }
        let hmem = GlobalAlloc(GMEM_MOVEABLE, bytes.len());
        if hmem.is_null() {
            return Err("GlobalAlloc failed".to_string());
        }
        let ptr = GlobalLock(hmem);
        if ptr.is_null() {
            let _ = GlobalFree(hmem);
            return Err("GlobalLock failed".to_string());
        }
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr as *mut u8, bytes.len());
        let _ = GlobalUnlock(hmem);
        if SetClipboardData(format, hmem).is_null() {
            let _ = GlobalFree(hmem);
            return Err("SetClipboardData failed".to_string());
        }
        Ok(())
    }

    fn build_hdrop_bytes(paths: &[String]) -> Vec<u8> {
        // DROPFILES header: 20 bytes (pFiles=20, pt=(0,0), fNC=0, fWide=1)
        let mut out = Vec::with_capacity(20 + paths.len() * 64);
        out.extend_from_slice(&20u32.to_le_bytes());
        out.extend_from_slice(&0i32.to_le_bytes());
        out.extend_from_slice(&0i32.to_le_bytes());
        out.extend_from_slice(&0u32.to_le_bytes());
        out.extend_from_slice(&1u32.to_le_bytes());
        for p in paths {
            for unit in p.encode_utf16() {
                out.extend_from_slice(&unit.to_le_bytes());
            }
            out.extend_from_slice(&0u16.to_le_bytes());
        }
        out.extend_from_slice(&0u16.to_le_bytes());
        out
    }

    fn send_ctrl_v() {
        let inputs = [
            INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VK_CONTROL,
                        ..Default::default()
                    },
                },
            },
            INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VK_V,
                        ..Default::default()
                    },
                },
            },
            INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VK_V,
                        dwFlags: KEYEVENTF_KEYUP,
                        ..Default::default()
                    },
                },
            },
            INPUT {
                r#type: INPUT_KEYBOARD,
                Anonymous: INPUT_0 {
                    ki: KEYBDINPUT {
                        wVk: VK_CONTROL,
                        dwFlags: KEYEVENTF_KEYUP,
                        ..Default::default()
                    },
                },
            },
        ];
        unsafe {
            let _ = SendInput(&inputs, std::mem::size_of::<INPUT>() as i32);
        }
    }

    pub fn paste_item(
        window: Window,
        kind: &str,
        text: Option<String>,
        native_image_id: Option<String>,
        file_paths: Option<Vec<String>>,
    ) -> Result<bool, String> {
        SUPPRESS_NEXT_CAPTURE.store(true, Ordering::SeqCst);
        let write_result = unsafe {
            match kind {
                "text" => {
                    let s = text.ok_or_else(|| "Missing clipboard text".to_string())?;
                    let wide: Vec<u16> = s.encode_utf16().chain(std::iter::once(0)).collect();
                    let bytes = std::slice::from_raw_parts(
                        wide.as_ptr() as *const u8,
                        wide.len() * std::mem::size_of::<u16>(),
                    );
                    write_hglobal_to_clipboard(CF_UNICODETEXT, bytes)
                }
                "image" => {
                    let id = native_image_id.ok_or_else(|| "Missing cached image id".to_string())?;
                    let dib = get_cached_dib(&id)
                        .ok_or_else(|| "Cached image is no longer in memory".to_string())?;
                    write_hglobal_to_clipboard(CF_DIB, &dib)
                }
                "files" => {
                    let paths = file_paths
                        .filter(|p| !p.is_empty())
                        .ok_or_else(|| "Missing clipboard file paths".to_string())?;
                    let bytes = build_hdrop_bytes(&paths);
                    write_hglobal_to_clipboard(CF_HDROP, &bytes)
                }
                _ => Err("Unsupported clipboard item kind".to_string()),
            }
        };
        if let Err(e) = write_result {
            SUPPRESS_NEXT_CAPTURE.store(false, Ordering::SeqCst);
            return Err(e);
        }

        // Drop keyboard focus from Nectar so it returns to WS_EX_NOACTIVATE.
        if let Ok(hwnd) = window.hwnd() {
            unsafe {
                let ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE) as usize;
                let noactivate = WS_EX_NOACTIVATE.0 as usize;
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, (ex | noactivate) as isize);
            }
        }
        if let Ok(mut label) = crate::state::KEYBOARD_FOCUS_LABEL.lock() {
            if label.as_deref() == Some(window.label()) {
                *label = None;
            }
        }

        // Restore the previous external foreground window and synthesize Ctrl+V.
        let target_raw = crate::state::LAST_EXTERNAL_FOREGROUND.load(Ordering::SeqCst);
        if target_raw != 0 {
            unsafe {
                let target = HWND(target_raw as *mut c_void);
                if IsWindow(Some(target)).as_bool() {
                    if IsIconic(target).as_bool() {
                        let _ = ShowWindow(target, SW_RESTORE);
                    }
                    let mine = GetCurrentThreadId();
                    let fg = GetForegroundWindow();
                    let fg_tid = if !fg.is_invalid() {
                        GetWindowThreadProcessId(fg, None)
                    } else {
                        0
                    };
                    let attached =
                        fg_tid != 0 && fg_tid != mine && AttachThreadInput(mine, fg_tid, true).as_bool();
                    let _ = SetForegroundWindow(target);
                    if attached {
                        let _ = AttachThreadInput(mine, fg_tid, false);
                    }
                    std::thread::sleep(Duration::from_millis(45));
                    send_ctrl_v();
                }
            }
        }

        Ok(true)
    }

    unsafe extern "system" fn wnd_proc(
        hwnd: HWND,
        msg: u32,
        wparam: WPARAM,
        lparam: LPARAM,
    ) -> LRESULT {
        if msg == WM_CLIPBOARDUPDATE {
            if SUPPRESS_NEXT_CAPTURE.swap(false, Ordering::SeqCst) {
                return LRESULT(0);
            }
            if let Some(payload) = read_clipboard_payload() {
                if let Ok(guard) = APP_HANDLE.lock() {
                    if let Some(app) = guard.as_ref() {
                        let _ = app.emit("clipboard-updated", payload);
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
        let mut slot = LISTENER.lock().map_err(|_| "Clipboard listener lock poisoned".to_string())?;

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
    use super::ClipboardPayload;
    use tauri::{AppHandle, Window};
    pub fn set_enabled(_app: AppHandle, _enabled: bool) -> Result<bool, String> {
        Ok(false)
    }
    pub unsafe fn read_clipboard_payload() -> Option<ClipboardPayload> {
        None
    }
    pub fn paste_item(
        _window: Window,
        _kind: &str,
        _text: Option<String>,
        _native_image_id: Option<String>,
        _file_paths: Option<Vec<String>>,
    ) -> Result<bool, String> {
        Ok(false)
    }
}

#[tauri::command]
pub fn set_clipboard_listener_enabled(app: tauri::AppHandle, enabled: bool) -> Result<bool, String> {
    imp::set_enabled(app, enabled)
}

#[tauri::command]
pub fn capture_clipboard_now() -> Option<ClipboardPayload> {
    unsafe { imp::read_clipboard_payload() }
}

#[tauri::command]
pub async fn paste_clipboard_item(
    window: tauri::Window,
    kind: String,
    text: Option<String>,
    native_image_id: Option<String>,
    file_paths: Option<Vec<String>>,
) -> Result<bool, String> {
    tauri::async_runtime::spawn_blocking(move || {
        imp::paste_item(window, &kind, text, native_image_id, file_paths)
    })
    .await
    .map_err(|e| e.to_string())?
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

    #[test]
    fn parses_valid_2x1_32bit_dib_and_rejects_truncated() {
        let mut dib = vec![0u8; 40 + 8];
        dib[0..4].copy_from_slice(&40u32.to_le_bytes()); // biSize
        dib[4..8].copy_from_slice(&2i32.to_le_bytes()); // biWidth
        dib[8..12].copy_from_slice(&(-1i32).to_le_bytes()); // top-down biHeight
        dib[12..14].copy_from_slice(&1u16.to_le_bytes()); // biPlanes
        dib[14..16].copy_from_slice(&32u16.to_le_bytes()); // biBitCount
        // Pixel 0: B=10, G=20, R=30, A=255
        dib[40..44].copy_from_slice(&[10, 20, 30, 255]);
        // Pixel 1: B=40, G=50, R=60, A=0 (treated as opaque 255)
        dib[44..48].copy_from_slice(&[40, 50, 60, 0]);

        let (w, h, rgba) = parse_dib_to_rgba(&dib).expect("valid DIB should decode");
        assert_eq!((w, h), (2, 1));
        assert_eq!(rgba, vec![30, 20, 10, 255, 60, 50, 40, 255]);

        // Truncated DIB must safely return None
        assert!(parse_dib_to_rgba(&dib[..44]).is_none());
    }

    #[test]
    fn formats_file_drop_labels_cleanly() {
        assert_eq!(format_files_label(&[]), "");
        assert_eq!(
            format_files_label(&["C:\\Users\\Me\\Documents\\spec.pdf".to_string()]),
            "spec.pdf"
        );
        assert_eq!(
            format_files_label(&[
                "C:\\a\\one.png".to_string(),
                "C:\\a\\two.png".to_string(),
                "C:\\a\\three.png".to_string(),
            ]),
            "one.png (+2 more)"
        );
    }
}
