//! Lazy Windows HUD lifecycle. Keep hidden HUDs responsive to events; don't suspend
//! their JavaScript while volume, brightness or updater events can arrive.
use std::sync::atomic::Ordering;
use std::sync::Mutex;
use tauri::{AppHandle, Emitter, Manager, WebviewUrl, WebviewWindow, WebviewWindowBuilder};

#[derive(Default)]
struct OverlayEvents {
    building: bool,
    ready: bool,
    pending: Vec<(&'static str, serde_json::Value)>,
}

impl OverlayEvents {
    fn reserve_build(&mut self, wake: bool, window_exists: bool) -> bool {
        if wake && !window_exists && !self.building {
            self.building = true;
            self.ready = false;
            true
        } else {
            false
        }
    }

    fn should_queue(&self, window_exists: bool) -> bool {
        !self.ready && (self.building || window_exists || !self.pending.is_empty())
    }
}

static EVENTS: Mutex<OverlayEvents> = Mutex::new(OverlayEvents {
    building: false,
    ready: false,
    pending: Vec::new(),
});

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

fn build_overlay(app: AppHandle) {
    tauri::async_runtime::spawn(async move {
        if !crate::state::SHUTTING_DOWN.load(Ordering::Acquire)
            && app.get_webview_window("overlay").is_none()
        {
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
                crate::utils::set_webview_transparent_background(&win);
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
        if let Ok(mut events) = EVENTS.lock() {
            events.building = false;
        }
    });
}

/// Emit ordinary shared events and retain the latest payload for a not-yet-ready HUD.
pub fn publish<S: serde::Serialize + Clone>(app: &AppHandle, event: &'static str, payload: S, wake: bool) {
    if crate::state::SHUTTING_DOWN.load(Ordering::Acquire) {
        return;
    }
    let start_build = {
        let mut events = EVENTS.lock().unwrap_or_else(|error| error.into_inner());
        let overlay = app.get_webview_window("overlay");
        let start_build = events.reserve_build(wake, overlay.is_some());
        if events.should_queue(overlay.is_some()) {
            if let Ok(value) = serde_json::to_value(&payload) {
                queue_latest(&mut events, event, value);
            }
        }
        if let Some(overlay) = overlay {
            if wake {
                set_memory_level(&overlay, false);
            }
            // Separate HUD events from shared updates. Replay stays local to
            // the HUD even when other webviews use global event listeners.
            if events.ready {
                let _ = overlay.emit(&format!("hud-{event}"), payload.clone());
            }
        }
        let _ = app.emit(event, payload);
        start_build
    };
    if start_build {
        build_overlay(app.clone());
    }
}

#[tauri::command]
pub fn overlay_ready(app: AppHandle, window: tauri::Window) {
    if window.label() != "overlay" { return; }
    if let Ok(mut events) = EVENTS.lock() {
        for (event, payload) in std::mem::take(&mut events.pending) {
            let _ = app.emit_to("overlay", &format!("hud-{event}"), payload);
        }
        events.ready = true;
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

    #[test]
    fn hud_build_reservation_keeps_hide_events_before_window_creation() {
        let mut events = OverlayEvents::default();
        assert!(!events.should_queue(false));
        assert!(!events.reserve_build(false, false));
        assert!(events.reserve_build(true, false));
        assert!(!events.reserve_build(true, false));
        assert!(events.should_queue(false));
        queue_latest(&mut events, "volume-edge-hover", serde_json::json!(true));
        queue_latest(&mut events, "volume-edge-hover", serde_json::json!(false));
        assert_eq!(events.pending, vec![("volume-edge-hover", serde_json::json!(false))]);
        events.building = false;
        assert!(events.reserve_build(true, false));
    }
}
