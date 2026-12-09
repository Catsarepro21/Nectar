//! On-demand radial switcher. Reuses Nectar's existing window enumeration,
//! thumbnail cache, WebView2 suspend pattern, and activation path. No second executable or keyboard hook.
use std::sync::{Mutex, atomic::{AtomicBool, AtomicIsize, Ordering}};
use serde::Serialize;
use tauri::{AppHandle, Emitter, Manager, PhysicalPosition, Position, WebviewUrl, WebviewWindow, WebviewWindowBuilder};
use windows::Win32::Foundation::{HWND, POINT, RECT};
use windows::Win32::Graphics::Gdi::{
    GetMonitorInfoW, MonitorFromPoint, MonitorFromWindow, HMONITOR, MONITORINFO, MONITORINFOEXW,
    MONITOR_DEFAULTTONEAREST,
};
use windows::Win32::UI::WindowsAndMessaging::{
    GetCursorPos, GetForegroundWindow, GetWindowThreadProcessId, IsWindow, ShowWindow, SW_MINIMIZE,
};

static BUILDING: AtomicBool = AtomicBool::new(false);
static INITIALIZED: AtomicBool = AtomicBool::new(false);
static ORIGINAL: AtomicIsize = AtomicIsize::new(0);
static ACTIVE_MONITOR_ID: Mutex<String> = Mutex::new(String::new());
static ALLOWED: Mutex<Vec<(isize, u32)>> = Mutex::new(Vec::new());
const LABEL: &str = "orbit";
const ORBIT_WIDTH: f64 = 624.0;
const ORBIT_HEIGHT: f64 = 664.0;

#[derive(Serialize)]
pub struct OrbitEntry {
    hwnd: isize,
    name: String,
    title: String,
    path: String,
    icon: Option<String>,
    focused_at: i64,
    current: bool,
    monitor_id: String,
}

#[derive(Serialize)]
pub struct OrbitSnapshot {
    entries: Vec<OrbitEntry>,
    active_monitor_id: String,
    default_layout: String,
    default_scope: String,
}

fn pid_for(hwnd: isize) -> Option<u32> {
    if hwnd == 0 { return None; }
    unsafe {
        let h = HWND(hwnd as *mut _);
        if !IsWindow(Some(h)).as_bool() { return None; }
        let mut pid = 0;
        GetWindowThreadProcessId(h, Some(&mut pid));
        if pid == 0 || pid == std::process::id() { None } else { Some(pid) }
    }
}

fn monitor_info_for(hmon: HMONITOR) -> Option<(String, RECT)> {
    if hmon.0.is_null() { return None; }
    unsafe {
        let mut info = MONITORINFOEXW::default();
        info.monitorInfo.cbSize = std::mem::size_of::<MONITORINFOEXW>() as u32;
        if GetMonitorInfoW(hmon, (&mut info as *mut MONITORINFOEXW).cast::<MONITORINFO>()).as_bool() {
            let len = info.szDevice.iter().position(|&c| c == 0).unwrap_or(info.szDevice.len());
            let id = String::from_utf16_lossy(&info.szDevice[..len]);
            let id = if id.is_empty() { format!("hmon-{}", hmon.0 as isize) } else { id };
            Some((id, info.monitorInfo.rcWork))
        } else {
            None
        }
    }
}

fn monitor_id_for_hwnd(hwnd: isize) -> String {
    if hwnd == 0 { return String::new(); }
    unsafe {
        let hmon = MonitorFromWindow(HWND(hwnd as *mut _), MONITOR_DEFAULTTONEAREST);
        monitor_info_for(hmon)
            .map(|(id, _)| id)
            .unwrap_or_else(|| format!("hmon-{}", hmon.0 as isize))
    }
}

fn active_monitor(fg_hwnd: isize) -> Option<(String, RECT)> {
    unsafe {
        if pid_for(fg_hwnd).is_some() {
            let hmon = MonitorFromWindow(HWND(fg_hwnd as *mut _), MONITOR_DEFAULTTONEAREST);
            if let Some(info) = monitor_info_for(hmon) {
                return Some(info);
            }
        }
        let mut pt = POINT::default();
        if GetCursorPos(&mut pt).is_ok() {
            let hmon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            if let Some(info) = monitor_info_for(hmon) {
                return Some(info);
            }
        }
        if fg_hwnd != 0 {
            let hmon = MonitorFromWindow(HWND(fg_hwnd as *mut _), MONITOR_DEFAULTTONEAREST);
            return monitor_info_for(hmon);
        }
        None
    }
}

fn position_on_work_area(win: &WebviewWindow, work: RECT) {
    let scale = win.scale_factor().unwrap_or(1.0);
    let (win_w, win_h) = win
        .outer_size()
        .map(|s| (s.width as i32, s.height as i32))
        .unwrap_or(((ORBIT_WIDTH * scale).round() as i32, (ORBIT_HEIGHT * scale).round() as i32));
    let work_w = (work.right - work.left).max(win_w);
    let work_h = (work.bottom - work.top).max(win_h);
    let x = work.left + (work_w - win_w) / 2;
    let y = work.top + (work_h - win_h) / 2;
    let _ = win.set_position(Position::Physical(PhysicalPosition::new(x, y)));
}

fn hide_and_suspend(win: &WebviewWindow) {
    let _ = win.hide();
    let _ = win.emit("orbit-hidden", ());
    crate::on_demand_windows::set_memory_level(win, true);
    crate::on_demand_windows::set_suspended(win, true);
    crate::memory_saver::trim_soon();
}

fn validate_allowed(window: &WebviewWindow, hwnd: isize) -> Result<(), String> {
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    let valid = ALLOWED.lock().map_err(|_| "Orbit selection unavailable")?
        .iter().any(|(h, p)| *h == hwnd && pid_for(hwnd) == Some(*p));
    if !valid { return Err("Window is no longer available".into()); }
    Ok(())
}

pub async fn open(app: AppHandle) -> Result<(), String> {
    if crate::state::CURRENT_FOREGROUND_FULLSCREEN.load(Ordering::Relaxed) {
        return Err("Orbit is unavailable during fullscreen activity".into());
    }
    crate::memory_saver::mark_interaction();

    let fg = unsafe { GetForegroundWindow().0 as isize };
    let target_monitor = active_monitor(fg);

    if let Some(win) = app.get_webview_window(LABEL) {
        if win.is_visible().unwrap_or(false) {
            let _ = win.set_focus();
            return Ok(());
        }
        ORIGINAL.store(fg, Ordering::Release);
        if let Some((ref id, work)) = target_monitor {
            *ACTIVE_MONITOR_ID.lock().unwrap_or_else(|e| e.into_inner()) = id.clone();
            position_on_work_area(&win, work);
        }
        crate::on_demand_windows::set_suspended(&win, false);
        crate::on_demand_windows::set_memory_level(&win, false);
        let _ = win.emit("orbit-refresh", ());
        return Ok(());
    }

    if BUILDING.swap(true, Ordering::AcqRel) { return Ok(()); }
    ORIGINAL.store(fg, Ordering::Release);
    INITIALIZED.store(false, Ordering::Release);
    if let Some((ref id, _)) = target_monitor {
        *ACTIVE_MONITOR_ID.lock().unwrap_or_else(|e| e.into_inner()) = id.clone();
    }

    let result = WebviewWindowBuilder::new(&app, LABEL, WebviewUrl::App("orbit.html".into()))
        .title("Nectar Orbit")
        .inner_size(ORBIT_WIDTH, ORBIT_HEIGHT)
        .decorations(false)
        .transparent(true)
        .resizable(false)
        .always_on_top(true)
        .skip_taskbar(true)
        .shadow(false)
        .focused(false)
        .visible(false)
        .build();
    BUILDING.store(false, Ordering::Release);
    let win = result.map_err(|e| e.to_string())?;

    if let Some((_, work)) = target_monitor {
        position_on_work_area(&win, work);
    }

    let close_win = win.clone();
    win.on_window_event(move |event| {
        if let tauri::WindowEvent::CloseRequested { api, .. } = event {
            api.prevent_close();
            hide_and_suspend(&close_win);
        }
    });

    // If initial WebView2 boot fails, never leave an uninitialized invisible webview resident.
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(std::time::Duration::from_secs(12)).await;
        if !INITIALIZED.load(Ordering::Acquire) && !win.is_visible().unwrap_or(false) {
            let _ = win.destroy();
        }
    });
    Ok(())
}

#[tauri::command]
pub async fn orbit_open(app: AppHandle) -> Result<(), String> {
    open(app).await
}

#[tauri::command]
pub async fn orbit_entries(app: AppHandle, window: WebviewWindow) -> Result<OrbitSnapshot, String> {
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    let apps = crate::commands::get_active_windows().await;
    let original = ORIGINAL.load(Ordering::Acquire);
    let times = crate::state::FOCUS_TIMESTAMPS.get()
        .and_then(|m| m.lock().ok().map(|g| g.clone())).unwrap_or_default();
    let mut entries = Vec::new();
    let mut allowed = Vec::new();
    for app_item in apps {
        let handles = app_item.all_hwnds.clone().unwrap_or_else(|| app_item.hwnd.map(|h| vec![(h, app_item.name.clone())]).unwrap_or_default());
        for (hwnd, title) in handles {
            let Some(pid) = pid_for(hwnd) else { continue };
            if allowed.iter().any(|(h, _)| *h == hwnd) { continue; }
            allowed.push((hwnd, pid));
            let monitor_id = monitor_id_for_hwnd(hwnd);
            entries.push(OrbitEntry {
                hwnd,
                title,
                name: app_item.name.clone(),
                path: app_item.path.clone(),
                icon: app_item.icon.clone(),
                focused_at: *times.get(&hwnd).unwrap_or(&0),
                current: hwnd == original,
                monitor_id,
            });
        }
    }
    entries.sort_by(|a, b| b.current.cmp(&a.current).then_with(|| b.focused_at.cmp(&a.focused_at)).then_with(|| a.title.cmp(&b.title)));
    *ALLOWED.lock().unwrap_or_else(|e| e.into_inner()) = allowed;

    let active_monitor_id = ACTIVE_MONITOR_ID.lock().unwrap_or_else(|e| e.into_inner()).clone();
    let default_layout = crate::utils::get_setting_str(&app, "nectar-orbit-layout")
        .filter(|v| v == "radial" || v == "list")
        .unwrap_or_else(|| "radial".to_string());
    let default_scope = crate::utils::get_setting_str(&app, "nectar-orbit-display-scope")
        .filter(|v| v == "all" || v == "current")
        .unwrap_or_else(|| "all".to_string());

    Ok(OrbitSnapshot {
        entries,
        active_monitor_id,
        default_layout,
        default_scope,
    })
}

#[tauri::command]
pub fn orbit_ready(window: WebviewWindow) -> Result<(), String> {
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    INITIALIZED.store(true, Ordering::Release);
    window.show().map_err(|e| e.to_string())?;
    window.set_focus().map_err(|e| e.to_string())
}

#[tauri::command]
pub async fn orbit_preview(window: WebviewWindow, hwnd: isize) -> Option<String> {
    if validate_allowed(&window, hwnd).is_err() { return None; }
    if let Some(cached) = crate::state::THUMBNAIL_CACHE
        .get()
        .and_then(|c| c.lock().ok())
        .and_then(|g| g.get(&hwnd).map(|(img, _)| img.clone()))
    {
        return Some(cached);
    }
    crate::commands::capture_window_thumbnail(hwnd, 320, 200)
        .await
        .ok()
        .flatten()
        .map(|(img, _)| img)
}

#[tauri::command]
pub async fn orbit_select(window: WebviewWindow, hwnd: isize) -> Result<(), String> {
    validate_allowed(&window, hwnd)?;
    hide_and_suspend(&window);
    crate::commands::bring_window_forward(hwnd).await;
    Ok(())
}

#[tauri::command]
pub async fn orbit_close_window(window: WebviewWindow, hwnd: isize) -> Result<(), String> {
    validate_allowed(&window, hwnd)?;
    crate::commands::close_window(hwnd).await;
    Ok(())
}

#[tauri::command]
pub async fn orbit_minimize_window(window: WebviewWindow, hwnd: isize) -> Result<(), String> {
    validate_allowed(&window, hwnd)?;
    tauri::async_runtime::spawn_blocking(move || unsafe {
        let _ = ShowWindow(HWND(hwnd as *mut _), SW_MINIMIZE);
    })
    .await
    .map_err(|e| e.to_string())?;
    Ok(())
}

#[tauri::command]
pub async fn orbit_quit_window(window: WebviewWindow, hwnd: isize) -> Result<(), String> {
    validate_allowed(&window, hwnd)?;
    crate::commands::end_task(hwnd, None).await;
    Ok(())
}

#[tauri::command]
pub fn orbit_close(window: WebviewWindow) -> Result<(), String> {
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    hide_and_suspend(&window);
    Ok(())
}
