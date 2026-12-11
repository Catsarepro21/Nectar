use windows::Win32::Foundation::{HWND, HGLOBAL};
use windows::Win32::System::Com::{CoCreateInstance, CLSCTX_ALL, IPersistFile, CLSCTX_INPROC_SERVER};
use windows::Win32::System::Com::StructuredStorage::{CreateStreamOnHGlobal, GetHGlobalFromStream};
use windows::Win32::UI::Shell::{IShellLinkW, ShellLink};
use windows::core::Interface;
use windows::Win32::UI::WindowsAndMessaging::HICON;
use windows::Win32::Graphics::Imaging::{IWICImagingFactory, CLSID_WICImagingFactory, GUID_ContainerFormatPng, WICBitmapEncoderNoCache, GUID_WICPixelFormat32bppPBGRA};
use base64::{Engine as _, engine::general_purpose};
use std::path::PathBuf;
use std::sync::OnceLock;
use tauri::Manager;

pub fn resolve_shortcut(path: &str) -> Option<(String, String)> {
    unsafe {
        let shell_link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_ALL).ok()?;
        let persist_file: IPersistFile = shell_link.cast().ok()?;
        
        let wide_path: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
        persist_file.Load(windows::core::PCWSTR(wide_path.as_ptr()), windows::Win32::System::Com::STGM(0)).ok()?;
        
        let _ = shell_link.Resolve(HWND(std::ptr::null_mut()), 1 | 16 | 32); 
        
        let mut buffer = [0u16; 260];
        let mut data = windows::Win32::Storage::FileSystem::WIN32_FIND_DATAW::default();
        shell_link.GetPath(&mut buffer, &mut data, 0).ok()?;
        
        let mut arg_buffer = [0u16; 1024];
        let _ = shell_link.GetArguments(&mut arg_buffer);

        let target = String::from_utf16_lossy(&buffer).trim_matches(char::from(0)).to_string();
        let args = String::from_utf16_lossy(&arg_buffer).trim_matches(char::from(0)).to_string();
        
        if target.trim().is_empty() { None } else { Some((target, args)) }
    }
}

pub static ORIGINAL_TRAY_RECT: std::sync::Mutex<Option<windows::Win32::Foundation::RECT>> = std::sync::Mutex::new(None);
static ORIGINAL_SEC_TRAY_RECTS: std::sync::Mutex<Vec<(isize, windows::Win32::Foundation::RECT)>> = std::sync::Mutex::new(Vec::new());
static ORIGINAL_TASKBAR_STATE: std::sync::atomic::AtomicI32 = std::sync::atomic::AtomicI32::new(-1);

static TASKBAR_MARKER: OnceLock<PathBuf> = OnceLock::new();

/// Point the crash-recovery marker at this user's app config dir (called from setup).
pub fn init_taskbar_marker(app: &tauri::AppHandle) {
    if let Ok(dir) = app.path().app_config_dir() {
        let _ = TASKBAR_MARKER.set(dir.join("taskbar_hidden.flag"));
    }
}

pub fn taskbar_marker_exists() -> bool {
    TASKBAR_MARKER.get().is_some_and(|p| p.exists())
}

fn rect_is_on_screen(r: &windows::Win32::Foundation::RECT) -> bool {
    r.left > -5000 && r.top > -5000
}

unsafe fn monitor_rects() -> Vec<(windows::Win32::Foundation::RECT, bool)> {
    use windows::Win32::Foundation::{LPARAM, RECT};
    use windows::Win32::Graphics::Gdi::{EnumDisplayMonitors, GetMonitorInfoW, HDC, HMONITOR, MONITORINFO};

    unsafe extern "system" fn collect(hmon: HMONITOR, _: HDC, _: *mut RECT, lparam: LPARAM) -> windows::core::BOOL {
        let list = &mut *(lparam.0 as *mut Vec<(RECT, bool)>);
        let mut mi = MONITORINFO { cbSize: std::mem::size_of::<MONITORINFO>() as u32, ..Default::default() };
        if GetMonitorInfoW(hmon, &mut mi).as_bool() {
            list.push((mi.rcMonitor, mi.dwFlags & 1 != 0));
        }
        windows::core::BOOL(1)
    }
    let mut monitors: Vec<(RECT, bool)> = Vec::new();
    let _ = EnumDisplayMonitors(None, None, Some(collect), LPARAM(&mut monitors as *mut _ as isize));
    monitors
}

fn taskbar_monitor(monitors: &[(windows::Win32::Foundation::RECT, bool)], primary: bool, taskbar: &windows::Win32::Foundation::RECT) -> Option<windows::Win32::Foundation::RECT> {
    if primary {
        monitors.iter().find(|(_, is_primary)| *is_primary).map(|(r, _)| *r)
    } else {
        let width = taskbar.right - taskbar.left;
        monitors.iter().find(|(r, is_primary)| !*is_primary && r.left == taskbar.left && r.right == taskbar.right)
            .or_else(|| monitors.iter().find(|(r, is_primary)| !*is_primary && r.right - r.left == width))
            .or_else(|| monitors.iter().find(|(_, is_primary)| !*is_primary))
            .map(|(r, _)| *r)
    }
}

unsafe fn park_below_monitor(hwnd: windows::Win32::Foundation::HWND, primary: bool) {
    use windows::Win32::Foundation::RECT;
    use windows::Win32::UI::WindowsAndMessaging::{GetWindowRect, SetWindowPos, SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOZORDER};
    let mut cur = RECT::default();
    let _ = GetWindowRect(hwnd, &mut cur);
    let (x, y) = match taskbar_monitor(&monitor_rects(), primary, &cur) {
        Some(m) => (m.left, m.bottom),
        None => (-10000, -10000),
    };
    let _ = SetWindowPos(hwnd, None, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
}

unsafe fn restore_tray_position(hwnd: windows::Win32::Foundation::HWND, primary: bool, saved: Option<windows::Win32::Foundation::RECT>) {
    use windows::Win32::Foundation::RECT;
    use windows::Win32::UI::WindowsAndMessaging::{GetWindowRect, SetWindowPos, SWP_NOACTIVATE, SWP_NOSIZE, SWP_NOZORDER};

    if let Some(r) = saved {
        if rect_is_on_screen(&r) {
            let _ = SetWindowPos(hwnd, None, r.left, r.top, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            return;
        }
    }

    let mut cur = RECT::default();
    let _ = GetWindowRect(hwnd, &mut cur);
    let h = cur.bottom - cur.top;
    let monitors = monitor_rects();
    let inside_a_monitor = monitors.iter().any(|(m, _)| cur.left >= m.left && cur.top >= m.top && cur.right <= m.right && cur.bottom <= m.bottom);
    if inside_a_monitor { return; }

    if let Some(mon) = taskbar_monitor(&monitors, primary, &cur) {
        let _ = SetWindowPos(hwnd, None, mon.left, mon.bottom - h, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
}

/// The marker stores the user's own taskbar state from before we forced auto-hide,
/// so a crash can't lose it. Old markers just have "1".
fn marker_contents(original_state: i32) -> String {
    format!("abstate={original_state}")
}

fn parse_marker_state(contents: &str) -> Option<i32> {
    contents.trim().strip_prefix("abstate=")?.parse().ok()
}

/// Restores the taskbar after a session died with it hidden, using the state saved in the marker.
pub fn restore_taskbar_after_crash() {
    let saved = TASKBAR_MARKER
        .get()
        .and_then(|p| std::fs::read_to_string(p).ok())
        .and_then(|contents| parse_marker_state(&contents));
    if let Some(state) = saved {
        ORIGINAL_TASKBAR_STATE.store(state, std::sync::atomic::Ordering::Relaxed);
    }
    set_taskbar_visibility(true, true);
}

pub fn secondary_taskbars() -> Vec<windows::Win32::Foundation::HWND> {
    use windows::Win32::UI::WindowsAndMessaging::FindWindowExA;
    let mut taskbars = Vec::new();
    let mut previous = None;
    loop {
        let next = unsafe {
            FindWindowExA(None, previous, windows::core::PCSTR(c"Shell_SecondaryTrayWnd".as_ptr() as *const u8), windows::core::PCSTR::null())
        };
        match next {
            Ok(hwnd) if !hwnd.0.is_null() => {
                taskbars.push(hwnd);
                previous = Some(hwnd);
            }
            _ => break,
        }
    }
    taskbars
}

pub fn set_taskbar_visibility(visible: bool, always_on_top: bool) {
    if visible {
        crate::state::NATIVE_TASKBAR_HIDDEN.store(false, std::sync::atomic::Ordering::SeqCst);
    }

    unsafe {
        use windows::Win32::UI::WindowsAndMessaging::{FindWindowA, ShowWindow, SW_HIDE, SW_SHOW, GetWindowRect};
        use windows::Win32::UI::Shell::{SHAppBarMessage, APPBARDATA, ABM_SETSTATE, ABM_GETSTATE};

        // Startup retries and display handlers can try to hide the taskbar after shutdown restored it.
        if !visible && crate::state::SHUTTING_DOWN.load(std::sync::atomic::Ordering::Relaxed) {
            return;
        }

        let tray_class = windows::core::PCSTR(c"Shell_TrayWnd".as_ptr() as *const u8);

        // Save original taskbar state before modifying
        if ORIGINAL_TASKBAR_STATE.load(std::sync::atomic::Ordering::Relaxed) == -1 {
            let mut get_abd = APPBARDATA { cbSize: std::mem::size_of::<APPBARDATA>() as u32, ..Default::default() };
            let original_state = SHAppBarMessage(ABM_GETSTATE, &mut get_abd);
            ORIGINAL_TASKBAR_STATE.store(original_state as i32, std::sync::atomic::Ordering::Relaxed);
        }

        // Crash marker: written when hidden so the next launch can undo it after a force kill.
        // Written after the original state is known so it can carry it.
        if visible {
            if let Some(p) = TASKBAR_MARKER.get() {
                let _ = std::fs::remove_file(p);
            }
        } else if let Some(p) = TASKBAR_MARKER.get() {
            if !p.exists() {
                let original = ORIGINAL_TASKBAR_STATE.load(std::sync::atomic::Ordering::Relaxed);
                let _ = std::fs::write(p, marker_contents(original));
            }
        }

        let state_val = if visible {
            let orig = ORIGINAL_TASKBAR_STATE.load(std::sync::atomic::Ordering::Relaxed);
            if orig != -1 {
                orig as isize
            } else if always_on_top {
                2
            } else {
                1
            }
        } else {
            1
        };

        // 1. Set the taskbar state (Auto-hide or Always-on-top)
        let mut abd = APPBARDATA { 
            cbSize: std::mem::size_of::<APPBARDATA>() as u32, 
            lParam: windows::Win32::Foundation::LPARAM(state_val), 
            ..Default::default() 
        };
        SHAppBarMessage(ABM_SETSTATE, &mut abd);

        // 2. Control visibility of the primary taskbar
        if let Ok(tray_hwnd) = FindWindowA(tray_class, windows::core::PCSTR::null()) {
            use windows::Win32::UI::WindowsAndMessaging::{IsWindowVisible, GetWindowLongA, SetWindowLongA, GWL_EXSTYLE, WS_EX_LAYERED, WS_EX_TRANSPARENT, SetLayeredWindowAttributes, LWA_ALPHA};
            if visible {
                // Revert any lingering WS_EX_LAYERED / WS_EX_TRANSPARENT left by
                // open_system_tray if the user quit before the tray thread cleaned up.
                let ex = GetWindowLongA(tray_hwnd, GWL_EXSTYLE);
                let cleaned = ex & !(WS_EX_LAYERED.0 as i32) & !(WS_EX_TRANSPARENT.0 as i32);
                if cleaned != ex {
                    let _ = SetWindowLongA(tray_hwnd, GWL_EXSTYLE, cleaned);
                    let _ = SetLayeredWindowAttributes(tray_hwnd, windows::Win32::Foundation::COLORREF(0), 255, LWA_ALPHA);
                }
                let saved = ORIGINAL_TRAY_RECT.lock().ok().and_then(|g| *g);
                restore_tray_position(tray_hwnd, true, saved);
                let _ = ShowWindow(tray_hwnd, SW_SHOW);

                {
                    use windows::Win32::Graphics::Gdi::{RedrawWindow, RDW_INVALIDATE, RDW_ALLCHILDREN, RDW_UPDATENOW, RDW_FRAME, RDW_ERASE};
                    let _ = RedrawWindow(Some(tray_hwnd), None, None, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW | RDW_FRAME | RDW_ERASE);

                    use windows::Win32::UI::WindowsAndMessaging::{SendMessageTimeoutA, HWND_BROADCAST, WM_SETTINGCHANGE, SMTO_ABORTIFHUNG};
                    use windows::Win32::Foundation::{WPARAM, LPARAM};
                    let param = c"TraySettings";
                    let mut result: usize = 0;
                    let _ = SendMessageTimeoutA(HWND_BROADCAST, WM_SETTINGCHANGE, WPARAM(0), LPARAM(param.as_ptr() as isize), SMTO_ABORTIFHUNG, 100, Some(&mut result));
                }
            } else {
                let has_rect = ORIGINAL_TRAY_RECT.lock().map(|g| g.is_some()).unwrap_or(false);
                if !has_rect {
                    let mut rect = windows::Win32::Foundation::RECT::default();
                    let _ = GetWindowRect(tray_hwnd, &mut rect);
                    if rect_is_on_screen(&rect) && IsWindowVisible(tray_hwnd).as_bool() {
                        if let Ok(mut guard) = ORIGINAL_TRAY_RECT.lock() {
                            *guard = Some(rect);
                        }
                    }
                }
                let _ = ShowWindow(tray_hwnd, SW_HIDE);
                // Move it far off-screen to prevent any "thin line" artifacts or flashes
                park_below_monitor(tray_hwnd, true);
            }
        }

        // 3. Control visibility of secondary taskbars (multi-monitor)
        for secondary_tray_hwnd in secondary_taskbars() {
            use windows::Win32::UI::WindowsAndMessaging::{IsWindowVisible};
            let key = secondary_tray_hwnd.0 as isize;
            if visible {
                let saved = ORIGINAL_SEC_TRAY_RECTS.lock().ok().and_then(|g| g.iter().find(|(k, _)| *k == key).map(|(_, r)| *r));
                restore_tray_position(secondary_tray_hwnd, false, saved);
                let _ = ShowWindow(secondary_tray_hwnd, SW_SHOW);
                {
                    use windows::Win32::Graphics::Gdi::{RedrawWindow, RDW_INVALIDATE, RDW_ALLCHILDREN, RDW_UPDATENOW, RDW_FRAME, RDW_ERASE};
                    let _ = RedrawWindow(Some(secondary_tray_hwnd), None, None, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_UPDATENOW | RDW_FRAME | RDW_ERASE);
                }
            } else {
                let has_sec_rect = ORIGINAL_SEC_TRAY_RECTS.lock().map(|g| g.iter().any(|(k, _)| *k == key)).unwrap_or(false);
                if !has_sec_rect {
                    let mut rect = windows::Win32::Foundation::RECT::default();
                    let _ = GetWindowRect(secondary_tray_hwnd, &mut rect);
                    if rect_is_on_screen(&rect) && IsWindowVisible(secondary_tray_hwnd).as_bool() {
                        if let Ok(mut guard) = ORIGINAL_SEC_TRAY_RECTS.lock() {
                            guard.push((key, rect));
                        }
                    }
                }
                let _ = ShowWindow(secondary_tray_hwnd, SW_HIDE);
                park_below_monitor(secondary_tray_hwnd, false);
            }
        }

        if visible {
            use windows::Win32::UI::WindowsAndMessaging::{SendMessageTimeoutW, HWND_BROADCAST, WM_SETTINGCHANGE, SMTO_ABORTIFHUNG};
            let setting: Vec<u16> = "TraySettings".encode_utf16().chain(std::iter::once(0)).collect();
            let _ = SendMessageTimeoutW(
                HWND_BROADCAST,
                WM_SETTINGCHANGE,
                windows::Win32::Foundation::WPARAM(0),
                windows::Win32::Foundation::LPARAM(setting.as_ptr() as isize),
                SMTO_ABORTIFHUNG,
                1000,
                None,
            );
        }
    }
}

pub fn exe_description(path: &str) -> Option<String> {
    let cache = crate::state::PROCESS_NAME_CACHE.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()));
    let now = get_now_ms();
    crate::bounded_cache::cached_exe_description_with(cache, path, now, exe_description_uncached)
}

fn exe_description_uncached(path: &str) -> Option<String> {
    use windows::Win32::Storage::FileSystem::{GetFileVersionInfoSizeW, GetFileVersionInfoW, VerQueryValueW};

    unsafe {
        let wide = |s: &str| -> Vec<u16> { s.encode_utf16().chain(std::iter::once(0)).collect() };
        let path_w = wide(path);
        let size = GetFileVersionInfoSizeW(windows::core::PCWSTR(path_w.as_ptr()), None);
        if size == 0 {
            return None;
        }
        let mut buf = vec![0u8; size as usize];
        if GetFileVersionInfoW(windows::core::PCWSTR(path_w.as_ptr()), None, size, buf.as_mut_ptr() as *mut _).is_err() {
            return None;
        }
        let query = |sub: &str| -> Option<(*mut std::ffi::c_void, u32)> {
            let sub_w = wide(sub);
            let mut ptr: *mut std::ffi::c_void = std::ptr::null_mut();
            let mut len = 0u32;
            let ok = VerQueryValueW(buf.as_ptr() as *const _, windows::core::PCWSTR(sub_w.as_ptr()), &mut ptr, &mut len);
            if ok.as_bool() && !ptr.is_null() && len > 0 { Some((ptr, len)) } else { None }
        };
        let (ptr, trans_len) = query("\\VarFileInfo\\Translation")?;
        if trans_len < 4 {
            return None;
        }
        let translation = std::slice::from_raw_parts(ptr as *const u8, 4);
        let lang = u16::from_le_bytes([translation[0], translation[1]]);
        let codepage = u16::from_le_bytes([translation[2], translation[3]]);
        let (desc, desc_len) = query(&format!("\\StringFileInfo\\{:04x}{:04x}\\FileDescription", lang, codepage))?;
        let chars = std::slice::from_raw_parts(desc as *const u16, desc_len as usize);
        let s = String::from_utf16_lossy(chars)
            .trim_end_matches('\0')
            .trim()
            .to_string();
        if s.is_empty() { None } else { Some(s) }
    }
}

pub unsafe fn icon_from_absolute_pidl(pidl: *const windows::Win32::UI::Shell::Common::ITEMIDLIST) -> Option<String> {
    use windows::Win32::UI::Shell::{SHGetFileInfoW, SHFILEINFOW, SHGFI_ICON, SHGFI_LARGEICON, SHGFI_PIDL};
    use windows::Win32::UI::WindowsAndMessaging::DestroyIcon;
    let mut shfi: SHFILEINFOW = std::mem::zeroed();
    let res = SHGetFileInfoW(
        windows::core::PCWSTR(pidl as *const u16),
        Default::default(),
        Some(&mut shfi),
        std::mem::size_of::<SHFILEINFOW>() as u32,
        SHGFI_ICON | SHGFI_LARGEICON | SHGFI_PIDL,
    );
    if res != 0 && !shfi.hIcon.is_invalid() {
        let b64 = icon_to_base64(shfi.hIcon);
        let _ = DestroyIcon(shfi.hIcon);
        b64
    } else {
        None
    }
}

pub unsafe fn icon_from_parsing_name(name: &str) -> Option<String> {
    use windows::Win32::System::Com::CoTaskMemFree;
    use windows::Win32::UI::Shell::SHParseDisplayName;
    let wide: Vec<u16> = name.encode_utf16().chain(std::iter::once(0)).collect();
    let mut pidl = std::ptr::null_mut();
    SHParseDisplayName(windows::core::PCWSTR(wide.as_ptr()), None, &mut pidl, 0, None).ok()?;
    if pidl.is_null() { return None; }
    let icon = icon_from_absolute_pidl(pidl);
    CoTaskMemFree(Some(pidl as *const _));
    icon
}

pub unsafe fn icon_from_shell_image_factory(path: &str, size: i32) -> Option<String> {
    use windows::Win32::Foundation::SIZE;
    use windows::Win32::Graphics::Gdi::DeleteObject;
    use windows::Win32::UI::Shell::{IShellItemImageFactory, SHCreateItemFromParsingName, SIIGBF, SIIGBF_BIGGERSIZEOK, SIIGBF_ICONONLY};

    let trimmed = path.trim();
    if trimmed.is_empty() {
        return None;
    }
    let wide: Vec<u16> = trimmed.encode_utf16().chain(std::iter::once(0)).collect();
    let factory: IShellItemImageFactory =
        SHCreateItemFromParsingName(windows::core::PCWSTR(wide.as_ptr()), None).ok()?;

    let target = SIZE { cx: size, cy: size };
    let hbitmap = factory
        .GetImage(target, SIIGBF(SIIGBF_ICONONLY.0 | SIIGBF_BIGGERSIZEOK.0))
        .or_else(|_| factory.GetImage(target, SIIGBF_BIGGERSIZEOK))
        .ok()?;
    if hbitmap.0.is_null() {
        return None;
    }

    let result = hbitmap_to_base64(hbitmap);
    let _ = DeleteObject(hbitmap.into());
    result
}

unsafe fn hicon_to_png_via_draw_icon_ex(hicon: HICON) -> Option<Vec<u8>> {
    use windows::Win32::Graphics::Gdi::{
        CreateCompatibleDC, CreateDIBSection, DeleteDC, DeleteObject, GetObjectW, SelectObject,
        BITMAP, BITMAPINFO, BITMAPINFOHEADER, BI_RGB, DIB_RGB_COLORS,
    };
    use windows::Win32::UI::WindowsAndMessaging::{DrawIconEx, GetIconInfo, DI_NORMAL, ICONINFO};

    let mut info = ICONINFO::default();
    if GetIconInfo(hicon, &mut info).is_err() {
        return None;
    }

    let mut size: i32 = 64;
    if !info.hbmColor.is_invalid() {
        let mut bm = BITMAP::default();
        if GetObjectW(
            info.hbmColor.into(),
            std::mem::size_of::<BITMAP>() as i32,
            Some(&mut bm as *mut _ as *mut _),
        ) > 0
            && bm.bmWidth > 0
        {
            size = bm.bmWidth.max(bm.bmHeight).clamp(16, 256);
        }
    } else if !info.hbmMask.is_invalid() {
        let mut bm = BITMAP::default();
        if GetObjectW(
            info.hbmMask.into(),
            std::mem::size_of::<BITMAP>() as i32,
            Some(&mut bm as *mut _ as *mut _),
        ) > 0
            && bm.bmWidth > 0
        {
            size = bm.bmWidth.clamp(16, 256);
        }
    }

    if !info.hbmColor.is_invalid() {
        let _ = DeleteObject(info.hbmColor.into());
    }
    if !info.hbmMask.is_invalid() {
        let _ = DeleteObject(info.hbmMask.into());
    }

    let hdc = CreateCompatibleDC(None);
    if hdc.is_invalid() {
        return None;
    }

    let bmi = BITMAPINFO {
        bmiHeader: BITMAPINFOHEADER {
            biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: size,
            biHeight: -size,
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB.0,
            ..Default::default()
        },
        ..Default::default()
    };

    let mut bits_blk: *mut std::ffi::c_void = std::ptr::null_mut();
    let hbmp_blk = CreateDIBSection(Some(hdc), &bmi, DIB_RGB_COLORS, &mut bits_blk, None, 0).ok()?;
    let mut bits_wht: *mut std::ffi::c_void = std::ptr::null_mut();
    let hbmp_wht = match CreateDIBSection(Some(hdc), &bmi, DIB_RGB_COLORS, &mut bits_wht, None, 0) {
        Ok(b) => b,
        Err(_) => {
            let _ = DeleteObject(hbmp_blk.into());
            let _ = DeleteDC(hdc);
            return None;
        }
    };

    let pixel_count = (size as usize) * (size as usize);
    let blk_slice = std::slice::from_raw_parts_mut(bits_blk as *mut u32, pixel_count);
    let wht_slice = std::slice::from_raw_parts_mut(bits_wht as *mut u32, pixel_count);
    blk_slice.fill(0x0000_0000);
    wht_slice.fill(0x00FF_FFFF);

    let prev = SelectObject(hdc, hbmp_blk.into());
    let ok_blk = DrawIconEx(hdc, 0, 0, hicon, size, size, 0, None, DI_NORMAL).is_ok();
    SelectObject(hdc, hbmp_wht.into());
    let ok_wht = DrawIconEx(hdc, 0, 0, hicon, size, size, 0, None, DI_NORMAL).is_ok();
    SelectObject(hdc, prev);

    let mut rgba = image::RgbaImage::new(size as u32, size as u32);
    let mut has_visible = false;
    if ok_blk && ok_wht {
        for i in 0..pixel_count {
            let b_px = blk_slice[i];
            let w_px = wht_slice[i];
            let rb = ((b_px >> 16) & 0xFF) as i32;
            let gb = ((b_px >> 8) & 0xFF) as i32;
            let bb = (b_px & 0xFF) as i32;
            let rw = ((w_px >> 16) & 0xFF) as i32;
            let gw = ((w_px >> 8) & 0xFF) as i32;
            let bw = (w_px & 0xFF) as i32;

            let diff = ((rw - rb) + (gw - gb) + (bw - bb)) / 3;
            let alpha = (255 - diff).clamp(0, 255);
            if alpha > 0 {
                has_visible = true;
                let r = ((rb * 255) / alpha).clamp(0, 255) as u8;
                let g = ((gb * 255) / alpha).clamp(0, 255) as u8;
                let b = ((bb * 255) / alpha).clamp(0, 255) as u8;
                let x = (i as u32) % (size as u32);
                let y = (i as u32) / (size as u32);
                rgba.put_pixel(x, y, image::Rgba([r, g, b, alpha as u8]));
            }
        }
    }

    let _ = DeleteObject(hbmp_blk.into());
    let _ = DeleteObject(hbmp_wht.into());
    let _ = DeleteDC(hdc);

    if !has_visible {
        return None;
    }

    let mut out = Vec::new();
    image::DynamicImage::ImageRgba8(rgba)
        .write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png)
        .ok()?;
    Some(out)
}

pub unsafe fn icon_to_base64(hicon: HICON) -> Option<String> {
    let wic_png = (|| -> Option<Vec<u8>> {
        let factory: IWICImagingFactory =
            CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER).ok()?;
        let bitmap = factory.CreateBitmapFromHICON(hicon).ok()?;

        let stream = CreateStreamOnHGlobal(HGLOBAL(std::ptr::null_mut()), true).ok()?;
        let encoder = factory.CreateEncoder(&GUID_ContainerFormatPng, std::ptr::null()).ok()?;
        encoder.Initialize(&stream, WICBitmapEncoderNoCache).ok()?;

        let mut frame = None;
        encoder.CreateNewFrame(&mut frame, std::ptr::null_mut()).ok()?;
        let frame = frame?;
        frame.Initialize(None).ok()?;

        let (mut width, mut height) = (0u32, 0u32);
        bitmap.GetSize(&mut width, &mut height).ok()?;
        frame.SetSize(width, height).ok()?;

        let mut format = GUID_WICPixelFormat32bppPBGRA;
        frame.SetPixelFormat(&mut format).ok()?;

        frame.WriteSource(&bitmap, std::ptr::null()).ok()?;
        frame.Commit().ok()?;
        encoder.Commit().ok()?;

        let hglobal = GetHGlobalFromStream(&stream).ok()?;
        let ptr = windows::Win32::System::Memory::GlobalLock(hglobal);
        let size = windows::Win32::System::Memory::GlobalSize(hglobal);
        if ptr.is_null() || size == 0 {
            let _ = windows::Win32::System::Memory::GlobalUnlock(hglobal);
            return None;
        }
        let png_bytes = std::slice::from_raw_parts(ptr as *const u8, size).to_vec();
        let _ = windows::Win32::System::Memory::GlobalUnlock(hglobal);
        Some(png_bytes)
    })();

    let normalized = match wic_png.and_then(|bytes| normalize_icon_padding(&bytes)) {
        Some(n) => n,
        None => {
            let fallback_png = hicon_to_png_via_draw_icon_ex(hicon)?;
            normalize_icon_padding(&fallback_png).unwrap_or(fallback_png)
        }
    };

    let base64_str = general_purpose::STANDARD.encode(&normalized);
    Some(format!("data:image/png;base64,{}", base64_str))
}

// Drops a near-black plate behind an icon (Figma, Zen).
fn strip_dark_plate(img: &mut image::RgbaImage) {
    let (w, h) = img.dimensions();
    if w < 8 || h < 8 { return; }
    let mut minx = w; let mut miny = h; let mut maxx = 0; let mut maxy = 0;
    for y in 0..h { for x in 0..w {
        if img.get_pixel(x, y)[3] > 200 {
            minx = minx.min(x); maxx = maxx.max(x); miny = miny.min(y); maxy = maxy.max(y);
        }
    } }
    if maxx <= minx + 4 || maxy <= miny + 4 { return; }
    let mut ring: Vec<(u32, u32)> = Vec::new();
    for x in minx..=maxx { ring.push((x, miny + 1)); ring.push((x, maxy - 1)); }
    for y in miny..=maxy { ring.push((minx + 1, y)); ring.push((maxx - 1, y)); }
    let mut counts: std::collections::HashMap<[u8; 3], usize> = std::collections::HashMap::new();
    for &(x, y) in &ring {
        let p = img.get_pixel(x, y);
        if p[3] > 200 { *counts.entry([p[0], p[1], p[2]]).or_insert(0) += 1; }
    }
    let Some((&bg, &n)) = counts.iter().max_by_key(|(_, c)| **c) else { return };
    let luma = (bg[0] as u32 * 299 + bg[1] as u32 * 587 + bg[2] as u32 * 114) / 1000;
    if luma > 55 || n * 100 < ring.len() * 70 { return; }
    let near = |p: &image::Rgba<u8>| {
        (0..3).all(|i| (p[i] as i32 - bg[i] as i32).abs() <= 8)
    };
    let mut stack: Vec<(u32, u32)> = ring;
    let mut seen = vec![false; (w * h) as usize];
    while let Some((x, y)) = stack.pop() {
        let idx = (y * w + x) as usize;
        if seen[idx] { continue; }
        seen[idx] = true;
        let p = *img.get_pixel(x, y);
        if p[3] == 0 || !near(&p) { continue; }
        img.put_pixel(x, y, image::Rgba([0, 0, 0, 0]));
        if x > 0 { stack.push((x - 1, y)); }
        if y > 0 { stack.push((x, y - 1)); }
        if x + 1 < w { stack.push((x + 1, y)); }
        if y + 1 < h { stack.push((x, y + 1)); }
    }
}

fn normalize_icon_padding(png_bytes: &[u8]) -> Option<Vec<u8>> {
    const TARGET_FILL_RATIO: f64 = 0.82;

    let img = image::load_from_memory(png_bytes).ok()?;
    let mut rgba = img.to_rgba8();
    for px in rgba.pixels_mut() {
        if px[3] < 4 { *px = image::Rgba([0, 0, 0, 0]); }
    }
    let (w, h) = rgba.dimensions();
    strip_dark_plate(&mut rgba);

    let mut minx = w;
    let mut miny = h;
    let mut maxx: i64 = 0;
    let mut maxy: i64 = 0;
    let mut found = false;
    for y in 0..h {
        for x in 0..w {
            if rgba.get_pixel(x, y)[3] > 10 {
                found = true;
                if x < minx { minx = x; }
                if (x as i64) > maxx { maxx = x as i64; }
                if y < miny { miny = y; }
                if (y as i64) > maxy { maxy = y as i64; }
            }
        }
    }
    if !found { return None; }

    let content_w = (maxx as u32).saturating_sub(minx) + 1;
    let content_h = (maxy as u32).saturating_sub(miny) + 1;
    let content_max = content_w.max(content_h);
    let base_size = w.min(h);
    let current_ratio = content_max as f64 / base_size as f64;

    let canvas_size = if current_ratio > TARGET_FILL_RATIO {
        (content_max as f64 / TARGET_FILL_RATIO).round() as u32
    } else {
        base_size
    };

    let cropped = image::imageops::crop_imm(&rgba, minx, miny, content_w, content_h).to_image();
    let mut canvas = image::RgbaImage::new(canvas_size, canvas_size);
    let ox = ((canvas_size - content_w) / 2) as i64;
    let oy = ((canvas_size - content_h) / 2) as i64;
    image::imageops::overlay(&mut canvas, &cropped, ox, oy);

    let mut out: Vec<u8> = Vec::new();
    image::DynamicImage::ImageRgba8(canvas)
        .write_to(&mut std::io::Cursor::new(&mut out), image::ImageFormat::Png)
        .ok()?;
    Some(out)
}

pub fn get_now_ms() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default().as_millis() as i64
}

fn settings_cache() -> &'static std::sync::Mutex<std::collections::HashMap<String, serde_json::Value>> {
    crate::state::SETTINGS_CACHE.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()))
}

/// Load settings.json into the in-memory cache. Call once at startup.
pub fn init_settings_cache(app: &tauri::AppHandle) {
    use tauri::Manager;
    if let Some(path) = app.path().app_config_dir().ok().map(|p| p.join("settings.json")) {
        if let Ok(content) = std::fs::read_to_string(path) {
            if let Ok(settings) = serde_json::from_str::<std::collections::HashMap<String, serde_json::Value>>(&content) {
                crate::orbit::sync_enabled_from_settings(&settings);
                if let Ok(mut cache) = settings_cache().lock() {
                    *cache = settings;
                }
            }
        }
    }
}

/// Replace the entire settings cache (used by the file watcher on external changes).
pub fn replace_settings_cache(new_settings: std::collections::HashMap<String, serde_json::Value>) {
    crate::orbit::sync_enabled_from_settings(&new_settings);
    if let Ok(mut cache) = settings_cache().lock() {
        *cache = new_settings;
    }
    crate::services::notify_audio_visualizer();
}

pub fn get_nectar_scale(_app: &tauri::AppHandle) -> f64 {
    get_setting_str(_app, "nectar-scale")
        .and_then(|s| s.parse::<f64>().ok())
        .unwrap_or(1.0)
}

/// Read any string value from the settings cache. Returns None if the key is absent.
pub fn setting_flag(key: &str) -> bool {
    let Some(cache) = crate::state::SETTINGS_CACHE.get() else { return false };
    let Ok(guard) = cache.lock() else { return false };
    match guard.get(key) {
        Some(serde_json::Value::Bool(b)) => *b,
        Some(serde_json::Value::String(s)) => s == "true",
        _ => false,
    }
}

pub fn get_setting_str(_app: &tauri::AppHandle, key: &str) -> Option<String> {
    let cache = crate::state::SETTINGS_CACHE.get()?;
    let guard = cache.lock().ok()?;
    guard.get(key)?.as_str().map(|s| s.to_string())
}

/// Re-assert HWND_TOPMOST without activating the window.
pub fn re_assert_topmost(hwnd: HWND) {
    unsafe {
        use windows::Win32::UI::WindowsAndMessaging::{
            SetWindowPos, GetWindowLongPtrW, SetWindowLongPtrW,
            HWND_TOPMOST, SWP_NOMOVE, SWP_NOSIZE, SWP_NOACTIVATE, SWP_NOSENDCHANGING,
            GWL_EXSTYLE, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
        };
        // Set topmost without activating or notifying the window
        let _ = SetWindowPos(
            hwnd,
            Some(HWND_TOPMOST),
            0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOSENDCHANGING,
        );
        // Re-stamp NOACTIVATE + TOOLWINDOW — HWND_TOPMOST can cause these to be reset
        // by the shell on some Windows builds
        let ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE) as usize;
        let keep_focusable = crate::state::KEYBOARD_FOCUS_LABEL.lock().ok().is_some_and(|l| l.is_some());
        let noactivate = if keep_focusable { 0 } else { WS_EX_NOACTIVATE.0 as usize };
        let new_ex = ex | noactivate | WS_EX_TOOLWINDOW.0 as usize;
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new_ex as isize);
    }
    crate::services::trigger_window_style_reconcile();
}

fn mostly_painted(pixels: &[u8]) -> bool {
    pixels.chunks_exact(4).step_by(7).filter(|c| c[0] != 0 || c[1] != 0 || c[2] != 0).count() * 50 > pixels.len() / 28
}

fn encode_thumbnail(mut pixels: Vec<u8>, width: u32, height: u32, max_width: u32, max_height: u32) -> Option<String> {
    for chunk in pixels.chunks_exact_mut(4) {
        chunk.swap(0, 2);
        chunk[3] = 255;
    }
    let mut img = image::RgbaImage::from_raw(width, height, pixels)?;
    if img.width() > max_width || img.height() > max_height {
        let dyn_img = image::DynamicImage::ImageRgba8(img);
        img = dyn_img.resize(max_width, max_height, image::imageops::FilterType::Lanczos3).into_rgba8();
    }
    let mut buf = std::io::Cursor::new(Vec::new());
    image::write_buffer_with_format(&mut buf, &img, img.width(), img.height(), image::ColorType::Rgba8, image::ImageFormat::Png).ok()?;
    use base64::Engine;
    Some(format!("data:image/png;base64,{}", base64::engine::general_purpose::STANDARD.encode(buf.into_inner())))
}

/// Computes aspect-preserving target dimensions bounded by max_w x max_h.
fn compute_scaled_dimensions(src_w: u32, src_h: u32, max_w: u32, max_h: u32) -> (u32, u32) {
    if src_w == 0 || src_h == 0 || max_w == 0 || max_h == 0 {
        return (src_w.max(1), src_h.max(1));
    }
    if src_w <= max_w && src_h <= max_h {
        return (src_w, src_h);
    }
    let scale = (max_w as f64 / src_w as f64).min(max_h as f64 / src_h as f64);
    let dst_w = ((src_w as f64 * scale).round() as u32).clamp(1, max_w);
    let dst_h = ((src_h as f64 * scale).round() as u32).clamp(1, max_h);
    (dst_w, dst_h)
}

/// Captures an HWND to a base64-encoded PNG thumbnail, scaling it down if it exceeds max_width x max_height.
/// Screen and PrintWindow copy first; Windows Graphics Capture uses a shared Direct3D11 device as fallback.
pub fn capture_hwnd_to_base64(hwnd: HWND, max_width: u32, max_height: u32) -> Option<String> {
    capture_hwnd_gdi(hwnd, max_width, max_height).or_else(|| {
        if !wgc_allowed(hwnd) { return None; }
        crate::diagnostics::log("capture: window copy failed, using Graphics Capture");
        let (pixels, w, h) = crate::capture::capture_window_bgra(hwnd)?;
        if !mostly_painted(&pixels) { return None; }
        encode_thumbnail(pixels, w, h, max_width, max_height)
    })
}

/// Per-window cooldown (ms) to avoid back-to-back WGC fallback spam.
const WGC_WINDOW_COOLDOWN_MS: i64 = 600_000;

fn wgc_rate_limit_allows(
    map: &mut std::collections::HashMap<isize, i64>,
    hwnd_raw: isize,
    now_ms: i64,
    cooldown_ms: i64,
) -> bool {
    if map.get(&hwnd_raw).is_some_and(|t| now_ms - t < cooldown_ms) {
        return false;
    }
    if map.len() > 256 {
        map.retain(|_, ts| now_ms - *ts < cooldown_ms.max(60_000));
    }
    map.insert(hwnd_raw, now_ms);
    true
}

/// Preserve the existing process-wide safety budget until native Windows measurements prove WGC no longer leaks.
fn wgc_allowed(hwnd: HWND) -> bool {
    use std::sync::atomic::{AtomicU32, Ordering};
    static TOTAL: AtomicU32 = AtomicU32::new(0);
    static LAST: std::sync::Mutex<Option<std::collections::HashMap<isize, i64>>> = std::sync::Mutex::new(None);
    let now = crate::services::now_ms();
    let Ok(mut guard) = LAST.lock() else { return false };
    let map = guard.get_or_insert_with(Default::default);
    if TOTAL.load(Ordering::Relaxed) >= 12 { return false; }
    if !wgc_rate_limit_allows(map, hwnd.0 as isize, now, WGC_WINDOW_COOLDOWN_MS) { return false; }
    TOTAL.fetch_add(1, Ordering::Relaxed);
    true
}

fn is_chrome_window(hwnd: HWND) -> bool {
    let mut buf = [0u16; 64];
    let len = unsafe { windows::Win32::UI::WindowsAndMessaging::GetClassNameW(hwnd, &mut buf) } as usize;
    String::from_utf16_lossy(&buf[..len]).starts_with("Chrome_WidgetWin")
}

fn capture_hwnd_gdi(hwnd: HWND, max_width: u32, max_height: u32) -> Option<String> {
    unsafe {
        use windows::Win32::Foundation::RECT;
        use windows::Win32::Graphics::Gdi::{
            CreateCompatibleDC, CreateCompatibleBitmap, SelectObject, DeleteObject, DeleteDC,
            GetDC, ReleaseDC, GetDIBits, StretchBlt, SetStretchBltMode, SetBrushOrgEx,
            HALFTONE, SRCCOPY, BITMAPINFO, BITMAPINFOHEADER, BI_RGB, DIB_RGB_COLORS, HDC,
        };
        use windows::Win32::UI::WindowsAndMessaging::{GetWindowPlacement, WINDOWPLACEMENT, IsWindow};
        use windows::Win32::Graphics::Dwm::{DwmGetWindowAttribute, DWMWA_EXTENDED_FRAME_BOUNDS};
        #[link(name = "user32")]
        extern "system" { pub fn PrintWindow(hwnd: HWND, hdcBlt: HDC, nFlags: u32) -> i32; }

        if !IsWindow(Some(hwnd)).as_bool() { return None; }

        let mut rect = RECT::default();
        let _ = DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, &mut rect as *mut _ as *mut _, std::mem::size_of::<RECT>() as u32);
        if rect.right == 0 && rect.bottom == 0 && windows::Win32::UI::WindowsAndMessaging::GetWindowRect(hwnd, &mut rect).is_err() { return None; }
        let mut width = rect.right - rect.left;
        let mut height = rect.bottom - rect.top;
        if width <= 10 || height <= 10 {
            let mut wp = WINDOWPLACEMENT { length: std::mem::size_of::<WINDOWPLACEMENT>() as u32, ..Default::default() };
            if GetWindowPlacement(hwnd, &mut wp).is_ok() {
                width = wp.rcNormalPosition.right - wp.rcNormalPosition.left;
                height = wp.rcNormalPosition.bottom - wp.rcNormalPosition.top;
            }
        }
        if width <= 100 || height <= 100 || width > 7680 || height > 4320 { return None; }

        let (dst_w, dst_h) = compute_scaled_dimensions(width as u32, height as u32, max_width, max_height);
        let dst_w_i32 = dst_w as i32;
        let dst_h_i32 = dst_h as i32;
        let needs_scale = dst_w_i32 != width || dst_h_i32 != height;

        let hdc_screen = GetDC(None);
        if hdc_screen.is_invalid() { return None; }
        let hdc_dst = CreateCompatibleDC(Some(hdc_screen));
        let hbm_dst = CreateCompatibleBitmap(hdc_screen, dst_w_i32, dst_h_i32);
        if hdc_dst.is_invalid() || hbm_dst.is_invalid() {
            if !hbm_dst.is_invalid() { let _ = DeleteObject(hbm_dst.into()); }
            if !hdc_dst.is_invalid() { let _ = DeleteDC(hdc_dst); }
            ReleaseDC(None, hdc_screen);
            return None;
        }
        let h_old_dst = SelectObject(hdc_dst, hbm_dst.into());
        let _ = SetStretchBltMode(hdc_dst, HALFTONE);
        let _ = SetBrushOrgEx(hdc_dst, 0, 0, None);

        let mut bmi = BITMAPINFO {
            bmiHeader: BITMAPINFOHEADER {
                biSize: std::mem::size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: dst_w_i32,
                biHeight: -dst_h_i32,
                biPlanes: 1,
                biBitCount: 32,
                biCompression: BI_RGB.0,
                biSizeImage: 0,
                biXPelsPerMeter: 0,
                biYPelsPerMeter: 0,
                biClrUsed: 0,
                biClrImportant: 0,
            },
            bmiColors: [windows::Win32::Graphics::Gdi::RGBQUAD::default(); 1],
        };
        let mut pixels = vec![0u8; (dst_w as usize) * (dst_h as usize) * 4];
        let mut read_bits = |pixels: &mut Vec<u8>| {
            GetDIBits(hdc_dst, hbm_dst, 0, dst_h, Some(pixels.as_mut_ptr() as *mut _), &mut bmi, DIB_RGB_COLORS) != 0
                && mostly_painted(pixels)
        };

        let mut captured = false;
        if !is_chrome_window(hwnd) {
            if !needs_scale {
                captured = PrintWindow(hwnd, hdc_dst, 2) != 0 && read_bits(&mut pixels);
            } else {
                let hdc_src = CreateCompatibleDC(Some(hdc_screen));
                let hbm_src = CreateCompatibleBitmap(hdc_screen, width, height);
                if !hdc_src.is_invalid() && !hbm_src.is_invalid() {
                    let h_old_src = SelectObject(hdc_src, hbm_src.into());
                    if PrintWindow(hwnd, hdc_src, 2) != 0
                        && StretchBlt(hdc_dst, 0, 0, dst_w_i32, dst_h_i32, Some(hdc_src), 0, 0, width, height, SRCCOPY).as_bool()
                    {
                        captured = read_bits(&mut pixels);
                    }
                    SelectObject(hdc_src, h_old_src);
                }
                if !hbm_src.is_invalid() { let _ = DeleteObject(hbm_src.into()); }
                if !hdc_src.is_invalid() { let _ = DeleteDC(hdc_src); }
            }
        }

        // PrintWindow fails on elevated and GPU-composited windows, so downscale directly from the screen.
        if !captured {
            let center = windows::Win32::Foundation::POINT { x: (rect.left + rect.right) / 2, y: (rect.top + rect.bottom) / 2 };
            let top = windows::Win32::UI::WindowsAndMessaging::WindowFromPoint(center);
            let on_top = windows::Win32::UI::WindowsAndMessaging::GetAncestor(top, windows::Win32::UI::WindowsAndMessaging::GA_ROOT) == hwnd;
            if on_top && StretchBlt(hdc_dst, 0, 0, dst_w_i32, dst_h_i32, Some(hdc_screen), rect.left, rect.top, width, height, SRCCOPY).as_bool() {
                captured = read_bits(&mut pixels);
            }
        }

        let mut result = None;
        if captured {
            for chunk in pixels.chunks_exact_mut(4) {
                chunk.swap(0, 2);
                chunk[3] = 255;
            }
            if let Ok(Some(png_base64)) = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                if let Some(img) = image::RgbaImage::from_raw(dst_w, dst_h, pixels) {
                    let mut buf = std::io::Cursor::new(Vec::new());
                    if image::write_buffer_with_format(&mut buf, &img, img.width(), img.height(), image::ColorType::Rgba8, image::ImageFormat::Png).is_ok() {
                        use base64::Engine;
                        let b64 = base64::engine::general_purpose::STANDARD.encode(buf.into_inner());
                        return Some(format!("data:image/png;base64,{}", b64));
                    }
                }
                None
            })) {
                result = Some(png_base64);
            }
        }
        SelectObject(hdc_dst, h_old_dst);
        let _ = DeleteObject(hbm_dst.into());
        let _ = DeleteDC(hdc_dst);
        ReleaseDC(None, hdc_screen);

        result
    }
}

/// Icon file a shortcut declares for itself (Firefox web apps, customized shortcuts).
/// Only real image files, icon references into exes/DLLs are ignored.
pub fn get_shortcut_icon_location(path: &str) -> Option<String> {
    unsafe {
        let shell_link: IShellLinkW = CoCreateInstance(&ShellLink, None, CLSCTX_ALL).ok()?;
        let persist_file: IPersistFile = shell_link.cast().ok()?;
        let wide_path: Vec<u16> = path.encode_utf16().chain(std::iter::once(0)).collect();
        persist_file.Load(windows::core::PCWSTR(wide_path.as_ptr()), windows::Win32::System::Com::STGM(0)).ok()?;

        let mut buffer = [0u16; 512];
        let mut index = 0i32;
        shell_link.GetIconLocation(&mut buffer, &mut index).ok()?;

        let raw = String::from_utf16_lossy(&buffer).trim_matches(char::from(0)).trim().to_string();
        if raw.is_empty() { return None; }

        let location = expand_env_vars(&raw);
        let ext = std::path::Path::new(&location).extension()?.to_str()?.to_lowercase();
        if !matches!(ext.as_str(), "ico" | "png" | "jpg" | "jpeg" | "bmp" | "webp" | "gif") { return None; }
        if !std::path::Path::new(&location).exists() { return None; }
        Some(location)
    }
}

/// Expands %VAR% from the process environment.
fn expand_env_vars(input: &str) -> String {
    let mut result = String::with_capacity(input.len());
    let mut rest = input;
    while let Some(start) = rest.find('%') {
        result.push_str(&rest[..start]);
        let after = &rest[start + 1..];
        if let Some(end) = after.find('%') {
            let name = &after[..end];
            if !name.is_empty() && !name.contains(' ') {
                match std::env::var(name) {
                    Ok(value) => result.push_str(&value),
                    Err(_) => {
                        result.push('%');
                        result.push_str(name);
                        result.push('%');
                    }
                }
            } else {
                result.push('%');
                result.push_str(name);
                result.push('%');
            }
            rest = &after[end + 1..];
        } else {
            result.push_str(&rest[start..]);
            rest = "";
            break;
        }
    }
    result.push_str(rest);
    result
}

/// Reads an image file and returns it as a base64 PNG data URI.
pub fn image_file_to_base64(path: &str) -> Option<String> {
    let bytes = std::fs::read(path).ok()?;
    if bytes.len() > 8 * 1024 * 1024 { return None; }

    if bytes.starts_with(&[0x89, b'P', b'N', b'G']) {
        use base64::Engine;
        return Some(format!("data:image/png;base64,{}", general_purpose::STANDARD.encode(&bytes)));
    }

    let img = image::load_from_memory(&bytes).ok()?;
    let mut png: Vec<u8> = Vec::new();
    img.write_to(&mut std::io::Cursor::new(&mut png), image::ImageFormat::Png).ok()?;
    use base64::Engine;
    Some(format!("data:image/png;base64,{}", general_purpose::STANDARD.encode(&png)))
}

/// True for real fullscreen: client area covers the monitor and it isn't a captioned maximized window.
pub fn is_window_fullscreen(hwnd: HWND) -> bool {
    unsafe {
        use windows::Win32::Foundation::{POINT, RECT};
        use windows::Win32::Graphics::Gdi::{ClientToScreen, GetMonitorInfoA, MonitorFromWindow, MONITORINFO, MONITOR_DEFAULTTONEAREST};
        use windows::Win32::UI::WindowsAndMessaging::{GetClientRect, GetWindowLongW, IsZoomed, GWL_STYLE, WS_CAPTION, WS_MAXIMIZE};

        let monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if monitor.is_invalid() { return false; }
        let mut info = MONITORINFO { cbSize: std::mem::size_of::<MONITORINFO>() as u32, ..Default::default() };
        if !GetMonitorInfoA(monitor, &mut info).as_bool() { return false; }
        let screen = info.rcMonitor;

        let mut client = RECT::default();
        if GetClientRect(hwnd, &mut client).is_err() { return false; }
        let mut top_left = POINT { x: client.left, y: client.top };
        let mut bottom_right = POINT { x: client.right, y: client.bottom };
        let _ = ClientToScreen(hwnd, &mut top_left);
        let _ = ClientToScreen(hwnd, &mut bottom_right);

        let style = GetWindowLongW(hwnd, GWL_STYLE) as u32;
        let is_maximized_standard = (IsZoomed(hwnd).as_bool() || (style & WS_MAXIMIZE.0) != 0) && (style & WS_CAPTION.0) != 0;

        let client_fullscreen = top_left.x <= screen.left && top_left.y <= screen.top
            && bottom_right.x >= screen.right && bottom_right.y >= screen.bottom;
        client_fullscreen && !is_maximized_standard
    }
}

pub fn resolve_executable_path(name: &str) -> Option<String> {
    let trimmed = name.trim().trim_matches('"');
    if trimmed.is_empty() || trimmed.contains('\\') || trimmed.contains('/') { return None; }

    let file = if trimmed.to_lowercase().ends_with(".exe") {
        trimmed.to_string()
    } else {
        format!("{}.exe", trimmed)
    };

    if let Some(path) = app_paths_lookup(&file) {
        if std::path::Path::new(&path).exists() { return Some(path); }
    }
    if let Some(path) = search_system_path(&file) {
        return Some(path);
    }
    known_install_location(&file)
}

/// App Paths registry lookup (HKCU, then HKLM).
fn app_paths_lookup(file: &str) -> Option<String> {
    use windows::Win32::System::Registry::{HKEY, RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ};

    unsafe {
        let subkey: Vec<u16> = format!("Software\\Microsoft\\Windows\\CurrentVersion\\App Paths\\{}", file)
            .encode_utf16()
            .chain(std::iter::once(0))
            .collect();

        for root in [HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE] {
            let mut key = HKEY::default();
            if RegOpenKeyExW(root, windows::core::PCWSTR(subkey.as_ptr()), None, KEY_READ, &mut key).0 != 0 { continue; }

            let mut buffer = [0u16; 1024];
            let mut size = (buffer.len() * 2) as u32;
            let status = RegQueryValueExW(
                key,
                windows::core::PCWSTR::null(),
                None,
                None,
                Some(buffer.as_mut_ptr() as *mut u8),
                Some(&mut size),
            );
            let _ = RegCloseKey(key);
            if status.0 != 0 { continue; }

            let value = String::from_utf16_lossy(&buffer[..(size as usize / 2).min(buffer.len())]);
            let value = value.trim_matches(char::from(0)).trim().trim_matches('"').to_string();
            if !value.is_empty() { return Some(value); }
        }
        None
    }
}

/// PATH, System32, Windows.
fn search_system_path(file: &str) -> Option<String> {
    use windows::Win32::Storage::FileSystem::SearchPathW;

    unsafe {
        let wide: Vec<u16> = file.encode_utf16().chain(std::iter::once(0)).collect();
        let mut buffer = vec![0u16; 32768];
        let len = SearchPathW(None, windows::core::PCWSTR(wide.as_ptr()), windows::core::PCWSTR::null(), Some(&mut buffer), None);
        if len == 0 || len as usize >= buffer.len() { return None; }

        let path = String::from_utf16_lossy(&buffer[..len as usize]);
        if std::path::Path::new(&path).exists() { Some(path) } else { None }
    }
}

/// Last resort for apps not in App Paths or PATH.
fn known_install_location(file: &str) -> Option<String> {
    let local = std::env::var("LOCALAPPDATA").unwrap_or_default();
    let home = std::env::var("USERPROFILE").unwrap_or_default();

    let candidates: Vec<String> = match file.to_lowercase().as_str() {
        "code.exe" | "code-insiders.exe" => vec![
            format!("{}\\AppData\\Local\\Programs\\Microsoft VS Code\\Code.exe", home),
            format!("{}\\Programs\\Microsoft VS Code\\Code.exe", local),
            "C:\\Program Files\\Microsoft VS Code\\Code.exe".into(),
            "C:\\Program Files (x86)\\Microsoft VS Code\\Code.exe".into(),
        ],
        "msedge.exe" => vec![
            "C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe".into(),
            "C:\\Program Files\\Microsoft\\Edge\\Application\\msedge.exe".into(),
            format!("{}\\Microsoft\\Edge\\Application\\msedge.exe", local),
        ],
        "notepad.exe" => vec![
            "C:\\Windows\\System32\\notepad.exe".into(),
            "C:\\Windows\\notepad.exe".into(),
        ],
        "explorer.exe" => vec!["C:\\Windows\\explorer.exe".into()],
        _ => Vec::new(),
    };

    candidates.into_iter().find(|c| std::path::Path::new(c).exists())
}

/// The window's AppUserModelID, same identity the taskbar groups by
/// (package id for Store apps, web app id for browser web apps).
pub fn get_window_app_user_model_id(hwnd: HWND) -> Option<String> {
    unsafe {
        use windows::Win32::Foundation::PROPERTYKEY;
        use windows::Win32::System::Com::StructuredStorage::{PropVariantClear, PropVariantToStringAlloc};
        use windows::Win32::UI::Shell::PropertiesSystem::{IPropertyStore, SHGetPropertyStoreForWindow};

        const PKEY_APP_USER_MODEL_ID: PROPERTYKEY = PROPERTYKEY {
            fmtid: windows::core::GUID {
                data1: 0x9F4C2855,
                data2: 0x9F79,
                data3: 0x4B39,
                data4: [0xA8, 0xD0, 0xE1, 0xD4, 0x2D, 0xE1, 0xD5, 0xF3],
            },
            pid: 5,
        };

        let store: IPropertyStore = SHGetPropertyStoreForWindow(hwnd).ok()?;
        let mut prop = store.GetValue(&PKEY_APP_USER_MODEL_ID).ok()?;
        let result = PropVariantToStringAlloc(&prop)
            .ok()
            .map(|pwstr| String::from_utf16_lossy(pwstr.as_wide()).trim().to_string());
        let _ = PropVariantClear(&mut prop);
        result.filter(|s| !s.is_empty())
    }
}

/// HBITMAP to base64 PNG.
pub unsafe fn hbitmap_to_base64(hbitmap: windows::Win32::Graphics::Gdi::HBITMAP) -> Option<String> {
    let factory: IWICImagingFactory = CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER).ok()?;
    let bitmap = factory.CreateBitmapFromHBITMAP(hbitmap, windows::Win32::Graphics::Gdi::HPALETTE::default(), windows::Win32::Graphics::Imaging::WICBitmapUsePremultipliedAlpha).ok()?;
    wic_bitmap_to_base64(&factory, &bitmap)
}

unsafe fn wic_bitmap_to_base64(factory: &IWICImagingFactory, bitmap: &windows::Win32::Graphics::Imaging::IWICBitmapSource) -> Option<String> {
    let stream = CreateStreamOnHGlobal(HGLOBAL(std::ptr::null_mut()), true).ok()?;
    let encoder = factory.CreateEncoder(&GUID_ContainerFormatPng, std::ptr::null()).ok()?;
    encoder.Initialize(&stream, WICBitmapEncoderNoCache).ok()?;
    
    let mut frame = None;
    encoder.CreateNewFrame(&mut frame, std::ptr::null_mut()).ok()?;
    let frame = frame?;
    frame.Initialize(None).ok()?;
    
    let (mut width, mut height) = (0u32, 0u32);
    bitmap.GetSize(&mut width, &mut height).ok()?;
    frame.SetSize(width, height).ok()?;
    
    let mut format = GUID_WICPixelFormat32bppPBGRA;
    frame.SetPixelFormat(&mut format).ok()?;
    
    frame.WriteSource(bitmap, std::ptr::null()).ok()?;
    frame.Commit().ok()?;
    encoder.Commit().ok()?;
    
    let hglobal = GetHGlobalFromStream(&stream).ok()?;
    let ptr = windows::Win32::System::Memory::GlobalLock(hglobal);
    let size = windows::Win32::System::Memory::GlobalSize(hglobal);
    
    let data = std::slice::from_raw_parts(ptr as *const u8, size);
    let base64_str = general_purpose::STANDARD.encode(data);
    
    let _ = windows::Win32::System::Memory::GlobalUnlock(hglobal);
    
    Some(format!("data:image/png;base64,{}", base64_str))
}

#[cfg(test)]
mod tests {
    use super::expand_env_vars;

    #[test]
    fn env_expansion() {
        let out = expand_env_vars("%SystemRoot%\\System32");
        assert!(out.to_lowercase().ends_with("\\system32"), "got {out}");
        assert!(!out.contains('%'), "got {out}");

        // Unknown variables stay verbatim
        assert_eq!(expand_env_vars("%NECTAR_NOT_A_REAL_VAR%\\x"), "%NECTAR_NOT_A_REAL_VAR%\\x");

        // Unclosed percent is left alone
        assert_eq!(expand_env_vars("50% done"), "50% done");

        // Plain paths are untouched
        assert_eq!(expand_env_vars("C:\\plain\\path"), "C:\\plain\\path");
    }

    #[test]
    fn each_secondary_taskbar_keeps_its_own_monitor() {
        use super::taskbar_monitor;
        use windows::Win32::Foundation::RECT;

        let rect = |left, right, top, bottom| RECT { left, top, right, bottom };
        let primary = rect(0, 1920, 0, 1080);
        let left = rect(-1920, 0, 0, 1080);
        let right = rect(1920, 3840, 0, 1080);
        let monitors = [(primary, true), (left, false), (right, false)];

        let on_right = rect(1920, 3840, 1032, 1080);
        assert_eq!(taskbar_monitor(&monitors, false, &on_right), Some(right));
        let on_left = rect(-1920, 0, 1032, 1080);
        assert_eq!(taskbar_monitor(&monitors, false, &on_left), Some(left));

        let stranded = rect(-10000, -8080, -10000, -9952);
        assert_eq!(taskbar_monitor(&monitors, false, &stranded), Some(left));
        assert_eq!(taskbar_monitor(&monitors, true, &on_right), Some(primary));
    }

    #[test]
    fn bare_executable_resolution() {
        use super::resolve_executable_path;

        for name in ["notepad", "notepad.exe", "msedge"] {
            let path = resolve_executable_path(name).unwrap_or_else(|| panic!("{name} did not resolve"));
            assert!(std::path::Path::new(&path).exists(), "{name} -> {path} does not exist");
            assert!(path.to_lowercase().ends_with(".exe"), "{name} -> {path}");
        }

        // Already-qualified paths and nonsense are not resolved
        assert_eq!(resolve_executable_path("C:\\Windows\\notepad.exe"), None);
        assert_eq!(resolve_executable_path("nectar-definitely-not-installed"), None);
        assert_eq!(resolve_executable_path(""), None);
    }

    #[test]
    fn gdi_downscale_keeps_aspect_ratio_and_bounds_ram_under_2mb() {
        use super::compute_scaled_dimensions;

        // 4K 16:9 -> 480x270 (~518 KB BGRA, well below 2 MB)
        let (w4k, h4k) = compute_scaled_dimensions(3840, 2160, 480, 300);
        assert_eq!((w4k, h4k), (480, 270));
        assert!((w4k as usize * h4k as usize * 4) < 2 * 1024 * 1024);

        // 8K 16:9 -> 480x270 (~518 KB BGRA instead of ~132 MB)
        let (w8k, h8k) = compute_scaled_dimensions(7680, 4320, 480, 300);
        assert_eq!((w8k, h8k), (480, 270));
        assert!((w8k as usize * h8k as usize * 4) < 2 * 1024 * 1024);

        // Portrait 1080x1920 -> bounded by max_height 300
        let (wp, hp) = compute_scaled_dimensions(1080, 1920, 480, 300);
        assert_eq!((wp, hp), (169, 300));

        // Already smaller than bounds -> unchanged
        assert_eq!(compute_scaled_dimensions(320, 200, 480, 300), (320, 200));
    }

    #[test]
    fn wgc_per_window_cooldown_handles_distinct_windows() {
        use super::{wgc_rate_limit_allows, WGC_WINDOW_COOLDOWN_MS};
        let mut map = std::collections::HashMap::new();

        // The per-window helper is independent of the separate process-wide safety budget.
        for i in 1..=50isize {
            assert!(wgc_rate_limit_allows(&mut map, i, 10_000, WGC_WINDOW_COOLDOWN_MS));
        }

        // Same window within cooldown is throttled, then allowed after cooldown
        assert!(!wgc_rate_limit_allows(&mut map, 1, 10_500, WGC_WINDOW_COOLDOWN_MS));
        assert!(wgc_rate_limit_allows(&mut map, 1, 10_000 + WGC_WINDOW_COOLDOWN_MS, WGC_WINDOW_COOLDOWN_MS));
    }
}
