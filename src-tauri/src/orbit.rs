//! On-demand radial switcher. Reuses Nectar's existing window enumeration,
//! thumbnail cache and activation path. No second executable or keyboard hook.
use std::sync::{Mutex, atomic::{AtomicBool, AtomicIsize, Ordering}};
use serde::Serialize;
use tauri::{AppHandle, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};
use windows::Win32::Foundation::HWND;
use windows::Win32::UI::WindowsAndMessaging::{GetForegroundWindow, GetWindowTextW, GetWindowThreadProcessId, IsWindow};

mod hold;
mod input;
pub(crate) use hold::handle_key;

static BUILDING: AtomicBool = AtomicBool::new(false);
static ORIGINAL: AtomicIsize = AtomicIsize::new(0);
static ALLOWED: Mutex<Vec<(isize, u32)>> = Mutex::new(Vec::new());
const LABEL: &str = "orbit";

#[derive(Clone, Serialize)]
pub struct OrbitEntry {
    hwnd: isize,
    #[serde(skip)]
    pid: u32,
    name: String,
    title: String,
    path: String,
    icon: Option<String>,
    focused_at: i64,
    current: bool,
}

#[derive(Serialize)]
pub struct OrbitEntries {
    rows: Vec<OrbitEntry>,
    selection: Option<hold::Selection>,
}

fn pid_for(hwnd: isize) -> Option<u32> {
    if hwnd == 0 { return None; }
    unsafe {
        let h = HWND(hwnd as *mut _);
        if !IsWindow(Some(h)).as_bool() { return None; }
        let mut pid = 0;
        GetWindowThreadProcessId(h, Some(&mut pid));
        if pid == 0 {
            return None;
        }
        if pid == std::process::id() {
            let mut buf = [0u16; 64];
            let len = GetWindowTextW(h, &mut buf);
            if len > 0 {
                let title = String::from_utf16_lossy(&buf[..len as usize]);
                if title == "Settings" {
                    return Some(pid);
                }
            }
            return None;
        }
        Some(pid)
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
    if BUILDING.swap(true, Ordering::AcqRel) { return Ok(()); }
    let fg = unsafe { GetForegroundWindow().0 as isize };
    ORIGINAL.store(fg, Ordering::Release);
    let result = build_window(&app, LABEL, false);
    BUILDING.store(false, Ordering::Release);
    let win = result.map_err(|e| e.to_string())?;
    // If initialization fails, never leave an invisible webview resident.
    tauri::async_runtime::spawn(async move {
        tokio::time::sleep(std::time::Duration::from_secs(12)).await;
        if !win.is_visible().unwrap_or(false) { let _ = win.destroy(); }
    });
    Ok(())
}

fn build_window(app: &AppHandle, label: &str, held: bool) -> tauri::Result<WebviewWindow> {
    WebviewWindowBuilder::new(app, label, WebviewUrl::App("orbit.html".into()))
        .title("Nectar Orbit")
        .inner_size(580.0, 580.0)
        .decorations(false)
        .transparent(true)
        .resizable(false)
        .always_on_top(true)
        .skip_taskbar(true)
        .shadow(false)
        .focused(false)
        .focusable(!held)
        .visible(false)
        .center()
        .build()
}

#[tauri::command]
pub async fn orbit_open(app: AppHandle) -> Result<(), String> {
    open(app).await
}

#[tauri::command]
pub async fn orbit_entries(window: WebviewWindow) -> Result<OrbitEntries, String> {
    if let Some(session) = hold::session_for(window.label()) {
        let (entries, selection) = session.view().ok_or("Orbit activation has ended")?;
        return Ok(OrbitEntries { rows: entries.to_vec(), selection: Some(selection) });
    }
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    let rows = enumerate_entries(ORIGINAL.load(Ordering::Acquire)).await;
    *ALLOWED.lock().unwrap_or_else(|e| e.into_inner()) = rows.iter().map(|entry| (entry.hwnd, entry.pid)).collect();
    Ok(OrbitEntries { rows, selection: None })
}

async fn enumerate_entries(original: isize) -> Vec<OrbitEntry> {
    let apps = crate::commands::get_active_windows().await;
    let live_hwnds: std::collections::HashSet<isize> = apps
        .iter()
        .flat_map(|app| {
            app.all_hwnds
                .iter()
                .flatten()
                .map(|(h, _)| *h)
                .chain(app.hwnd)
        })
        .collect();
    crate::state::prune_focus_timestamps_with_live_set(&live_hwnds);
    let times = crate::state::FOCUS_TIMESTAMPS.get()
        .and_then(|m| m.lock().ok().map(|g| g.clone())).unwrap_or_default();
    let mut result = Vec::new();
    let mut seen = std::collections::HashSet::new();
    for app in apps {
        let handles = app.all_hwnds.clone().unwrap_or_else(|| app.hwnd.map(|h| vec![(h, app.name.clone())]).unwrap_or_default());
        for (hwnd, title) in handles {
            let Some(pid) = pid_for(hwnd) else { continue };
            if !seen.insert(hwnd) { continue; }
            result.push(OrbitEntry {
                hwnd, pid, title, name: app.name.clone(), path: app.path.clone(),
                icon: app.icon.clone(), focused_at: *times.get(&hwnd).unwrap_or(&0),
                current: hwnd == original,
            });
        }
    }
    result.sort_by(|a,b| b.current.cmp(&a.current).then_with(|| b.focused_at.cmp(&a.focused_at)).then_with(|| a.title.cmp(&b.title)));
    result
}

#[tauri::command]
pub fn orbit_ready(window: WebviewWindow) -> Result<Option<hold::Selection>, String> {
    if let Some(session) = hold::session_for(window.label()) {
        return hold::show(&window, &session).map(Some);
    }
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    window.show().map_err(|e| e.to_string())?;
    window.set_focus().map_err(|e| e.to_string())?;
    Ok(None)
}

#[tauri::command]
pub fn orbit_preview(window: WebviewWindow, hwnd: isize) -> Option<String> {
    let pid = pid_for(hwnd)?;
    let valid = if let Some(session) = hold::session_for(window.label()) {
        let (entries, _) = session.view()?;
        entries.iter().any(|entry| entry.hwnd == hwnd && entry.pid == pid)
    } else {
        window.label() == LABEL && ALLOWED.lock().ok()?.contains(&(hwnd, pid))
    };
    if !valid { return None; }
    crate::state::THUMBNAIL_CACHE.get()?.lock().ok()?.get(&hwnd).map(|(img,_)| img.clone())
}

#[tauri::command]
pub async fn orbit_select(window: WebviewWindow, hwnd: isize) -> Result<(), String> {
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    let valid = ALLOWED.lock().map_err(|_| "Orbit selection unavailable")?
        .iter().any(|(h,p)| *h == hwnd && pid_for(hwnd) == Some(*p));
    if !valid { return Err("Window is no longer available".into()); }
    let _ = window.hide();
    crate::commands::bring_window_forward(hwnd).await;
    let _ = window.destroy();
    Ok(())
}

#[tauri::command]
pub fn orbit_close(window: WebviewWindow) -> Result<(), String> {
    if let Some(session) = hold::session_for(window.label()) {
        hold::cancel(&session);
        return Ok(());
    }
    if window.label() != LABEL { return Err("Invalid Orbit window".into()); }
    window.destroy().map_err(|e| e.to_string())
}
