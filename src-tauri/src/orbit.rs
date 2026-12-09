//! On-demand radial switcher. Reuses Nectar's existing window enumeration,
//! thumbnail cache and activation path. No second executable or keyboard hook.
use serde::Serialize;
use std::sync::{
    atomic::{AtomicBool, AtomicIsize, Ordering},
    Mutex,
};
use tauri::{AppHandle, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};
use windows::Win32::Foundation::HWND;
use windows::Win32::UI::WindowsAndMessaging::{
    GetForegroundWindow, GetWindowThreadProcessId, IsWindow,
};

static BUILDING: AtomicBool = AtomicBool::new(false);
static ORIGINAL: AtomicIsize = AtomicIsize::new(0);
static ALLOWED: Mutex<Vec<(isize, u32)>> = Mutex::new(Vec::new());
const LABEL: &str = "orbit";

#[derive(Serialize)]
pub struct OrbitEntry {
    hwnd: isize,
    name: String,
    title: String,
    path: String,
    icon: Option<String>,
    focused_at: i64,
    current: bool,
}

fn pid_for(hwnd: isize) -> Option<u32> {
    if hwnd == 0 {
        return None;
    }
    unsafe {
        let h = HWND(hwnd as *mut _);
        if !IsWindow(Some(h)).as_bool() {
            return None;
        }
        let mut pid = 0;
        GetWindowThreadProcessId(h, Some(&mut pid));
        if pid == 0 || pid == std::process::id() {
            None
        } else {
            Some(pid)
        }
    }
}

pub async fn open(app: AppHandle) -> Result<(), String> {
    if crate::state::CURRENT_FOREGROUND_FULLSCREEN.load(Ordering::Relaxed) {
        return Err("Orbit is unavailable during fullscreen activity".into());
    }
    if let Some(win) = app.get_webview_window(LABEL) {
        if win.is_visible().unwrap_or(false) {
            let _ = win.set_focus();
        }
        return Ok(());
    }
    if BUILDING.swap(true, Ordering::AcqRel) {
        return Ok(());
    }
    let fg = unsafe { GetForegroundWindow().0 as isize };
    ORIGINAL.store(fg, Ordering::Release);
    let result = WebviewWindowBuilder::new(&app, LABEL, WebviewUrl::App("orbit.html".into()))
        .title("Nectar Orbit")
        .inner_size(580.0, 580.0)
        .decorations(false)
        .transparent(true)
        .resizable(false)
        .always_on_top(true)
        .skip_taskbar(true)
        .shadow(false)
        .focused(false)
        .visible(false)
        .center()
        .build();
    BUILDING.store(false, Ordering::Release);
    let win = result.map_err(|e| e.to_string())?;
    // If initialization fails, never leave an invisible webview resident.
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(std::time::Duration::from_secs(12)).await;
        if !win.is_visible().unwrap_or(false) {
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
pub async fn orbit_entries(window: WebviewWindow) -> Result<Vec<OrbitEntry>, String> {
    if window.label() != LABEL {
        return Err("Invalid Orbit window".into());
    }
    let apps = crate::commands::get_active_windows().await;
    let original = ORIGINAL.load(Ordering::Acquire);
    let times = crate::state::FOCUS_TIMESTAMPS
        .get()
        .and_then(|m| m.lock().ok().map(|g| g.clone()))
        .unwrap_or_default();
    let mut result = Vec::new();
    let mut allowed = Vec::new();
    for app in apps {
        let handles = app.all_hwnds.clone().unwrap_or_else(|| {
            app.hwnd
                .map(|h| vec![(h, app.name.clone())])
                .unwrap_or_default()
        });
        for (hwnd, title) in handles {
            let Some(pid) = pid_for(hwnd) else { continue };
            if allowed.iter().any(|(h, _)| *h == hwnd) {
                continue;
            }
            allowed.push((hwnd, pid));
            result.push(OrbitEntry {
                hwnd,
                title,
                name: app.name.clone(),
                path: app.path.clone(),
                icon: app.icon.clone(),
                focused_at: *times.get(&hwnd).unwrap_or(&0),
                current: hwnd == original,
            });
        }
    }
    result.sort_by(|a, b| {
        b.current
            .cmp(&a.current)
            .then_with(|| b.focused_at.cmp(&a.focused_at))
            .then_with(|| a.title.cmp(&b.title))
    });
    *ALLOWED.lock().unwrap_or_else(|e| e.into_inner()) = allowed;
    Ok(result)
}

#[tauri::command]
pub fn orbit_ready(window: WebviewWindow) -> Result<(), String> {
    if window.label() != LABEL {
        return Err("Invalid Orbit window".into());
    }
    window.show().map_err(|e| e.to_string())?;
    window.set_focus().map_err(|e| e.to_string())
}

#[tauri::command]
pub fn orbit_preview(window: WebviewWindow, hwnd: isize) -> Option<String> {
    if window.label() != LABEL
        || !ALLOWED
            .lock()
            .ok()?
            .iter()
            .any(|(h, p)| *h == hwnd && pid_for(hwnd) == Some(*p))
    {
        return None;
    }
    crate::state::THUMBNAIL_CACHE
        .get()?
        .lock()
        .ok()?
        .get(&hwnd)
        .map(|(img, _)| img.clone())
}

#[tauri::command]
pub async fn orbit_select(window: WebviewWindow, hwnd: isize) -> Result<(), String> {
    if window.label() != LABEL {
        return Err("Invalid Orbit window".into());
    }
    let valid = ALLOWED
        .lock()
        .map_err(|_| "Orbit selection unavailable")?
        .iter()
        .any(|(h, p)| *h == hwnd && pid_for(hwnd) == Some(*p));
    if !valid {
        return Err("Window is no longer available".into());
    }
    let _ = window.hide();
    crate::commands::bring_window_forward(hwnd).await;
    let _ = window.destroy();
    Ok(())
}

#[tauri::command]
pub fn orbit_close(window: WebviewWindow) -> Result<(), String> {
    if window.label() != LABEL {
        return Err("Invalid Orbit window".into());
    }
    window.destroy().map_err(|e| e.to_string())
}
