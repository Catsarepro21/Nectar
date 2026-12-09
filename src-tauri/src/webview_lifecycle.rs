//! Lazy Windows HUD lifecycle. Keep hidden HUDs responsive to events; don't suspend
//! their JavaScript while volume, brightness or updater events can arrive.
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Mutex;
use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};

static BUILDING: AtomicBool = AtomicBool::new(false);
#[derive(Default)]
struct OverlayEvents {
    ready: bool,
    pending: Vec<(&'static str, serde_json::Value)>,
}
static EVENTS: Mutex<OverlayEvents> = Mutex::new(OverlayEvents { ready: false, pending: Vec::new() });

fn queue_latest(events: &mut OverlayEvents, name: &'static str, payload: serde_json::Value) {
    // Retain the latest state for each event kind, preserving relative update order.
    events.pending.retain(|(event, _)| *event != name);
    if events.pending.len() >= 8 { events.pending.remove(0); }
    events.pending.push((name, payload));
}

pub fn set_memory_level(win: &WebviewWindow, low: bool) {
    let _ = win.with_webview(move |webview| unsafe {
        use webview2_com::Microsoft::Web::WebView2::Win32::{
            ICoreWebView2_19, COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW,
            COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL,
        };
        use windows_core::Interface;
        let Ok(core) = webview.controller().CoreWebView2() else { return; };
        let Ok(core) = core.cast::<ICoreWebView2_19>() else { return; };
        let level = if low { COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_LOW }
                    else { COREWEBVIEW2_MEMORY_USAGE_TARGET_LEVEL_NORMAL };
        let _ = core.SetMemoryUsageTargetLevel(level);
    });
}

pub fn ensure_overlay_awake(app: &AppHandle) {
    if let Some(win) = app.get_webview_window("overlay") {
        set_memory_level(&win, false);
        return;
    }
    if crate::state::SHUTTING_DOWN.load(Ordering::Acquire) || BUILDING.swap(true, Ordering::AcqRel) {
        return;
    }
    let app = app.clone();
    tauri::async_runtime::spawn(async move {
        if app.get_webview_window("overlay").is_none() {
            if let Ok(win) = WebviewWindowBuilder::new(&app, "overlay", WebviewUrl::App("overlay.html".into()))
                .title("Overlay")
                .inner_size(1920.0, 1080.0)
                .position(0.0, 0.0)
                .decorations(false)
                .transparent(true)
                .resizable(false)
                .maximizable(false)
                .minimizable(false)
                .closable(false)
                .always_on_top(true)
                .visible_on_all_workspaces(true)
                .focused(false)
                .skip_taskbar(true)
                .shadow(false)
                .visible(false)
                .build()
            {
                let _ = win.set_ignore_cursor_events(true);
                let handle = app.clone();
                win.on_window_event(move |event| {
                    if let tauri::WindowEvent::CloseRequested { api, .. } = event {
                        api.prevent_close();
                        crate::commands::restore_taskbar_and_exit(&handle);
                    }
                });
                crate::services::sync_overlays(&app);
            } else {
                crate::diagnostics::log("lazy overlay: window creation failed; retry on next HUD event");
            }
        }
        BUILDING.store(false, Ordering::Release);
    });
}

/// Emit ordinary shared events and retain the latest payload for a not-yet-ready HUD.
pub fn publish<S: serde::Serialize + Clone>(app: &AppHandle, event: &'static str, payload: S, wake: bool) {
    if wake {
        if let Ok(mut events) = EVENTS.lock() {
            if !events.ready || app.get_webview_window("overlay").is_none() {
                events.ready = false;
                if let Ok(value) = serde_json::to_value(&payload) { queue_latest(&mut events, event, value); }
            }
        }
        ensure_overlay_awake(app);
    } else if BUILDING.load(Ordering::Acquire) || app.get_webview_window("overlay").is_some() {
        if let Ok(mut events) = EVENTS.lock() {
            if !events.ready {
                if let Ok(value) = serde_json::to_value(&payload) { queue_latest(&mut events, event, value); }
            }
        }
    }
    let _ = app.emit(event, payload);
}

#[tauri::command]
pub fn overlay_ready(app: AppHandle, window: tauri::Window) {
    if window.label() != "overlay" { return; }
    if let Ok(mut events) = EVENTS.lock() {
        events.ready = true;
        for (event, payload) in std::mem::take(&mut events.pending) {
            let _ = app.emit_to("overlay", event, payload);
        }
    }
}

#[tauri::command]
pub fn overlay_loading(window: tauri::Window) {
    if window.label() == "overlay" {
        if let Ok(mut events) = EVENTS.lock() { events.ready = false; }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pending_hud_events_preserve_each_kind_and_latest_state() {
        let mut events = OverlayEvents::default();
        queue_latest(&mut events, "volume-change", serde_json::json!(20));
        queue_latest(&mut events, "brightness-change", serde_json::json!(60));
        queue_latest(&mut events, "volume-change", serde_json::json!(35));
        assert_eq!(events.pending.len(), 2);
        assert_eq!(events.pending[0], ("brightness-change", serde_json::json!(60)));
        assert_eq!(events.pending[1], ("volume-change", serde_json::json!(35)));
    }
}
